using System.Text;
using System.Text.Json;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.Network.Protocol;
using MyRemote.Security;

namespace MyRemote.Network;

/// <summary>Receiver side of a transport, used by <see cref="SessionFrameDispatcher"/>.</summary>
internal interface ISessionFrameSink
{
    ISessionManager Sessions { get; }
    ISecurityService Security { get; }
    void RaiseScreenFrame(byte[] payload);
    void RaiseScreenTiles(byte[] payload);
    void RaiseCursorShape(byte shape);
    void RaisePeerFeatures(PeerFeature features);
    void RaiseCopiedFiles(CopiedFilesPayload files);
    void RaiseCopiedFilesRequest(bool start);
    void RaiseFilesReady(FileDecisionPayload result);
    /// <summary>Controller side: true only after the technician asked for the files copied on the host.</summary>
    bool ExpectsFiles { get; }
    void RaiseMonitorList(byte[] payload);
    void RaiseInput(byte[] payload);
    void RaiseSelectMonitor(int index);
    void RaiseQuality(QualityPayload quality);
    void RaiseClipboard(string text);
    void RaiseChat(ChatPayload chat);
    void RaiseFileOffer(byte[] payload);
    void RaiseFileDecision(FileDecisionPayload decision);
    void RaiseFileChunk(FileChunkPayload chunk);
    void RaiseFileComplete(string transferId);
    void RaiseVoice(byte[] pcm);
    void RaiseWallpaper(byte[] jpeg);
    void RaiseControlRequest();
    void RaisePermissionRequest(SessionPermissions requested);
    void Touch();
    void RaisePermissions(SessionPermissions permissions);
    void RemoteDisconnect(string reason);
}

/// <summary>
/// Single place that decides which in-session messages are accepted, in which direction, and with which checks.
/// Rules: every message needs an established session; host-bound messages are only accepted by the host and
/// controller-bound ones only by the controller; every action carries the session token and is permission-gated.
/// </summary>
internal static class SessionFrameDispatcher
{
    public const int MaxClipboardChars = 256 * 1024;
    public const int MaxMonitors = 16;
    public const int MaxCopiedNames = 20;
    public const int MaxWallpaperBytes = 128 * 1024;

