using MyRemote.Core.Models;
using MyRemote.Network.Protocol;

namespace MyRemote.Network;

/// <summary>
/// Common transport abstraction for LAN TLS and Internet WebRTC peer sessions.
/// </summary>
public interface IPeerTransport
{
    bool IsSessionActive { get; }

    /// <summary>
    /// True when the outgoing buffer is backed up and the host should skip screen frames ("latest frame wins").
    /// Always false for TCP, where awaiting the write already applies backpressure.
    /// </summary>
    bool IsCongested { get; }

    /// <summary>
    /// Asks the local user to approve an incoming request. The token is cancelled if the requester goes away
    /// (or the request times out) so the consent dialog can close itself.
    /// </summary>
    Func<SessionRequest, CancellationToken, Task<SessionApprovalResult>>? IncomingApprovalHandler { get; set; }

    /// <summary>How much picture data may be handed over at once without delaying mouse and keyboard noticeably.</summary>
    int FrameBudgetBytes { get; }

    /// <summary>Controller side: set only while files copied on the host were asked for; otherwise file data is refused.</summary>
    bool ExpectsFiles { get; set; }

    event EventHandler<byte[]>? ScreenFrameReceived;
    event EventHandler<byte[]>? ScreenTilesReceived;
    event EventHandler<byte>? CursorShapeReceived;
    event EventHandler<PeerFeature>? PeerFeaturesReceived;
    event EventHandler<CopiedFilesPayload>? CopiedFilesReceived;
    /// <summary>Host side: the technician wants the files copied here (true) or stops the transfer (false).</summary>
    event EventHandler<bool>? CopiedFilesRequested;
    event EventHandler<FileDecisionPayload>? FilesReadyReceived;
    event EventHandler<byte[]>? InputCommandPayloadReceived;
    event EventHandler<byte[]>? MonitorListPayloadReceived;
    event EventHandler<int>? SelectMonitorRequested;
    event EventHandler<QualityPayload>? QualitySettingsReceived;
    event EventHandler<string>? ClipboardTextReceived;
    event EventHandler<ChatPayload>? ChatReceived;
    event EventHandler<byte[]>? FileOfferPayloadReceived;
    event EventHandler<FileDecisionPayload>? FileDecisionReceived;
    event EventHandler<FileChunkPayload>? FileChunkReceived;
    event EventHandler<string>? FileCompleteReceived;
    event EventHandler<byte[]>? VoiceAudioReceived;
    /// <summary>Controller side: small JPEG of the host's wallpaper (for the device lists).</summary>
    event EventHandler<byte[]>? WallpaperReceived;
    /// <summary>Host side: the technician asks to get mouse/keyboard control back after it was revoked.</summary>
    event EventHandler? ControlRequested;
    /// <summary>Host side: the technician asks for additional permissions (flags) during the session.</summary>
    event EventHandler<SessionPermissions>? PermissionsRequested;

    /// <summary>When the last in-session message arrived (heartbeats included); used to detect a vanished peer.</summary>
    DateTime LastReceivedUtc { get; }
    event EventHandler<SessionPermissions>? PermissionsUpdated;
    event EventHandler<string>? SessionDisconnected;

    Task SendRawAsync(WireMessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct = default);
    Task SendTokenJsonAsync<T>(WireMessageType type, T data, CancellationToken ct = default);
    /// <summary>
    /// How the last session ended: true when the connection broke, false when one of the two users ended it.
    /// Set before <see cref="SessionDisconnected"/> is raised.
    /// </summary>
    bool ConnectionLost { get; }

    /// <summary>Ends the session on purpose and tells the other PC.</summary>
    Task DisconnectAsync(string reason = "Disconnected by user");

    /// <summary>Gives up a connection that no longer works; counts as lost, not as ended by a user.</summary>
    void Drop(string reason);
}
