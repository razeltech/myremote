using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.Network.Protocol;
using MyRemote.Network.Reverse;
using MyRemote.Security;
using SIPSorcery.Net;

namespace MyRemote.Network;

/// <summary>
/// Internet transport: connect by 9-digit Device ID through free PeerJS signaling, over either
/// (a) a direct WebRTC DataChannel (ICE/STUN, optional own TURN), or
/// (b) a <b>reverse connection</b>: the host PC dials out over TLS to a one-time port on the controller's own router
///     (UPnP) or IPv6 address. Works when the host is on mobile data / CGNAT, with no paid server.
/// </summary>
/// <remarks>
/// Every attempt is an <see cref="Attempt"/> object; callbacks from older attempts are ignored by reference check.
/// Whichever channel first delivers a valid, channel-bound HostHello (controller) / opens first (host) wins.
/// Before a session exists only handshake frames ≤ 8 KB are accepted. See <see cref="SessionHandshake"/>.
/// Controller errors are phase-specific: offline/no answer → no network path → not accepted.
/// </remarks>
public sealed class WebRtcPeerTransport(
    ISessionManager sessionManager,
    ISecurityService securityService,
    IDeviceSigner signer,
    PeerTrustService trust,
    UpnpPortMapper upnp,
    ILogger<WebRtcPeerTransport> logger) : IPeerTransport, ISessionFrameSink, IDisposable
{
    private const string DefaultPeerJsHost = "0.peerjs.com";
    private const int MaxPendingCandidates = 64;

    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ChannelTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ApprovalTimeout = TimeSpan.FromSeconds(60);
    /// <summary>The host waits this long for the controller's WebRTC leg before starting its own (host-offered) leg.</summary>
    public static readonly TimeSpan CallbackDelay = TimeSpan.FromSeconds(3);
    /// <summary>A host-offered leg that has no path after this time is replaced by a new one on a new port.</summary>
    public static readonly TimeSpan CallbackRetryInterval = TimeSpan.FromSeconds(8);
    private const int MaxCallbackLegs = 3;

    /// <summary>
    /// True when the given Device ID is visible via LAN discovery. Only then is a private address in the peer's offer
    /// treated as "same network" (two different Wi-Fis often both use 192.168.0.x).
    /// </summary>
    public Func<string, bool>? IsOnLocalNetwork { get; set; }

    /// <summary>The host waits this long for direct P2P before also dialing back.</summary>
    public static readonly TimeSpan ReverseDialDelay = TimeSpan.FromSeconds(2.5);

    private readonly SemaphoreSlim _wsWriteLock = new(1, 1);
    private readonly ConcurrentQueue<PendingCandidate> _pendingRemoteCandidates = new();
    private readonly object _attemptLock = new();

    // ── Presence ("is that PC online?") ──
    // A tiny CANDIDATE message carrying only a random nonce. A running MyRemote answers with the same nonce, but only
    // to Device IDs it already knows (PresenceContacts). If the ID is not registered, the signaling server answers
    // EXPIRE. No addresses, names or keys are exchanged.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Nonce, TaskCompletionSource<bool?> Tcs)> _presenceProbes = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastPresenceReplyUtc;

    /// <summary>Device IDs that may learn this PC is online (known devices / recent partners).</summary>
    public Func<string, bool>? PresenceContacts { get; set; }

    /// <summary>true = online, false = offline (server says not registered), null = unknown (no answer / not registered here).</summary>
    public async Task<bool?> ProbeOnlineAsync(string deviceId, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!_signalingRegistered)
        {
            logger.LogDebug("Presence check skipped: not registered with the internet service");
            return null;
        }
        var peerId = ToPeerId(deviceId);
        if (string.Equals(peerId, _localPeerId, StringComparison.OrdinalIgnoreCase)) return null;
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
        var tcs = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _presenceProbes[peerId] = (nonce, tcs);
        try
        {
            await SendSignalAsync(new
            {
                type = "CANDIDATE",
                dst = peerId,
                payload = new { candidate = new { candidate = "", sdpMid = "0", sdpMLineIndex = 0 }, type = "data", connectionId = "presence", myremotePing = nonce }
            }, ct).ConfigureAwait(false);
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout, ct)).ConfigureAwait(false);
            var result = done == tcs.Task ? tcs.Task.Result : null;
            logger.LogDebug("Presence of {DeviceId}: {Result}", deviceId, result?.ToString() ?? "no answer");
            return result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _presenceProbes.TryRemove(new KeyValuePair<string, (string, TaskCompletionSource<bool?>)>(peerId, (nonce, tcs)));
        }
    }

    /// <summary>Handles presence ping/pong. Returns true when the message was a presence message.</summary>
    private bool HandlePresence(JsonElement root, string src)
    {
        if (!root.TryGetProperty("payload", out var pl) || pl.ValueKind != JsonValueKind.Object) return false;

        if (pl.TryGetProperty("myremotePong", out var pong))
        {
            if (pong.ValueKind == JsonValueKind.String && _presenceProbes.TryGetValue(src, out var probe) && probe.Nonce == pong.GetString())
            {
                probe.Tcs.TrySetResult(true);
            }
            return true;
        }

        if (pl.TryGetProperty("myremotePing", out var ping))
        {
            if (ping.ValueKind != JsonValueKind.String || ping.GetString() is not { Length: > 0 and <= 32 } nonce) return true;
            var deviceId = FromPeerId(src);
            if (PresenceContacts?.Invoke(deviceId) != true)                          // strangers learn nothing
            {
                logger.LogDebug("Presence ping from {DeviceId} ignored (not a contact)", deviceId);
                return true;
            }
            if (DateTime.UtcNow - _lastPresenceReplyUtc < TimeSpan.FromMilliseconds(200)) return true; // flood guard
            _lastPresenceReplyUtc = DateTime.UtcNow;
            _ = SendSignalAsync(new
            {
                type = "CANDIDATE",
                dst = src,
                payload = new { candidate = new { candidate = "", sdpMid = "0", sdpMLineIndex = 0 }, type = "data", connectionId = "presence", myremotePong = nonce }
            }, CancellationToken.None);
            return true;
        }
        return false;
    }

    // ── Both directions at once ──
    // This PC can help one PC while somebody helps this one. Each direction has its own transport and session; they share
    // the single registration at the signaling server, because a Device ID can be registered only once.
    private WebRtcPeerTransport? _shared;   // set on the outgoing transport: the one that owns the registration
    private WebRtcPeerTransport? _outgoing; // set on the owner

    /// <summary>Lets <paramref name="outgoing"/> make connections through this transport's registration.</summary>
    public void ShareSignalingWith(WebRtcPeerTransport outgoing)
    {
        _outgoing = outgoing;
        outgoing._shared = this;
    }

    private string LocalPeerId => _shared?._localPeerId ?? _localPeerId;
    private NatKind Nat => TestNat ?? _shared?._natKind ?? _natKind;

    /// <summary>Test seam: pretend this PC's network is of this kind.</summary>
    internal NatKind? TestNat { get; set; }

    private ClientWebSocket? _ws;
    private volatile bool _signalingRegistered;
    private CancellationTokenSource? _signalingCts;
    private DeviceIdentity? _localIdentity;
    private string _localPeerId = string.Empty;
    private string _customSignalingUrl = string.Empty;
    private string _customTurnServer = string.Empty;
    private string _turnUsername = string.Empty;
    private string _turnPassword = string.Empty;
    private string _stunServer = "stun.l.google.com:19302";
    private bool _reverseEnabled = true;
    private string _signalingToken = Guid.NewGuid().ToString("N")[..16];
    private volatile bool _signalingRetryFast;
    private volatile NatKind _natKind = NatKind.Unknown;
    private volatile bool _measuringNat;

    private Attempt? _attempt;

    /// <summary>Test seam: the host ignores BOTH WebRTC legs so the reverse (TLS) path can be exercised end-to-end.</summary>
    internal bool TestDisableDirectPath { get; set; }

    /// <summary>Test seam: the host ignores only the controller-offered WebRTC leg (forces the host-offered leg).</summary>
    internal bool TestIgnoreControllerOfferedLeg { get; set; }

    /// <summary>Test seam: behave like version 1.0.0 (no ordering of first packets, one host-offered leg).</summary>
    internal bool TestLegacyPath { get; set; }

    /// <summary>Test seam: use only this STUN server.</summary>
    internal string? TestStunOnly { get; set; }

    /// <summary>Test seam: which addresses openers may be sent to.</summary>
    internal Func<System.Net.IPAddress, bool> OpenerTargetAllowed { get; set; } = PathOpener.IsInternetAddress;

    /// <summary>How this network treats direct connections (measured when the app starts and after a network change).</summary>
    public NatKind LocalNat => Nat;

    public Func<SessionRequest, CancellationToken, Task<SessionApprovalResult>>? IncomingApprovalHandler { get; set; }

    /// <summary>True once the signaling server confirmed our peer id (PeerJS "OPEN").</summary>
    public bool IsSignalingConnected => _shared?.IsSignalingConnected ?? (_ws?.State == WebSocketState.Open && _signalingRegistered);
    private string? _signalingError;
    public string? LastSignalingError { get => _shared?._signalingError ?? _signalingError; private set => _signalingError = value; }
    public bool HasTurnRelay => ParseTurnUrls(_customTurnServer).Count > 0;

    /// <summary>Human-readable path of the active session, e.g. "Direct P2P (WebRTC)".</summary>
    public string? ActivePath => _attempt?.Active?.Kind;

    public bool IsSessionActive => _attempt?.Active is { IsOpen: true } && sessionManager.State == ConnectionState.Connected;
    public bool IsCongested => _attempt?.Active is { IsCongested: true };
    public int FrameBudgetBytes => _attempt?.Active?.FrameBudgetBytes ?? LinkSpeed.MinQueue;

    public event EventHandler<byte[]>? ScreenFrameReceived;
    public event EventHandler<byte[]>? ScreenTilesReceived;
    public event EventHandler<byte>? CursorShapeReceived;
    public event EventHandler<PeerFeature>? PeerFeaturesReceived;
    public event EventHandler<CopiedFilesPayload>? CopiedFilesReceived;
    public event EventHandler<bool>? CopiedFilesRequested;
    public event EventHandler<FileDecisionPayload>? FilesReadyReceived;
    public bool ExpectsFiles { get; set; }
    public event EventHandler<byte[]>? InputCommandPayloadReceived;
    public event EventHandler<byte[]>? MonitorListPayloadReceived;
    public event EventHandler<int>? SelectMonitorRequested;
    public event EventHandler<QualityPayload>? QualitySettingsReceived;
    public event EventHandler<string>? ClipboardTextReceived;
    public event EventHandler<ChatPayload>? ChatReceived;
    public event EventHandler<byte[]>? FileOfferPayloadReceived;
    public event EventHandler<FileDecisionPayload>? FileDecisionReceived;
    public event EventHandler<FileChunkPayload>? FileChunkReceived;
    public event EventHandler<string>? FileCompleteReceived;
    public event EventHandler<byte[]>? VoiceAudioReceived;
    public event EventHandler<byte[]>? WallpaperReceived;
    public event EventHandler? ControlRequested;
    public event EventHandler<SessionPermissions>? PermissionsRequested;
    public DateTime LastReceivedUtc { get; private set; } = DateTime.UtcNow;
    public event EventHandler<SessionPermissions>? PermissionsUpdated;
    public event EventHandler<string>? SessionDisconnected;
    public event EventHandler<string>? SecurityAlert;

    // ───────────────────────────── Attempt state ─────────────────────────────

    private sealed class Attempt
    {
        public required bool IsHost { get; init; }
        public required string RemotePeerId { get; init; }
        public required string ConnId { get; init; }
        public required string? ExpectedDeviceId { get; init; }
        public RTCPeerConnection? Pc { get; set; }
        public string? OfferSdp { get; set; }
        public string? AnswerSdp { get; set; }
        public bool RemoteDescriptionSet { get; set; }
        public bool OfferSent { get; set; }
        public ConcurrentQueue<object> OutgoingCandidatesBeforeOffer { get; } = new();
        public List<FrameChannel> Candidates { get; } = [];
        public FrameChannel? Active { get; set; }
        public ReverseListener? ReverseListener { get; set; }
        public CancellationTokenSource Cts { get; } = new();
        public int RelayCandidates;
        public int SrflxCandidates;
        public bool DirectChannelOpened { get; set; }
        public ReverseOfferInfo? PeerReverseOffer { get; set; }

        public PathOpener? Opener { get; set; }
        /// <summary>What the other PC reported about its own network.</summary>
        public NatKind RemoteNat { get; set; }

        // WebRTC leg where the HOST makes the offer (ICE often succeeds in one direction only). Replaced on a retry.
        public CallbackLeg? Callback { get; set; }
        public int CallbackLegsSeen { get; set; }

        // controller context for channels that arrive later
        public DeviceIdentity? LocalIdentity { get; set; }
        public string LocalDisplayName { get; set; } = string.Empty;
        public SessionPermissions Requested { get; set; }
        public bool Resume { get; set; }
        public string? LastSecurityError { get; set; }

        // controller
        public TaskCompletionSource<bool> AnswerTcs { get; } = NewTcs<bool>();
        public TaskCompletionSource<VerifiedPeer?> HostVerifiedTcs { get; } = NewTcs<VerifiedPeer?>();
        public TaskCompletionSource<SessionApprovalResult> ApprovalTcs { get; } = NewTcs<SessionApprovalResult>();
        public VerifiedPeer? VerifiedRemote { get; set; }
        public PeerTrust RemoteTrust { get; set; }
        public HostHelloPayload? ReceivedHostHello { get; set; }

        // host
        public HostHelloPayload? SentHostHello { get; set; }
        public CancellationTokenSource? ApprovalCts { get; set; }
        public int HelloHandled;
    }

    private sealed class CallbackLeg
    {
        public required string ConnId { get; init; }
        public required RTCPeerConnection Pc { get; init; }
        public required PathOpener Opener { get; init; }
        public string? OfferSdp { get; set; }
        public string? AnswerSdp { get; set; }
        public bool RemoteSet { get; set; }
        public bool OfferSent { get; set; }
        public ConcurrentQueue<RTCIceCandidateInit> PendingRemote { get; } = new();
        public ConcurrentQueue<object> OutgoingBeforeOffer { get; } = new();
        public bool HasPath => Pc.iceConnectionState is RTCIceConnectionState.connected;
    }

    private PathOpener CreateOpener(Attempt attempt, RTCPeerConnection pc, string role, bool isOfferer, bool peerOpensFirst) =>
        new(pc, role, isOfferer, peerOpensFirst, enabled: !TestLegacyPath, OpenerTargetAllowed, logger, attempt.Cts.Token)
        {
            // Asked when the peer's address arrives: its answer, which says what kind of network it has, is known by then.
            PeerPortIsUncertain = () => attempt.RemoteNat == NatKind.Strict && Nat != NatKind.Strict
        };

    private static bool IsTrue(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static NatKind ReadNat(JsonElement payload) =>
        payload.TryGetProperty("myremoteNat", out var v) && v.ValueKind == JsonValueKind.String &&
        Enum.TryParse<NatKind>(v.GetString(), out var kind) && Enum.IsDefined(kind) ? kind : NatKind.Unknown;

    private async Task MeasureNatAsync(CancellationToken ct)
    {
        try
        {
            _measuringNat = true;
            _natKind = NatKind.Unknown;
            _natKind = await NatProbe.RunAsync(_stunServer, ct).ConfigureAwait(false);
            logger.LogInformation("Network type for direct connections: {Kind}", _natKind);
        }
        catch (OperationCanceledException) { /* stopping */ }
        catch (Exception ex) { logger.LogInformation("Network type check failed: {Message}", ex.Message); }
        finally { _measuringNat = false; }
    }

    // ───────────────────────────── Signaling ─────────────────────────────

    public void StartSignaling(DeviceIdentity localIdentity, AppSettings settings)
    {
        StopSignaling();
        _localIdentity = localIdentity;
        _localPeerId = ToPeerId(localIdentity.DeviceId);
        if (settings.SignalingToken is { Length: >= 8 and <= 64 } stable && stable.All(char.IsAsciiLetterOrDigit))
        {
            _signalingToken = stable;
        }
        UpdateIceSettings(settings);
        _customSignalingUrl = settings.CustomSignalingUrl;

        if (!HasTurnRelay)
        {
            logger.LogInformation("No TURN relay configured: internet sessions use direct P2P or reverse connections (free).");
        }

        _signalingCts = new CancellationTokenSource();
        var ct = _signalingCts.Token;
        _ = Task.Run(() => SignalingLoopAsync(ct), ct);
        _ = Task.Run(() => MeasureNatAsync(ct), ct);
        if (_reverseEnabled)
        {
            _ = Task.Run(() => upnp.DiscoverAsync(ct), ct); // warm up so the first connect is fast
        }
    }

    public bool SignalingSettingsDiffer(AppSettings settings) =>
        !string.Equals(_customSignalingUrl, settings.CustomSignalingUrl, StringComparison.Ordinal);

    public void UpdateIceSettings(AppSettings settings)
    {
        _stunServer = settings.StunServer;
        _customTurnServer = settings.CustomTurnServer;
        _turnUsername = settings.TurnUsername;
        _turnPassword = settings.TurnPassword;
        _reverseEnabled = settings.EnableReverseConnections;
        _outgoing?.UpdateIceSettings(settings);
    }

    public void StopSignaling()
    {
        _signalingCts?.Cancel();
        _signalingCts?.Dispose();
        _signalingCts = null;
        _signalingRegistered = false;
        var ws = _ws;
        _ws = null;
        if (ws is null) return;
        try
        {
            // Say goodbye properly so the server frees our Device ID immediately.
            if (ws.State == WebSocketState.Open)
            {
                ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(TimeSpan.FromSeconds(1));
            }
        }
        catch { /* best effort */ }
        try { ws.Dispose(); } catch { /* ignore */ }
    }

    /// <summary>Re-registers right away (used when the PC switches network, e.g. Wi-Fi → hotspot).</summary>
    public void ReconnectSignalingNow()
    {
        if (_localIdentity is null || _signalingCts is null) return;
        logger.LogInformation("Network changed: reconnecting to the signaling server");
        _signalingRetryFast = true;
        var ct = _signalingCts.Token;
        _ = Task.Run(() => MeasureNatAsync(ct), ct);
        try { _ws?.Abort(); } catch { /* the loop reconnects */ }
    }

    public static string ToPeerId(string deviceId) =>
        $"myremote-{deviceId.Replace("-", "").Trim()}";

    public static string FromPeerId(string peerId)
    {
        var raw = peerId.StartsWith("myremote-", StringComparison.OrdinalIgnoreCase)
            ? peerId["myremote-".Length..]
            : peerId;
        return raw.Length == 9 ? $"{raw[..3]}-{raw[3..6]}-{raw[6..9]}" : raw;
    }

    private Uri BuildSignalingUri()
    {
        var token = _signalingToken;
        if (!string.IsNullOrWhiteSpace(_customSignalingUrl) &&
            Uri.TryCreate(_customSignalingUrl, UriKind.Absolute, out var custom))
        {
            var sep = string.IsNullOrEmpty(custom.Query) ? "?" : "&";
            var key = custom.Query.Contains("key=", StringComparison.OrdinalIgnoreCase) ? "" : "key=peerjs&";
            return new Uri($"{custom}{sep}{key}id={Uri.EscapeDataString(_localPeerId)}&token={token}&version=1.5.4");
        }

        return new Uri($"wss://{DefaultPeerJsHost}/peerjs?key=peerjs&id={Uri.EscapeDataString(_localPeerId)}&token={token}&version=1.5.4");
    }

    /// <summary>Splits a comma/space separated TURN list and normalizes "host:port" to "turn:host:port".</summary>
    public static IReadOnlyList<string> ParseTurnUrls(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(u => u.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) || u.StartsWith("turns:", StringComparison.OrdinalIgnoreCase)
                ? u
                : $"turn:{u}")
            .ToList();
    }

    internal List<RTCIceServer> BuildIceServers()
    {
        if (TestStunOnly is { } only) return [new RTCIceServer { urls = $"stun:{only}" }];
        var stun = string.IsNullOrWhiteSpace(_stunServer)
            ? "stun:stun.l.google.com:19302"
            : $"stun:{_stunServer.Replace("stun:", "", StringComparison.OrdinalIgnoreCase)}";

        var list = new List<RTCIceServer>
        {
            new() { urls = stun },
            new() { urls = "stun:stun.cloudflare.com:3478" }
        };

        // No public TURN fallback: the old "openrelay.metered.ca" no longer issues relay candidates (verified 2026-11-28).
        foreach (var url in ParseTurnUrls(_customTurnServer))
        {
            list.Add(new RTCIceServer { urls = url, username = _turnUsername, credential = _turnPassword });
        }

        return list;
    }

    private async Task SignalingLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _signalingRegistered = false;
                var ws = new ClientWebSocket();
                // Notice by itself when the network silently went away, instead of looking online forever.
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
                _ws = ws;
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    limit.CancelAfter(TimeSpan.FromSeconds(15));
                    await ws.ConnectAsync(BuildSignalingUri(), limit.Token).ConfigureAwait(false);
                }
                logger.LogInformation("Connected to internet signaling as {PeerId}", _localPeerId);

                using var hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        while (!hbCts.IsCancellationRequested && ws.State == WebSocketState.Open)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(20), hbCts.Token).ConfigureAwait(false);
                            await SendSignalAsync(new { type = "HEARTBEAT" }, hbCts.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { /* normal */ }
                }, hbCts.Token);

                var buffer = new byte[64 * 1024];
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                        if (res.MessageType == WebSocketMessageType.Close) break;
                        ms.Write(buffer, 0, res.Count);
                        if (ms.Length > 256 * 1024) throw new InvalidDataException("Oversized signaling message.");
                    } while (!res.EndOfMessage);

                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        logger.LogInformation("Signaling server closed the connection ({Status} {Reason}); reconnecting",
                            res.CloseStatus, res.CloseStatusDescription);
                        break;
                    }
                    var json = Encoding.UTF8.GetString(ms.ToArray());
                    if (json.Contains("\"ERROR\"", StringComparison.Ordinal)) logger.LogInformation("Signaling server message: {Json}", json.Length > 300 ? json[..300] : json);
                    try
                    {
                        await HandleSignalMessageAsync(json, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning("Failed to handle signaling message: {Message}", ex.Message);
                    }
                }

                hbCts.Cancel();
            }
            // Aborting the connection (network change) and the time limit also raise "cancelled": only stop when really asked to.
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogInformation("Signaling connection interrupted ({Message}); connecting again", ex.Message);
            }

            _signalingRegistered = false;
            try { _ws?.Dispose(); } catch { /* ignore */ }
            _ws = null;
            if (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(_signalingRetryFast ? 1 : 5), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                _signalingRetryFast = false;
            }
        }
    }

    private async Task HandleSignalMessageAsync(string json, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var typeProp)) return;
        var msgType = typeProp.GetString();
        var src = root.TryGetProperty("src", out var srcProp) ? srcProp.GetString() ?? string.Empty : string.Empty;

        if (_outgoing is { } other && other._attempt is { } otherAttempt &&
            string.Equals(src, otherAttempt.RemotePeerId, StringComparison.OrdinalIgnoreCase))
        {
            // Belongs to the connection this PC is making. Presence questions are still answered here.
            if (msgType == "CANDIDATE" && HandlePresence(root, src)) return;
            if (msgType == "EXPIRE" && _presenceProbes.TryGetValue(src, out var probe)) probe.Tcs.TrySetResult(false);
            await other.HandlePeerMessageAsync(root, msgType, src, ct).ConfigureAwait(false);
            return;
        }
        await HandlePeerMessageAsync(root, msgType, src, ct).ConfigureAwait(false);
    }

    private async Task HandlePeerMessageAsync(JsonElement root, string? msgType, string src, CancellationToken ct)
    {
        var attempt = _attempt;
        switch (msgType)
        {
            case "OPEN":
                _signalingRegistered = true;
                LastSignalingError = null;
                logger.LogInformation("Signaling registered as {PeerId}", _localPeerId);
                break;

            case "OFFER":
                if (attempt is { IsHost: false } && string.Equals(src, attempt.RemotePeerId, StringComparison.OrdinalIgnoreCase) &&
                    root.TryGetProperty("payload", out var op) && op.TryGetProperty("myremoteCallback", out var cbFlag) &&
                    cbFlag.ValueKind == JsonValueKind.String && cbFlag.GetString() == "host")
                {
                    logger.LogInformation("Received the host's own WebRTC leg from {Src}", src);
                    await HandleCallbackOfferAsync(attempt, op, ct).ConfigureAwait(false);
                    break;
                }
                if (_shared is not null)
                {
                    logger.LogInformation("Ignoring a connection request from {Src}: this PC is connecting to it", src);
                    break;
                }
                logger.LogInformation("Received connection offer from {Src}", src);
                await HandleIncomingOfferAsync(root, src, ct).ConfigureAwait(false);
                break;

            case "ANSWER":
                if (attempt is { IsHost: false }) HandleAnswer(attempt, root, src);
                else if (attempt is { IsHost: true }) HandleCallbackAnswer(attempt, root, src);
                break;

            case "CANDIDATE":
                if (HandlePresence(root, src)) break;
                HandleRemoteCandidate(root, src);
                break;

            case "EXPIRE":
                if (_presenceProbes.TryGetValue(src, out var expiredProbe)) expiredProbe.Tcs.TrySetResult(false);
                if (attempt is { IsHost: false } && string.Equals(src, attempt.RemotePeerId, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogInformation("Signaling server reports {Peer} is not online", src);
                    attempt.ApprovalTcs.TrySetResult(Fail($"Remote PC {FromPeerId(src)} is offline (MyRemote not running or not connected to the internet)."));
                    attempt.AnswerTcs.TrySetResult(false);
                }
                break;

            case "ID-TAKEN":
                LastSignalingError = "The internet service still holds this PC's previous connection; retrying (usually under a minute).";
                logger.LogWarning("Signaling server says Device ID {Id} is in use (old connection not yet expired, or another PC uses this identity); retrying", FromPeerId(_localPeerId));
                break;

            case "ERROR":
                var errMsg = root.TryGetProperty("payload", out var p) && p.TryGetProperty("msg", out var m) ? m.GetString() : msgType;
                LastSignalingError = errMsg;
                logger.LogWarning("Signaling server error: {Error}", errMsg);
                break;
        }
    }

    // ───────────────────────────── Controller ─────────────────────────────

    public async Task<SessionApprovalResult> ConnectAsync(
        DeviceIdentity localIdentity,
        string localDisplayName,
        string targetDeviceId,
        SessionPermissions requestedPermissions,
        CancellationToken cancellationToken = default,
        bool resume = false)
    {
        // Right after a network switch the PC may still be re-registering: wait briefly instead of failing at once.
        for (int i = 0; i < 40 && !IsSignalingConnected && !cancellationToken.IsCancellationRequested; i++)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
        if (!IsSignalingConnected)
        {
            return Fail(LastSignalingError ?? "This PC is not connected to the internet service yet. Check the internet connection and try again.");
        }

        // The other PC needs to know what kind of network this is (see PathOpener); right after a change it is still being measured.
        for (int i = 0; i < 25 && (_shared ?? this)._measuringNat && !cancellationToken.IsCancellationRequested; i++)
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        var targetPeerId = ToPeerId(targetDeviceId);
        if (string.Equals(targetPeerId, LocalPeerId, StringComparison.OrdinalIgnoreCase))
        {
            return Fail("That is this PC's own Device ID.");
        }

        if (!sessionManager.TryTransition(ConnectionState.Idle, ConnectionState.Connecting))
        {
            return Fail("Another session is already active or pending.");
        }

        var attempt = new Attempt
        {
            IsHost = false,
            RemotePeerId = targetPeerId,
            ConnId = $"dc_{Guid.NewGuid():N}",
            ExpectedDeviceId = targetDeviceId
        };
        ReplaceAttempt(attempt);
        attempt.LocalIdentity = localIdentity;
        attempt.LocalDisplayName = localDisplayName;
        attempt.Requested = requestedPermissions;
        attempt.Resume = resume;

        try
        {
            // 0. Optional free fallback: a one-time port the host can dial back to.
            if (_reverseEnabled)
            {
                var rl = await ReverseListener.StartAsync(upnp, logger, attempt.Cts.Token).ConfigureAwait(false);
                if (rl is not null)
                {
                    attempt.ReverseListener = rl;
                    rl.ChannelOpened += ch => AddControllerCandidate(attempt, ch, localIdentity, localDisplayName, requestedPermissions);
                }
            }

            var pc = new RTCPeerConnection(new RTCConfiguration { iceServers = BuildIceServers() });
            attempt.Pc = pc;
            var dc = await pc.createDataChannel("myremote").ConfigureAwait(false);
            // Register the channel before it opens so no early frame is missed; the binding is read when verifying.
            AddControllerCandidate(attempt,
                new DataChannelFrameChannel(dc, () => SessionHandshake.DtlsBinding(attempt.OfferSdp, attempt.AnswerSdp)) { Owner = pc },
                localIdentity, localDisplayName, requestedPermissions);
            dc.onopen += () =>
            {
                if (!IsCurrent(attempt)) return;
                attempt.DirectChannelOpened = true;
                logger.LogInformation("Direct P2P channel open");
            };
            attempt.Opener = CreateOpener(attempt, pc, "client", isOfferer: true, peerOpensFirst: false);
            WirePeerConnection(attempt, pc, "client");

            var offer = pc.createOffer();
            await pc.setLocalDescription(offer).ConfigureAwait(false);
            attempt.OfferSdp = attempt.Opener.PrepareOffer(offer.sdp);
            logger.LogInformation("Sending connection offer to {RemotePeerId} (reverse fallback: {Reverse})", attempt.RemotePeerId, attempt.ReverseListener is not null);

            await SendSignalAsync(new
            {
                type = "OFFER",
                dst = attempt.RemotePeerId,
                payload = new
                {
                    sdp = new { type = "offer", sdp = attempt.OfferSdp },
                    type = "data",
                    connectionId = attempt.ConnId,
                    label = "myremote",
                    serialization = "binary",
                    myremoteReverse = attempt.ReverseListener?.Offer,
                    myremoteCallback = true,
                    myremoteOpens = !TestLegacyPath,
                    myremoteNat = Nat.ToString()
                }
            }, cancellationToken).ConfigureAwait(false);

            attempt.OfferSent = true;
            while (attempt.OutgoingCandidatesBeforeOffer.TryDequeue(out var queued))
            {
                await SendSignalAsync(queued, cancellationToken).ConfigureAwait(false);
            }

            // Phase 1: remote PC answers.
            if (!await WaitAsync(attempt.AnswerTcs.Task, AnswerTimeout, cancellationToken).ConfigureAwait(false))
            {
                return Abort(attempt, $"Remote PC {targetDeviceId} did not answer. It may be offline, already in a session, or running an older MyRemote version.");
            }

            ScheduleControllerDial(attempt, localIdentity, localDisplayName, requestedPermissions);

            // Phase 2: some channel works and the remote PC proves its identity.
            var verified = await WaitResultAsync(attempt.HostVerifiedTcs.Task, ChannelTimeout, cancellationToken).ConfigureAwait(false);
            if (verified is null)
            {
                logger.LogWarning(
                    "No verified channel. direct opened={Direct}, srflx={Srflx}, relay={Relay}, reverse offered={Reverse}, TURN={Turn}, this network={LocalNat}, other network={RemoteNat}",
                    attempt.DirectChannelOpened, attempt.SrflxCandidates, attempt.RelayCandidates, attempt.ReverseListener is not null, HasTurnRelay,
                    Nat, attempt.RemoteNat);
                var reason = attempt.LastSecurityError ?? DescribeNoPath(Nat, attempt.RemoteNat);
                return Abort(attempt, reason);
            }

            // Phase 3: the host user accepts.
            sessionManager.TryTransition(ConnectionState.Connecting, ConnectionState.AwaitingHostApproval);
            var approvalWait = ApprovalTimeout + TimeSpan.FromSeconds(15);
            if (!await WaitAsync(attempt.ApprovalTcs.Task, approvalWait, cancellationToken).ConfigureAwait(false))
            {
                return Abort(attempt, "The remote user did not accept the request in time.");
            }

            var result = await attempt.ApprovalTcs.Task.ConfigureAwait(false);
            if (!result.Approved) CleanupAttempt(attempt, result.Reason ?? "Rejected");
            return result;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Outgoing internet connection failed");
            return Abort(attempt, ex.Message);
        }
    }

    /// <summary>Says which side is in the way, as far as both PCs could measure it.</summary>
    internal static string DescribeNoPath(NatKind local, NatKind remote)
    {
        const string fixes = " What helps, free: use another network for this session (Wi-Fi instead of a phone hotspot, or the other way round), ask the " +
                             "internet provider for a public IP or IPv6, or try connecting the other way round.";
        string Where(NatKind kind) => (local == kind, remote == kind) switch
        {
            (true, true) => "Both networks",
            (true, false) => "This PC's network",
            _ => "The other PC's network"
        };

        if (local == NatKind.Blocked || remote == NatKind.Blocked)
        {
            return $"Could not open a path to the remote PC. {Where(NatKind.Blocked)} blocked direct connections (UDP)." + fixes;
        }
        if (local == NatKind.Strict || remote == NatKind.Strict)
        {
            return $"Could not open a path to the remote PC. {Where(NatKind.Strict)} changed its address for every connection " +
                   "(strict provider NAT), so the two PCs could not find each other directly." + fixes;
        }
        return "Could not open a path to the remote PC: it answered, but direct connections did not get through. " +
               "Make sure both PCs run the latest MyRemote and that Windows Firewall allows it." + fixes;
    }

    private void AddControllerCandidate(Attempt attempt, FrameChannel channel, DeviceIdentity localIdentity, string displayName, SessionPermissions requested)
    {
        lock (_attemptLock)
        {
            if (!IsCurrent(attempt) || attempt.Active is not null)
            {
                channel.Dispose();
                return;
            }
            attempt.Candidates.Add(channel);
        }

        logger.LogInformation("Channel candidate open: {Kind}", channel.Kind);
        channel.FrameReceived += (ch, type, payload) => _ = OnControllerFrameAsync(attempt, ch, type, payload, localIdentity, displayName, requested);
        channel.Closed += ch =>
        {
            if (IsCurrent(attempt) && ReferenceEquals(attempt.Active, ch)) CleanupAttempt(attempt, "Connection lost", lost: true);
        };
    }

    private async Task OnControllerFrameAsync(Attempt attempt, FrameChannel channel, WireMessageType type, byte[] payload,
        DeviceIdentity localIdentity, string displayName, SessionPermissions requested)
    {
        try
        {
            if (!IsCurrent(attempt)) return;

            if (ReferenceEquals(attempt.Active, channel) && sessionManager.State == ConnectionState.Connected)
            {
                SessionFrameDispatcher.Dispatch(this, type, payload, isHost: false);
                return;
            }

            if (type == WireMessageType.HostHello && attempt.Active is null)
            {
                var hh = JsonSerializer.Deserialize<HostHelloPayload>(payload);
                var (host, error) = SessionHandshake.VerifyHostHello(hh, channel.Binding, attempt.ExpectedDeviceId);
                if (host is null)
                {
                    attempt.LastSecurityError = error;
                    logger.LogWarning("Rejected identity on {Kind}: {Error}", channel.Kind, error);
                    SecurityAlert?.Invoke(this, error!);
                    channel.Dispose();
                    return;
                }

                lock (_attemptLock)
                {
                    if (attempt.Active is not null) { channel.Dispose(); return; }
                    attempt.Active = channel;
                    foreach (var other in attempt.Candidates.Where(c => !ReferenceEquals(c, channel)).ToList()) other.Dispose();
                    attempt.Candidates.Clear();
                    attempt.Candidates.Add(channel);
                }

                // The unused paths are released: no listening port left open, no idle peer connection.
                CloseUnusedPeerConnections(attempt, channel);
                _ = DisposeReverseListenerAsync(attempt);

                var trustLevel = await trust.CheckAsync(host).ConfigureAwait(false);
                if (trustLevel == PeerTrust.KeyMismatch)
                {
                    var msg = PeerTrustService.MismatchMessage(host.DeviceId);
                    SecurityAlert?.Invoke(this, msg);
                    attempt.ApprovalTcs.TrySetResult(Fail(msg));
                    attempt.HostVerifiedTcs.TrySetResult(null);
                    attempt.LastSecurityError = msg;
                    return;
                }

                attempt.VerifiedRemote = host;
                attempt.RemoteTrust = trustLevel;
                attempt.ReceivedHostHello = hh;
                var hello = SessionHandshake.CreateHello(signer, localIdentity.DeviceId, displayName, requested, channel.Binding, hh!) with { Resume = attempt.Resume };
                await channel.SendAsync(WireMessageType.HelloRequest, JsonSerializer.SerializeToUtf8Bytes(hello), CancellationToken.None).ConfigureAwait(false);
                logger.LogInformation("Remote PC verified as {DeviceId} over {Kind} ({Trust})", host.DeviceId, channel.Kind, trustLevel);
                attempt.AnswerTcs.TrySetResult(true); // a verified channel proves the PC answered (its ANSWER may arrive later)
                attempt.HostVerifiedTcs.TrySetResult(host);
                return;
            }

            if (type == WireMessageType.ApprovalResponse && ReferenceEquals(attempt.Active, channel) && attempt.VerifiedRemote is { } remote)
            {
                var approval = JsonSerializer.Deserialize<ApprovalPayload>(payload);
                if (approval is null || !approval.Approved || string.IsNullOrWhiteSpace(approval.SessionToken))
                {
                    attempt.ApprovalTcs.TrySetResult(Fail(InputSanitizer.ChatText(approval?.Reason) is { Length: > 0 } r ? r : "Rejected by host."));
                    return;
                }

                await trust.PinAsync(remote, remote.DeviceId).ConfigureAwait(false);
                channel.MaxFrameBytes = WireFraming.MaxPayloadBytes;
                var granted = approval.GrantedPermissions & requested;
                sessionManager.StartSession(new RemoteSession(
                    Guid.NewGuid().ToString("N"),
                    localIdentity.DeviceId,
                    remote.DeviceId,
                    remote.DeviceId,
                    channel.Kind,
                    IsHost: false,
                    channel is TlsFrameChannel ? TransportMode.InternetReverse : TransportMode.InternetDirect,
                    granted,
                    DateTimeOffset.UtcNow,
                    approval.SessionToken,
                    remote.SecurityCode,
                    attempt.RemoteTrust == PeerTrust.Known));

                attempt.ApprovalTcs.TrySetResult(new SessionApprovalResult(true, granted, approval.SessionToken, null));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("Failed to handle {Type} frame: {Message}", type, ex.Message);
        }
    }

    private void HandleAnswer(Attempt attempt, JsonElement root, string src)
    {
        if (!string.Equals(src, attempt.RemotePeerId, StringComparison.OrdinalIgnoreCase)) return;
        if (attempt.Pc is null)
        {
            // The direct path was already dropped because another channel won; the answer still proves the PC is there.
            attempt.AnswerTcs.TrySetResult(true);
            return;
        }
        if (!root.TryGetProperty("payload", out var ansPayload) ||
            !ansPayload.TryGetProperty("sdp", out var ansSdp) ||
            !ansSdp.TryGetProperty("sdp", out var ansSdpStr))
        {
            return;
        }

        var connId = ansPayload.TryGetProperty("connectionId", out var cid) ? cid.GetString() ?? "" : "";
        if (!string.IsNullOrEmpty(connId) && connId != attempt.ConnId) return;

        if (ansSdpStr.GetString() is not { Length: > 0 and < 64 * 1024 } sdp || attempt.Opener is not { } opener) return;
        attempt.RemoteNat = ReadNat(ansPayload);
        var publicCandidates = new List<RTCIceCandidateInit>();
        opener.OnAnswered();
        var res = attempt.Pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = opener.TakeRemoteSdp(sdp, publicCandidates) });
        logger.LogInformation("Received answer; SetRemoteDescription => {Result}", res);
        if (res != SetDescriptionResultEnum.OK)
        {
            attempt.ApprovalTcs.TrySetResult(Fail($"Remote PC sent an invalid answer ({res})."));
            attempt.AnswerTcs.TrySetResult(false);
            return;
        }

        attempt.AnswerSdp = sdp;
        attempt.RemoteDescriptionSet = true;
        foreach (var c in publicCandidates) opener.OnRemoteCandidate(c);
        DrainPendingCandidates(attempt);

        if (ansPayload.TryGetProperty("myremoteReverse", out var rev) && rev.ValueKind == JsonValueKind.Object)
        {
            try { attempt.PeerReverseOffer = rev.Deserialize<ReverseOfferInfo>(); } catch (JsonException) { /* ignore malformed */ }
        }

        attempt.AnswerTcs.TrySetResult(true);
    }

    /// <summary>Controller: if nothing has verified shortly after the answer, dial the host's own listener (if it offered one).</summary>
    private void ScheduleControllerDial(Attempt attempt, DeviceIdentity localIdentity, string displayName, SessionPermissions requested)
    {
        var offer = attempt.PeerReverseOffer;
        if (offer is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var sameLan = ReverseEndpointPolicy.HasSameLanTarget(offer, ReverseEndpointPolicy.LocalSubnets()) &&
                              (IsOnLocalNetwork?.Invoke(FromPeerId(attempt.RemotePeerId)) ?? false);
                await Task.Delay(sameLan ? TimeSpan.FromMilliseconds(300) : ReverseDialDelay + TimeSpan.FromSeconds(1), attempt.Cts.Token).ConfigureAwait(false);
                if (!IsCurrent(attempt) || attempt.Active is not null) return;
                var channel = await ReverseDialer.DialAsync(offer, logger, attempt.Cts.Token,
                    sameLan ? "Local network (TLS)" : "Reverse connection (you dialed the client)").ConfigureAwait(false);
                if (channel is null) return;
                AddControllerCandidate(attempt, channel, localIdentity, displayName, requested);
                channel.StartReading();
            }
            catch (OperationCanceledException) { /* attempt ended */ }
        });
    }

    // ───────────────────────────── Host ─────────────────────────────

    private async Task HandleIncomingOfferAsync(JsonElement root, string srcPeer, CancellationToken ct)
    {
        if (_localIdentity is null || string.IsNullOrEmpty(srcPeer) || srcPeer.Length > 64) return;
        if (!securityService.CheckRateLimit(srcPeer, maxRequestsPerWindow: 5, windowSeconds: 30) ||
            !securityService.CheckRateLimit("internet:global", maxRequestsPerWindow: 20, windowSeconds: 60))
        {
            logger.LogWarning("Rate-limited connection offer from {Src}", srcPeer);
            return;
        }

        if (!root.TryGetProperty("payload", out var payload) ||
            !payload.TryGetProperty("sdp", out var sdpObj) ||
            !sdpObj.TryGetProperty("sdp", out var sdpStr) ||
            sdpStr.GetString() is not { Length: > 0 and < 64 * 1024 } offerSdp)
        {
            return;
        }

        ReverseOfferInfo? reverseInfo = null;
        if (payload.TryGetProperty("myremoteReverse", out var rev) && rev.ValueKind == JsonValueKind.Object)
        {
            try { reverseInfo = rev.Deserialize<ReverseOfferInfo>(); } catch (JsonException) { /* ignore malformed */ }
        }

        if (!sessionManager.TryTransition(ConnectionState.Idle, ConnectionState.Connecting))
        {
            logger.LogInformation("Ignoring offer from {Src}: another session is active or pending", srcPeer);
            return;
        }

        var attempt = new Attempt
        {
            IsHost = true,
            RemotePeerId = srcPeer,
            ConnId = payload.TryGetProperty("connectionId", out var cid) ? cid.GetString() ?? "" : "",
            ExpectedDeviceId = null,
            OfferSdp = offerSdp
        };
        ReplaceAttempt(attempt, keepCandidatesFrom: srcPeer);
        var identity = _localIdentity;

        try
        {
            if (_reverseEnabled)
            {
                var rl = await ReverseListener.StartAsync(upnp, logger, attempt.Cts.Token, "Reverse connection (technician dialed in)").ConfigureAwait(false);
                if (rl is not null)
                {
                    attempt.ReverseListener = rl;
                    rl.ChannelOpened += ch => _ = HostActivateAsync(attempt, ch, identity);
                }
            }

            var pc = new RTCPeerConnection(new RTCConfiguration { iceServers = BuildIceServers() });
            attempt.Pc = pc;
            pc.ondatachannel += dc =>
            {
                if (!IsCurrent(attempt) || TestDisableDirectPath || TestIgnoreControllerOfferedLeg) return;
                var channel = new DataChannelFrameChannel(dc, () => SessionHandshake.DtlsBinding(attempt.OfferSdp, attempt.AnswerSdp)) { Owner = pc };
                void Activate()
                {
                    attempt.DirectChannelOpened = true;
                    _ = HostActivateAsync(attempt, channel, identity);
                }
                if (dc.readyState == RTCDataChannelState.open) Activate();
                else dc.onopen += Activate;
            };
            var controllerOpensFirst = IsTrue(payload, "myremoteOpens");
            attempt.RemoteNat = ReadNat(payload);
            attempt.Opener = CreateOpener(attempt, pc, "host", isOfferer: false, controllerOpensFirst);
            WirePeerConnection(attempt, pc, "host");

            var publicCandidates = new List<RTCIceCandidateInit>();
            var setRes = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = attempt.Opener.TakeRemoteSdp(offerSdp, publicCandidates) });
            logger.LogInformation("SetRemoteDescription(Offer) => {Result}", setRes);
            if (setRes != SetDescriptionResultEnum.OK)
            {
                CleanupAttempt(attempt, $"Invalid offer ({setRes})");
                return;
            }

            attempt.RemoteDescriptionSet = true;
            foreach (var c in publicCandidates) attempt.Opener.OnRemoteCandidate(c);
            DrainPendingCandidates(attempt);

            var answer = pc.createAnswer();
            await pc.setLocalDescription(answer).ConfigureAwait(false);
            attempt.AnswerSdp = answer.sdp;

            await SendSignalAsync(new
            {
                type = "ANSWER",
                dst = attempt.RemotePeerId,
                payload = new
                {
                    sdp = new { type = "answer", sdp = answer.sdp },
                    type = "data",
                    connectionId = attempt.ConnId,
                    myremoteReverse = attempt.ReverseListener?.Offer,
                    myremoteNat = Nat.ToString()
                }
            }, ct).ConfigureAwait(false);

            // Second WebRTC leg offered by THIS side: ICE frequently succeeds only in one direction between two NATs.
            // With a controller that can follow, further attempts use new ports.
            if (IsTrue(payload, "myremoteCallback") && !TestDisableDirectPath)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        int legs = controllerOpensFirst && !TestLegacyPath ? MaxCallbackLegs : 1;
                        await Task.Delay(CallbackDelay, attempt.Cts.Token).ConfigureAwait(false);
                        for (int leg = 1; leg <= legs; leg++)
                        {
                            if (!IsCurrent(attempt) || attempt.Active is not null || attempt.DirectChannelOpened || attempt.Callback is { HasPath: true }) return;
                            await StartHostCallbackLegAsync(attempt, identity, leg, controllerOpensFirst).ConfigureAwait(false);
                            if (leg < legs) await Task.Delay(CallbackRetryInterval, attempt.Cts.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { /* attempt ended */ }
                    catch (Exception ex) { logger.LogInformation("Host WebRTC leg failed to start: {Message}", ex.Message); }
                });
            }

            // Free fallback: if direct P2P has not opened shortly, dial back to the controller.
            if (reverseInfo is not null)
            {
                // Same LAN: TCP/TLS is much faster than the WebRTC data channel, so dial immediately and let it win.
                var sameLan = ReverseEndpointPolicy.HasSameLanTarget(reverseInfo, ReverseEndpointPolicy.LocalSubnets()) &&
                              (IsOnLocalNetwork?.Invoke(FromPeerId(attempt.RemotePeerId)) ?? false);
                if (sameLan) logger.LogInformation("Requester is on the same local network; using a direct LAN connection");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(sameLan ? TimeSpan.Zero : ReverseDialDelay, attempt.Cts.Token).ConfigureAwait(false);
                        if (!IsCurrent(attempt) || attempt.Active is not null) return;
                        var channel = await ReverseDialer.DialAsync(reverseInfo, logger, attempt.Cts.Token,
                            sameLan ? "Local network (TLS)" : "Reverse connection (this PC dialed out)").ConfigureAwait(false);
                        if (channel is not null) await HostActivateAsync(attempt, channel, identity).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { /* attempt ended */ }
                });
            }

            // Release the slot if no channel ever proves itself.
            _ = Task.Delay(ChannelTimeout + TimeSpan.FromSeconds(5), CancellationToken.None).ContinueWith(_ =>
            {
                if (IsCurrent(attempt) && sessionManager.State == ConnectionState.Connecting)
                {
                    logger.LogWarning("Incoming connection from {Src} never completed (network path or handshake); releasing", srcPeer);
                    CleanupAttempt(attempt, "Incoming connection timed out");
                }
            }, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle incoming offer");
            CleanupAttempt(attempt, "Incoming offer failed");
        }
    }

    private async Task HostActivateAsync(Attempt attempt, FrameChannel channel, DeviceIdentity identity)
    {
        if (!SessionHandshake.IsUsableBinding(channel.Binding))
        {
            logger.LogWarning("{Kind} has no usable channel binding; ignored", channel.Kind);
            channel.Dispose();
            return;
        }

        lock (_attemptLock)
        {
            if (!IsCurrent(attempt) || attempt.Active is not null)
            {
                channel.Dispose();
                return;
            }
            attempt.Active = channel;
        }

        logger.LogInformation("Host using {Kind}", channel.Kind);
        CloseUnusedPeerConnections(attempt, channel);
        _ = DisposeReverseListenerAsync(attempt); // stop accepting, close the router port

        channel.FrameReceived += (ch, type, payload) => _ = OnHostFrameAsync(attempt, ch, type, payload, identity);
        channel.Closed += ch =>
        {
            if (IsCurrent(attempt) && ReferenceEquals(attempt.Active, ch)) CleanupAttempt(attempt, "Connection lost", lost: true);
        };
        if (channel is TlsFrameChannel tls) tls.StartReading();

        attempt.SentHostHello = SessionHandshake.CreateHostHello(signer, identity.DeviceId, channel.Binding);
        await channel.SendAsync(WireMessageType.HostHello, JsonSerializer.SerializeToUtf8Bytes(attempt.SentHostHello), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task OnHostFrameAsync(Attempt attempt, FrameChannel channel, WireMessageType type, byte[] payload, DeviceIdentity identity)
    {
        try
        {
            if (!IsCurrent(attempt) || !ReferenceEquals(attempt.Active, channel)) return;

            if (sessionManager.State == ConnectionState.Connected)
            {
                SessionFrameDispatcher.Dispatch(this, type, payload, isHost: true);
                return;
            }

            if (type != WireMessageType.HelloRequest || attempt.SentHostHello is null) return;
            if (Interlocked.Exchange(ref attempt.HelloHandled, 1) == 1) return;
            if (!sessionManager.TryTransition(ConnectionState.Connecting, ConnectionState.AwaitingHostApproval)) return;

            var hello = JsonSerializer.Deserialize<HelloPayload>(payload);
            var (requester, rejectReason) = SessionHandshake.VerifyHello(hello, channel.Binding, attempt.SentHostHello.HostNonce, identity.DeviceId);
            if (requester is not null && !string.Equals(requester.DeviceId, FromPeerId(attempt.RemotePeerId), StringComparison.Ordinal))
            {
                // Whoever proves an identity on this channel must be the device that sent the connection request.
                rejectReason = $"Identity mismatch: request came from {FromPeerId(attempt.RemotePeerId)} but {requester.DeviceId} answered. Blocked.";
                SecurityAlert?.Invoke(this, rejectReason);
                requester = null;
            }

            var trustLevel = PeerTrust.New;
            if (requester is not null)
            {
                trustLevel = await trust.CheckAsync(requester).ConfigureAwait(false);
                if (trustLevel == PeerTrust.KeyMismatch)
                {
                    rejectReason = PeerTrustService.MismatchMessage(requester.DeviceId);
                    SecurityAlert?.Invoke(this, rejectReason);
                }
            }

            if (rejectReason is not null)
            {
                logger.LogWarning("Rejecting internet peer {Peer}: {Reason}", attempt.RemotePeerId, rejectReason);
                await channel.SendAsync(WireMessageType.ApprovalResponse, JsonSerializer.SerializeToUtf8Bytes(
                    new ApprovalPayload(false, SessionPermissions.None, null, rejectReason)), CancellationToken.None).ConfigureAwait(false);
                CleanupAttempt(attempt, rejectReason);
                return;
            }

            var displayName = InputSanitizer.DisplayName(hello!.DisplayName, requester!.DeviceId);
            var req = new SessionRequest(
                Guid.NewGuid().ToString("N"),
                requester.DeviceId,
                displayName,
                $"Internet — {channel.Kind}",
                hello.RequestedPermissions,
                DateTimeOffset.UtcNow,
                hello.Nonce,
                requester.SecurityCode,
                trustLevel == PeerTrust.Known,
                hello.Resume);

            var approvalCts = new CancellationTokenSource(ApprovalTimeout);
            attempt.ApprovalCts = approvalCts;
            SessionApprovalResult approval;
            try
            {
                approval = IncomingApprovalHandler is not null
                    ? await IncomingApprovalHandler(req, approvalCts.Token).ConfigureAwait(false)
                    : Fail("No host handler.");
            }
            finally
            {
                attempt.ApprovalCts = null;
                approvalCts.Dispose();
            }

            // The requester may have left (or a new attempt replaced this one) while the dialog was open.
            if (!IsCurrent(attempt) || !channel.IsOpen)
            {
                logger.LogInformation("Approval result for {Peer} discarded: requester is gone", req.RequesterDeviceId);
                return;
            }

            var granted = approval.GrantedPermissions & hello.RequestedPermissions;
            await channel.SendAsync(WireMessageType.ApprovalResponse, JsonSerializer.SerializeToUtf8Bytes(
                new ApprovalPayload(approval.Approved, granted, approval.SessionToken, approval.Reason)), CancellationToken.None).ConfigureAwait(false);

            if (!approval.Approved || string.IsNullOrWhiteSpace(approval.SessionToken))
            {
                CleanupAttempt(attempt, approval.Reason ?? "Rejected by host");
                return;
            }

            await trust.PinAsync(requester, displayName).ConfigureAwait(false);
            channel.MaxFrameBytes = WireFraming.MaxPayloadBytes;
            sessionManager.StartSession(new RemoteSession(
                req.RequestId,
                identity.DeviceId,
                req.RequesterDeviceId,
                req.RequesterDisplayName,
                req.RequesterIpAddress,
                IsHost: true,
                channel is TlsFrameChannel ? TransportMode.InternetReverse : TransportMode.InternetDirect,
                granted,
                DateTimeOffset.UtcNow,
                approval.SessionToken,
                requester.SecurityCode,
                trustLevel == PeerTrust.Known));
        }
        catch (Exception ex)
        {
            logger.LogWarning("Failed to handle {Type} frame: {Message}", type, ex.Message);
        }
    }

    // ───────────────────────────── Callback leg (host offers) ─────────────────────────────

    private async Task StartHostCallbackLegAsync(Attempt attempt, DeviceIdentity identity, int number, bool controllerIsAware)
    {
        CloseCallbackLeg(attempt); // a retry uses a new socket, so it gets a new public port
        var pc = new RTCPeerConnection(new RTCConfiguration { iceServers = BuildIceServers() });
        var role = $"host-leg{number + 1}";
        var leg = new CallbackLeg
        {
            ConnId = $"cb_{Guid.NewGuid():N}",
            Pc = pc,
            Opener = CreateOpener(attempt, pc, role, isOfferer: true, peerOpensFirst: controllerIsAware)
        };
        attempt.Callback = leg;
        var dc = await pc.createDataChannel("myremote").ConfigureAwait(false);
        var channel = new DataChannelFrameChannel(dc, () => SessionHandshake.DtlsBinding(leg.OfferSdp, leg.AnswerSdp)) { Owner = pc };
        dc.onopen += () =>
        {
            if (!IsCurrent(attempt)) return;
            attempt.DirectChannelOpened = true;
            logger.LogInformation("Host-offered WebRTC leg open");
            _ = HostActivateAsync(attempt, channel, identity);
        };
        WireCallbackPeerConnection(attempt, leg, role, canSendCandidates: () => leg.OfferSent);

        var offer = pc.createOffer();
        await pc.setLocalDescription(offer).ConfigureAwait(false);
        leg.OfferSdp = leg.Opener.PrepareOffer(offer.sdp);
        logger.LogInformation("Starting host-offered WebRTC leg {Number} to {Peer}", number, attempt.RemotePeerId);
        await SendSignalAsync(new
        {
            type = "OFFER",
            dst = attempt.RemotePeerId,
            payload = new
            {
                sdp = new { type = "offer", sdp = leg.OfferSdp },
                type = "data",
                connectionId = leg.ConnId,
                label = "myremote",
                serialization = "binary",
                myremoteCallback = "host",
                myremoteOpens = !TestLegacyPath
            }
        }, CancellationToken.None).ConfigureAwait(false);
        leg.OfferSent = true;
        while (leg.OutgoingBeforeOffer.TryDequeue(out var queued))
        {
            await SendSignalAsync(queued, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Controller: the host started its own leg; answer it and treat its channel as one more candidate.</summary>
    private async Task HandleCallbackOfferAsync(Attempt attempt, JsonElement payload, CancellationToken ct)
    {
        if (attempt.Active is not null || attempt.LocalIdentity is null) return;
        if (!payload.TryGetProperty("sdp", out var sdpObj) || !sdpObj.TryGetProperty("sdp", out var sdpStr) ||
            sdpStr.GetString() is not { Length: > 0 and < 64 * 1024 } offerSdp ||
            !payload.TryGetProperty("connectionId", out var cid) || cid.GetString() is not { Length: > 0 and <= 64 } connId)
        {
            return;
        }

        // A newer leg replaces an older one that found no path (bounded, so a peer cannot make us open sockets forever).
        if (attempt.Callback is { } old && (TestLegacyPath || old.HasPath || old.ConnId == connId)) return;
        if (++attempt.CallbackLegsSeen > MaxCallbackLegs) return;
        CloseCallbackLeg(attempt);

        var pc = new RTCPeerConnection(new RTCConfiguration { iceServers = BuildIceServers() });
        var role = $"client-leg{attempt.CallbackLegsSeen + 1}";
        var leg = new CallbackLeg
        {
            ConnId = connId,
            Pc = pc,
            OfferSdp = offerSdp,
            Opener = CreateOpener(attempt, pc, role, isOfferer: false, IsTrue(payload, "myremoteOpens"))
        };
        attempt.Callback = leg;
        pc.ondatachannel += dc =>
        {
            if (!IsCurrent(attempt)) return;
            AddControllerCandidate(attempt,
                new DataChannelFrameChannel(dc, () => SessionHandshake.DtlsBinding(leg.OfferSdp, leg.AnswerSdp)) { Owner = pc },
                attempt.LocalIdentity, attempt.LocalDisplayName, attempt.Requested);
        };
        WireCallbackPeerConnection(attempt, leg, role, canSendCandidates: () => true);

        var publicCandidates = new List<RTCIceCandidateInit>();
        var res = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = leg.Opener.TakeRemoteSdp(offerSdp, publicCandidates) });
        if (res != SetDescriptionResultEnum.OK)
        {
            logger.LogInformation("Host-offered leg rejected: {Result}", res);
            return;
        }
        leg.RemoteSet = true;
        foreach (var c in publicCandidates) leg.Opener.OnRemoteCandidate(c);
        while (leg.PendingRemote.TryDequeue(out var c)) leg.Opener.OnRemoteCandidate(c);

        var answer = pc.createAnswer();
        await pc.setLocalDescription(answer).ConfigureAwait(false);
        leg.AnswerSdp = answer.sdp;
        await SendSignalAsync(new
        {
            type = "ANSWER",
            dst = attempt.RemotePeerId,
            payload = new
            {
                sdp = new { type = "answer", sdp = answer.sdp },
                type = "data",
                connectionId = leg.ConnId
            }
        }, ct).ConfigureAwait(false);
    }

    private void HandleCallbackAnswer(Attempt attempt, JsonElement root, string src)
    {
        if (attempt.Callback is not { RemoteSet: false } leg || !string.Equals(src, attempt.RemotePeerId, StringComparison.OrdinalIgnoreCase)) return;
        if (!root.TryGetProperty("payload", out var ap) ||
            !ap.TryGetProperty("connectionId", out var cid) || cid.GetString() != leg.ConnId ||
            !ap.TryGetProperty("sdp", out var sdpObj) || !sdpObj.TryGetProperty("sdp", out var sdpStr) ||
            sdpStr.GetString() is not { Length: > 0 and < 64 * 1024 } sdp)
        {
            return;
        }

        var publicCandidates = new List<RTCIceCandidateInit>();
        leg.Opener.OnAnswered();
        if (leg.Pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = leg.Opener.TakeRemoteSdp(sdp, publicCandidates) }) != SetDescriptionResultEnum.OK) return;
        leg.AnswerSdp = sdp;
        leg.RemoteSet = true;
        foreach (var c in publicCandidates) leg.Opener.OnRemoteCandidate(c);
        while (leg.PendingRemote.TryDequeue(out var c)) leg.Opener.OnRemoteCandidate(c);
        logger.LogInformation("Host-offered leg answered");
    }

    private void WireCallbackPeerConnection(Attempt attempt, CallbackLeg leg, string role, Func<bool> canSendCandidates)
    {
        var pc = leg.Pc;
        pc.oniceconnectionstatechange += state =>
        {
            if (IsCurrent(attempt) && ReferenceEquals(attempt.Callback, leg)) logger.LogInformation("ICE state ({Role}): {State}", role, state);
        };

        pc.onicecandidate += candidate =>
        {
            if (candidate is null || !IsCurrent(attempt)) return;
            var text = candidate.ToString();
            logger.LogInformation("Local ICE candidate ({Role}): {Candidate}", role, text);
            var msg = new
            {
                type = "CANDIDATE",
                dst = attempt.RemotePeerId,
                payload = new
                {
                    candidate = new { candidate = text, sdpMid = candidate.sdpMid ?? "0", sdpMLineIndex = candidate.sdpMLineIndex },
                    type = "data",
                    connectionId = leg.ConnId
                }
            };
            leg.Opener.OnLocalCandidate(text, () =>
            {
                if (canSendCandidates()) _ = SendSignalAsync(msg, CancellationToken.None);
                else leg.OutgoingBeforeOffer.Enqueue(msg);
            });
        };

        pc.onconnectionstatechange += state =>
        {
            if (!IsCurrent(attempt)) return;
            logger.LogInformation("WebRTC state ({Role}): {State}", role, state);
            if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed &&
                attempt.Active is DataChannelFrameChannel { Owner: var owner } && ReferenceEquals(owner, pc))
            {
                CleanupAttempt(attempt, "Connection lost", lost: true);
            }
        };
    }

    // ───────────────────────────── ICE ─────────────────────────────

    private void WirePeerConnection(Attempt attempt, RTCPeerConnection pc, string role)
    {
        pc.onicecandidate += candidate =>
        {
            if (candidate is null || !IsCurrent(attempt)) return;
            var text = candidate.ToString();
            if (text.Contains("typ relay", StringComparison.Ordinal)) Interlocked.Increment(ref attempt.RelayCandidates);
            else if (text.Contains("typ srflx", StringComparison.Ordinal)) Interlocked.Increment(ref attempt.SrflxCandidates);
            logger.LogInformation("Local ICE candidate ({Role}): {Candidate}", role, text);

            var msg = new
            {
                type = "CANDIDATE",
                dst = attempt.RemotePeerId,
                payload = new
                {
                    candidate = new { candidate = text, sdpMid = candidate.sdpMid ?? "0", sdpMLineIndex = candidate.sdpMLineIndex },
                    type = "data",
                    connectionId = attempt.ConnId
                }
            };

            // PeerJS relays in order; a candidate sent before the OFFER would reach the host before it has a peer connection.
            void Send()
            {
                if (attempt.IsHost || attempt.OfferSent) _ = SendSignalAsync(msg, CancellationToken.None);
                else attempt.OutgoingCandidatesBeforeOffer.Enqueue(msg);
            }
            if (attempt.Opener is { } opener) opener.OnLocalCandidate(text, Send);
            else Send();
        };

        pc.oniceconnectionstatechange += state =>
        {
            if (IsCurrent(attempt)) logger.LogInformation("ICE state ({Role}): {State}", role, state);
        };

        pc.onconnectionstatechange += state =>
        {
            if (!IsCurrent(attempt)) return;
            logger.LogInformation("WebRTC state ({Role}): {State}", role, state);
            // Only fatal if the direct channel is the one in use; otherwise another path may still win.
            if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed &&
                attempt.Active is DataChannelFrameChannel { Owner: var owner } && ReferenceEquals(owner, pc))
            {
                CleanupAttempt(attempt, "Connection lost", lost: true);
            }
        };
    }

    private void HandleRemoteCandidate(JsonElement root, string src)
    {
        if (!root.TryGetProperty("payload", out var candPayload) ||
            !candPayload.TryGetProperty("candidate", out var candObj) ||
            !candObj.TryGetProperty("candidate", out var candStr) ||
            candStr.GetString() is not { Length: > 0 and < 1024 } text)
        {
            return;
        }

        var connId = candPayload.TryGetProperty("connectionId", out var cid) ? cid.GetString() ?? "" : "";
        var init = new RTCIceCandidateInit
        {
            candidate = text,
            sdpMid = candObj.TryGetProperty("sdpMid", out var mid) && mid.ValueKind == JsonValueKind.String ? mid.GetString() : "0",
            sdpMLineIndex = candObj.TryGetProperty("sdpMLineIndex", out var idx) && idx.ValueKind == JsonValueKind.Number ? (ushort)idx.GetInt32() : (ushort)0
        };

        var attempt = _attempt;
        if (attempt?.Callback is { } leg && connId == leg.ConnId &&
            string.Equals(src, attempt.RemotePeerId, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation("Remote ICE candidate (host-offered leg): {Candidate}", text);
            if (leg.RemoteSet) leg.Opener.OnRemoteCandidate(init);
            else if (leg.PendingRemote.Count < MaxPendingCandidates) leg.PendingRemote.Enqueue(init);
            return;
        }

        bool forCurrent = attempt?.Pc is not null &&
            string.Equals(src, attempt.RemotePeerId, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(connId) || connId == attempt.ConnId);

        if (forCurrent && attempt!.RemoteDescriptionSet)
        {
            logger.LogInformation("Remote ICE candidate: {Candidate}", text);
            attempt.Opener?.OnRemoteCandidate(init);
        }
        else if (attempt?.Pc is null || forCurrent)
        {
            // Arrived before the OFFER/ANSWER was processed; keep it (bounded) until it can be applied.
            if (_pendingRemoteCandidates.Count < MaxPendingCandidates)
            {
                _pendingRemoteCandidates.Enqueue(new PendingCandidate(src, connId, init));
            }
        }
    }

    private void DrainPendingCandidates(Attempt attempt)
    {
        if (attempt.Pc is null || attempt.Opener is not { } opener) return;
        int count = _pendingRemoteCandidates.Count;
        for (int i = 0; i < count && _pendingRemoteCandidates.TryDequeue(out var c); i++)
        {
            bool matches = string.Equals(c.Src, attempt.RemotePeerId, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(c.ConnId) || string.IsNullOrEmpty(attempt.ConnId) || c.ConnId == attempt.ConnId);
            if (matches)
            {
                logger.LogInformation("Applying queued remote ICE candidate: {Candidate}", c.Init.candidate);
                opener.OnRemoteCandidate(c.Init);
            }
        }
    }

    // ───────────────────────────── Sending ─────────────────────────────

    public Task SendRawAsync(WireMessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        var channel = _attempt?.Active;
        return channel is { IsOpen: true } ? SafeSendAsync(channel, type, payload, ct) : Task.CompletedTask;
    }

    private async Task SafeSendAsync(FrameChannel channel, WireMessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        try
        {
            await channel.SendAsync(type, payload, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Send failed for {Type}: {Message}", type, ex.Message);
        }
    }

    public Task SendTokenJsonAsync<T>(WireMessageType type, T data, CancellationToken ct = default)
    {
        var token = sessionManager.CurrentSession?.SessionToken;
        if (string.IsNullOrEmpty(token)) return Task.CompletedTask;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new TokenEnvelope<T>(token, data));
        return SendRawAsync(type, bytes, ct);
    }

    public async Task DisconnectAsync(string reason = "Disconnected by user")
    {
        // End first, say goodbye second: "End" must work at once, also when the link is dead.
        if (_attempt is not { } attempt || !DetachAttempt(attempt)) return;
        FinishAttempt(attempt, reason, lost: false);
        if (attempt.Active is { IsOpen: true } channel)
        {
            // Closing the channel right away would throw the message away, and the other PC would take it for a lost connection.
            await Task.WhenAny(SafeSendAsync(channel, WireMessageType.Disconnect, Encoding.UTF8.GetBytes(reason), CancellationToken.None), Task.Delay(500)).ConfigureAwait(false);
            for (int i = 0; i < 30 && channel.IsOpen && channel.BufferedBytes > 0; i++) await Task.Delay(25).ConfigureAwait(false);
            await Task.Delay(250).ConfigureAwait(false);
        }
        DisposeAttemptResources(attempt);
    }

    public void Drop(string reason)
    {
        if (_attempt is { } attempt) CleanupAttempt(attempt, reason, lost: true);
    }

    public bool ConnectionLost { get; private set; }

    // ISessionFrameSink
    ISessionManager ISessionFrameSink.Sessions => sessionManager;
    ISecurityService ISessionFrameSink.Security => securityService;
    void ISessionFrameSink.RaiseScreenFrame(byte[] p) => ScreenFrameReceived?.Invoke(this, p);
    void ISessionFrameSink.RaiseScreenTiles(byte[] p) => ScreenTilesReceived?.Invoke(this, p);
    void ISessionFrameSink.RaiseCursorShape(byte shape) => CursorShapeReceived?.Invoke(this, shape);
    void ISessionFrameSink.RaisePeerFeatures(PeerFeature f) => PeerFeaturesReceived?.Invoke(this, f);
    void ISessionFrameSink.RaiseCopiedFiles(CopiedFilesPayload c) => CopiedFilesReceived?.Invoke(this, c);
    void ISessionFrameSink.RaiseCopiedFilesRequest(bool start) => CopiedFilesRequested?.Invoke(this, start);
    void ISessionFrameSink.RaiseFilesReady(FileDecisionPayload r) => FilesReadyReceived?.Invoke(this, r);
    void ISessionFrameSink.RaiseMonitorList(byte[] p) => MonitorListPayloadReceived?.Invoke(this, p);
    void ISessionFrameSink.RaiseInput(byte[] p) => InputCommandPayloadReceived?.Invoke(this, p);
    void ISessionFrameSink.RaiseSelectMonitor(int i) => SelectMonitorRequested?.Invoke(this, i);
    void ISessionFrameSink.RaiseQuality(QualityPayload q) => QualitySettingsReceived?.Invoke(this, q);
    void ISessionFrameSink.RaiseClipboard(string t) => ClipboardTextReceived?.Invoke(this, t);
    void ISessionFrameSink.RaiseChat(ChatPayload c) => ChatReceived?.Invoke(this, c);
    void ISessionFrameSink.RaiseFileOffer(byte[] p) => FileOfferPayloadReceived?.Invoke(this, p);
    void ISessionFrameSink.RaiseFileDecision(FileDecisionPayload d) => FileDecisionReceived?.Invoke(this, d);
    void ISessionFrameSink.RaiseFileChunk(FileChunkPayload c) => FileChunkReceived?.Invoke(this, c);
    void ISessionFrameSink.RaiseFileComplete(string id) => FileCompleteReceived?.Invoke(this, id);
    void ISessionFrameSink.RaiseVoice(byte[] pcm) => VoiceAudioReceived?.Invoke(this, pcm);
    void ISessionFrameSink.RaiseWallpaper(byte[] jpeg) => WallpaperReceived?.Invoke(this, jpeg);
    void ISessionFrameSink.RaiseControlRequest() => ControlRequested?.Invoke(this, EventArgs.Empty);
    void ISessionFrameSink.RaisePermissionRequest(SessionPermissions requested) => PermissionsRequested?.Invoke(this, requested);
    void ISessionFrameSink.Touch() => LastReceivedUtc = DateTime.UtcNow;
    void ISessionFrameSink.RaisePermissions(SessionPermissions p) => PermissionsUpdated?.Invoke(this, p);
    void ISessionFrameSink.RemoteDisconnect(string reason)
    {
        if (_attempt is { } a) CleanupAttempt(a, reason);
    }

    // ───────────────────────────── Cleanup ─────────────────────────────

    private bool IsCurrent(Attempt attempt) => ReferenceEquals(_attempt, attempt);

    private void ReplaceAttempt(Attempt next, string? keepCandidatesFrom = null)
    {
        Attempt? previous;
        lock (_attemptLock)
        {
            previous = _attempt;
            _attempt = next;
            // Keep early ICE candidates sent by the peer whose OFFER we're about to process.
            var keep = keepCandidatesFrom is null
                ? []
                : _pendingRemoteCandidates.Where(c => string.Equals(c.Src, keepCandidatesFrom, StringComparison.OrdinalIgnoreCase)).ToList();
            _pendingRemoteCandidates.Clear();
            foreach (var c in keep) _pendingRemoteCandidates.Enqueue(c);
        }

        if (previous is not null) DisposeAttemptResources(previous);
    }

    private SessionApprovalResult Abort(Attempt attempt, string reason)
    {
        if (attempt.ApprovalTcs.Task.IsCompletedSuccessfully && !string.IsNullOrWhiteSpace(attempt.ApprovalTcs.Task.Result.Reason))
        {
            reason = attempt.ApprovalTcs.Task.Result.Reason!;
        }
        logger.LogWarning("Outgoing internet connection aborted: {Reason}", reason);
        CleanupAttempt(attempt, reason);
        return Fail(reason);
    }

    /// <summary>Ends an attempt/session. No-op for stale attempts, so old callbacks can never end a newer session.</summary>
    private void CleanupAttempt(Attempt attempt, string reason, bool lost = false)
    {
        if (!DetachAttempt(attempt)) return;
        DisposeAttemptResources(attempt);
        FinishAttempt(attempt, reason, lost);
    }

    private bool DetachAttempt(Attempt attempt)
    {
        lock (_attemptLock)
        {
            if (!IsCurrent(attempt)) return false;
            _attempt = null;
            return true;
        }
    }

    private void FinishAttempt(Attempt attempt, string reason, bool lost)
    {
        attempt.AnswerTcs.TrySetResult(false);
        attempt.HostVerifiedTcs.TrySetResult(null);
        attempt.ApprovalTcs.TrySetResult(Fail(reason));

        if (sessionManager.CurrentSession is not null || sessionManager.State != ConnectionState.Idle)
        {
            ConnectionLost = lost;
            sessionManager.EndSession(reason);
            SessionDisconnected?.Invoke(this, reason);
        }
    }

    private void DisposeAttemptResources(Attempt attempt)
    {
        try { attempt.Cts.Cancel(); } catch (ObjectDisposedException) { }
        try { attempt.ApprovalCts?.Cancel(); } catch (ObjectDisposedException) { }
        List<FrameChannel> channels;
        lock (_attemptLock)
        {
            channels = [.. attempt.Candidates];
            if (attempt.Active is not null && !channels.Contains(attempt.Active)) channels.Add(attempt.Active);
            attempt.Candidates.Clear();
        }
        foreach (var ch in channels) ch.Dispose();
        ClosePeerConnection(attempt);
        CloseCallbackLeg(attempt);
        _ = DisposeReverseListenerAsync(attempt);
    }

    private static void CloseCallbackLeg(Attempt attempt)
    {
        var pc = attempt.Callback?.Pc;
        attempt.Callback = null;
        try { pc?.close(); } catch { /* ignore */ }
    }

    /// <summary>Closes every peer connection that does not carry the winning channel.</summary>
    private static void CloseUnusedPeerConnections(Attempt attempt, FrameChannel winner)
    {
        var owner = (winner as DataChannelFrameChannel)?.Owner;
        if (!ReferenceEquals(owner, attempt.Pc)) ClosePeerConnection(attempt);
        if (!ReferenceEquals(owner, attempt.Callback?.Pc)) CloseCallbackLeg(attempt);
    }

    private static void ClosePeerConnection(Attempt attempt)
    {
        var pc = attempt.Pc;
        attempt.Pc = null;
        try { pc?.close(); } catch { /* ignore */ }
    }

    private static async Task DisposeReverseListenerAsync(Attempt attempt)
    {
        var rl = attempt.ReverseListener;
        attempt.ReverseListener = null;
        if (rl is not null) await rl.DisposeAsync().ConfigureAwait(false);
    }

    private async Task SendSignalAsync(object obj, CancellationToken ct)
    {
        if (_shared is { } owner)
        {
            await owner.SendSignalAsync(obj, ct).ConfigureAwait(false);
            return;
        }
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open) return;

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        await _wsWriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ws?.State == WebSocketState.Open)
            {
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "SendSignalAsync failed");
        }
        finally
        {
            _wsWriteLock.Release();
        }
    }

    private static SessionApprovalResult Fail(string reason) => new(false, SessionPermissions.None, null, reason);

    private static TaskCompletionSource<T> NewTcs<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Waits for a task; false on timeout, otherwise its result for bool tasks (true for others).</summary>
    private static async Task<bool> WaitAsync(Task task, TimeSpan timeout, CancellationToken ct)
    {
        var finished = await Task.WhenAny(task, Task.Delay(timeout, ct)).ConfigureAwait(false);
        if (finished != task) return false;
        return task is not Task<bool> boolTask || boolTask.Result;
    }

    private static async Task<T?> WaitResultAsync<T>(Task<T?> task, TimeSpan timeout, CancellationToken ct) where T : class
    {
        var finished = await Task.WhenAny(task, Task.Delay(timeout, ct)).ConfigureAwait(false);
        return finished == task ? task.Result : null;
    }

    public void Dispose()
    {
        StopSignaling();
        if (_attempt is { } a) DisposeAttemptResources(a);
        _attempt = null;
        _wsWriteLock.Dispose();
    }

    private sealed record PendingCandidate(string Src, string ConnId, RTCIceCandidateInit Init);
}