    public static void Dispatch(ISessionFrameSink sink, WireMessageType type, byte[] payload, bool isHost)
    {
        var session = sink.Sessions.CurrentSession;
        if (session is null || sink.Sessions.State != ConnectionState.Connected) return;
        sink.Touch(); // any authenticated in-session message proves the peer is alive

        bool TokenOk(string? token) => sink.Security.ValidateSessionToken(session.SessionToken, token);
        bool Allowed(SessionPermissions p) => sink.Sessions.HasPermission(p);

        switch (type)
        {
            // ── host → controller ──
            case WireMessageType.ScreenFrame when !isHost:
                sink.RaiseScreenFrame(payload);
                break;

            case WireMessageType.ScreenTiles when !isHost:
                sink.RaiseScreenTiles(payload); // fully checked by ScreenTileCodec before anything is decoded
                break;

            case WireMessageType.CursorShape when !isHost:
                if (payload.Length == 1) sink.RaiseCursorShape(payload[0]);
                break;

            case WireMessageType.PeerFeatures when !isHost:
                var features = JsonSerializer.Deserialize<TokenEnvelope<PeerFeature>>(payload);
                if (features is not null && TokenOk(features.SessionToken)) sink.RaisePeerFeatures(features.Data & PeerFeature.All);
                break;

            case WireMessageType.CopiedFiles when !isHost:
                var copied = JsonSerializer.Deserialize<TokenEnvelope<CopiedFilesPayload>>(payload);
                if (copied is not null && TokenOk(copied.SessionToken) && Allowed(SessionPermissions.FileTransfer) &&
                    copied.Data is { Names.Length: <= MaxCopiedNames, Count: >= 0 and <= 100_000 })
                {
                    sink.RaiseCopiedFiles(copied.Data);
                }
                break;

            case WireMessageType.FilesReady when !isHost:
                var ready = JsonSerializer.Deserialize<TokenEnvelope<FileDecisionPayload>>(payload);
                if (ready is { Data: not null } && TokenOk(ready.SessionToken)) sink.RaiseFilesReady(ready.Data);
                break;

            case WireMessageType.CopiedFilesRequest when isHost:
                var want = JsonSerializer.Deserialize<TokenEnvelope<bool>>(payload);
                if (want is not null && TokenOk(want.SessionToken) && Allowed(SessionPermissions.FileTransfer)) sink.RaiseCopiedFilesRequest(want.Data);
                break;

            case WireMessageType.MonitorList when !isHost:
                sink.RaiseMonitorList(payload);
                break;

            case WireMessageType.WallpaperThumbnail when !isHost:
                if (payload.Length is > 0 and <= MaxWallpaperBytes) sink.RaiseWallpaper(payload); // JPEG checked by the receiver
                break;

            case WireMessageType.FileAccept when !isHost:
                var decision = JsonSerializer.Deserialize<TokenEnvelope<FileDecisionPayload>>(payload);
                if (decision is not null && TokenOk(decision.SessionToken)) sink.RaiseFileDecision(decision.Data);
                break;

            case WireMessageType.PermissionUpdate when !isHost:
                var perm = JsonSerializer.Deserialize<TokenEnvelope<SessionPermissions>>(payload);
                if (perm is not null && TokenOk(perm.SessionToken))
                {
                    // The host decides (revoke, or give control back after a request). These flags only steer the
                    // controller's own UI; the host enforces its own copy on every action.
                    var updated = perm.Data & SessionPermissions.AllControl;
                    sink.Sessions.UpdatePermissions(updated);
                    sink.RaisePermissions(updated);
                }
                break;

            case WireMessageType.ControlRequest when isHost:
                var req = JsonSerializer.Deserialize<TokenEnvelope<string>>(payload);
                if (req is not null && TokenOk(req.SessionToken)) sink.RaiseControlRequest();
                break;

            case WireMessageType.PermissionRequest when isHost:
                var pr = JsonSerializer.Deserialize<TokenEnvelope<SessionPermissions>>(payload);
                if (pr is not null && TokenOk(pr.SessionToken))
                {
                    var wanted = pr.Data & SessionPermissions.AllControl & ~session.GrantedPermissions;
                    if (wanted != SessionPermissions.None) sink.RaisePermissionRequest(wanted);
                }
                break;

            case WireMessageType.Heartbeat:
                break; // Touch() above is all it does

            // ── controller → host ──
            case WireMessageType.InputCommand when isHost:
                sink.RaiseInput(payload); // token + permission enforced by the input injector
                break;

            case WireMessageType.SelectMonitor when isHost:
                var mon = JsonSerializer.Deserialize<TokenEnvelope<int>>(payload);
                if (mon is not null && TokenOk(mon.SessionToken) && mon.Data is >= 0 and < MaxMonitors) sink.RaiseSelectMonitor(mon.Data);
                break;

            case WireMessageType.QualitySettings when isHost:
                var q = JsonSerializer.Deserialize<TokenEnvelope<QualityPayload>>(payload);
                if (q is not null && TokenOk(q.SessionToken)) sink.RaiseQuality(q.Data);
                break;

            // Files normally go to the host only. The controller takes them just while it waits for files it asked for.
            case WireMessageType.FileOffer when isHost || sink.ExpectsFiles:
                if (Allowed(SessionPermissions.FileTransfer)) sink.RaiseFileOffer(payload); // token checked by receiver
                break;

            case WireMessageType.FileChunk when isHost || sink.ExpectsFiles:
                if (BinaryEnvelope.TryUnpack(payload, out var chunkToken, out var chunkId, out var chunkData) &&
                    TokenOk(chunkToken) && Allowed(SessionPermissions.FileTransfer))
                {
                    sink.RaiseFileChunk(new FileChunkPayload(chunkId, chunkData.ToArray()));
                }
                break;

            case WireMessageType.FileComplete when isHost || sink.ExpectsFiles:
                var done = JsonSerializer.Deserialize<TokenEnvelope<string>>(payload);
                if (done is not null && TokenOk(done.SessionToken) && Allowed(SessionPermissions.FileTransfer)) sink.RaiseFileComplete(done.Data);
                break;

            // ── both directions ──
            case WireMessageType.ClipboardText:
                var clip = JsonSerializer.Deserialize<TokenEnvelope<string>>(payload);
                if (clip is not null && TokenOk(clip.SessionToken) && Allowed(SessionPermissions.ClipboardShare) &&
                    clip.Data is { Length: > 0 and <= MaxClipboardChars })
                {
                    sink.RaiseClipboard(clip.Data);
                }
                break;

            case WireMessageType.ChatText:
                var chat = JsonSerializer.Deserialize<TokenEnvelope<ChatPayload>>(payload);
                if (chat is not null && TokenOk(chat.SessionToken) && Allowed(SessionPermissions.SessionChat))
                {
                    var text = InputSanitizer.ChatText(chat.Data.Message);
                    if (text.Length > 0)
                    {
                        sink.RaiseChat(new ChatPayload(
                            InputSanitizer.DisplayName(chat.Data.SenderName, "Remote"),
                            text,
                            DateTimeOffset.UtcNow));
                    }
                }
                break;

            case WireMessageType.VoiceAudio:
                if (BinaryEnvelope.TryUnpack(payload, out var voiceToken, out _, out var pcm) &&
                    TokenOk(voiceToken) && Allowed(SessionPermissions.VoiceChat) && pcm.Length <= 64 * 1024)
                {
                    sink.RaiseVoice(pcm.ToArray());
                }
                break;

            case WireMessageType.Disconnect:
                var reason = InputSanitizer.ChatText(payload.Length > 0 ? Encoding.UTF8.GetString(payload, 0, Math.Min(payload.Length, 512)) : null);
                sink.RemoteDisconnect(reason.Length == 0 ? "Peer disconnected" : reason[..Math.Min(reason.Length, 200)]);
                break;

            // Anything else (handshake messages, wrong direction, unknown) is ignored once a session exists.
        }
    }
}
