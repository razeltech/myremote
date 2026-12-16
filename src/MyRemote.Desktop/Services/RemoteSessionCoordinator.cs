using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Extensions.Logging;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.FileTransfer;
using MyRemote.Input;
using MyRemote.Network;
using MyRemote.Network.Protocol;
using MyRemote.ScreenCapture;

namespace MyRemote.Desktop.Services;

/// <summary>A transport with a running session, or the reason why there is none.</summary>
internal sealed record ReconnectResult(IPeerTransport? Transport, string Path, string? Error);

/// <summary>
/// Coordinates LAN discovery, LAN TLS & Internet WebRTC sessions, screen streaming, input injection, clipboard,
/// chat and file transfer. Host-side streaming is driven by <see cref="ISessionManager.SessionChanged"/>, so it
/// only ever starts after a session really exists.
/// </summary>
public sealed class RemoteSessionCoordinator : IDisposable
{
    private const int MaxClipboardChars = 256 * 1024;

    private readonly LanDiscoveryService _discovery;
    private readonly RemotePeerTransport _lanTransport;
    private readonly WebRtcPeerTransport _webRtcTransport;
    private readonly IScreenCaptureService _captureService;
    private readonly IInputInjector _inputInjector;
    private readonly FileTransferService _fileTransfer;
    private readonly ISecurityService _securityService;
    private readonly ISessionManager _sessionManager;
    private readonly ISessionHistoryRepository _historyRepository;
    private readonly ILogger<RemoteSessionCoordinator> _logger;

    private readonly VoiceAudioService _hostVoiceAudio = new();
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PeerSilenceLimit = TimeSpan.FromSeconds(15);

    internal const string ResumeRefused = "The remote PC no longer waits for this session.";
    private readonly SessionResume _resume = new();
    private RemoteSession? _lastSession; // with its newest permissions; survives the end of the session for a moment
    private DeviceIdentity? _identity;
    private (string DeviceId, string Ip, int Port)? _lanTarget;

    /// <summary>Automatic tests have no session panel; the app never continues a session without one.</summary>
    internal bool TestWithoutPanel { get; init; }

    /// <summary>Automatic tests: what <see cref="StartNode"/> and a first connection would have set, without starting them.</summary>
    internal void TestPrepare(DeviceIdentity identity, (string DeviceId, string Ip, int Port)? lanTarget)
    {
        _identity = identity;
        _lanTarget = lanTarget;
    }

    /// <summary>Technician's side: the screens of the remote PC, as sent at the start of the current session.</summary>
    public byte[]? RemoteMonitorList { get; private set; }
    private System.Threading.Timer? _heartbeatTimer;
    private DateTime _sessionStartedUtc;
    private SessionPermissions _hostOriginalGrant;
    private int _controlPromptOpen;
    private int _networkChangeStamp;
    private DateTime _lastBlockNoticeUtc = DateTime.MinValue;
    private readonly Dictionary<SessionPermissions, DateTime> _lastRequestByPerm = [];
    private ClipboardMonitor? _clipboardMonitor;
    private AppSettings _settings = new();
    private int _listenPort;
    private CancellationTokenSource? _streamCts;
    private string? _currentSessionId;
    private volatile int _activeMonitorIndex;
    private volatile int _targetFps = 30;
    private volatile int _jpegQuality = 75;
    private double _scale = 0.85;
    private long? _activeHistoryRowId;
    private readonly FilePasteService _filePaste;

    public RemoteSessionCoordinator(
        LanDiscoveryService discovery,
        RemotePeerTransport lanTransport,
        WebRtcPeerTransport webRtcTransport,
        IScreenCaptureService captureService,
        IInputInjector inputInjector,
        FileTransferService fileTransfer,
        ISecurityService securityService,
        ISessionManager sessionManager,
        ISessionHistoryRepository historyRepository,
        ILogger<RemoteSessionCoordinator> logger)
    {
        _discovery = discovery;
        _lanTransport = lanTransport;
        _webRtcTransport = webRtcTransport;
        _captureService = captureService;
        _inputInjector = inputInjector;
        _fileTransfer = fileTransfer;
        _securityService = securityService;
        _sessionManager = sessionManager;
        _historyRepository = historyRepository;
        _logger = logger;
        _filePaste = new FilePasteService(fileTransfer, sessionManager, securityService, logger);

        WireTransportEvents(_lanTransport);
        WireTransportEvents(_webRtcTransport);
        _sessionManager.SessionChanged += OnSessionChanged;

        _lanTransport.IncomingApprovalHandler = (req, ct) => HandleIncomingApprovalAsync(req, ct);
        _webRtcTransport.IncomingApprovalHandler = (req, ct) => HandleIncomingApprovalAsync(req, ct);
        _webRtcTransport.IsOnLocalNetwork = id => _discovery.CurrentPeers.Any(p => p.DeviceId == id);
        _webRtcTransport.PresenceContacts = id => _presenceContacts.Contains(id);
        _lanTransport.SecurityAlert += (_, msg) => SecurityAlert?.Invoke(this, msg);
        _webRtcTransport.SecurityAlert += (_, msg) => SecurityAlert?.Invoke(this, msg);
    }

    // ── Both directions at once ──
    private RemoteSessionCoordinator? _outgoing;
    private RemoteSessionCoordinator? _incoming;

    /// <summary>
    /// Sessions this PC starts run in <paramref name="outgoing"/>, with their own state, so that somebody can connect to
    /// this PC meanwhile. Nothing of one session (permissions, token, files, reconnect) is shared with the other.
    /// </summary>
    public void UseForOutgoing(RemoteSessionCoordinator outgoing)
    {
        _outgoing = outgoing;
        outgoing._incoming = this;
        _webRtcTransport.ShareSignalingWith(outgoing._webRtcTransport);
        outgoing._lanTransport.SecurityAlert += (_, msg) => SecurityAlert?.Invoke(this, msg);
        outgoing._webRtcTransport.SecurityAlert += (_, msg) => SecurityAlert?.Invoke(this, msg);
        outgoing.ThumbnailUpdated += (_, id) => ThumbnailUpdated?.Invoke(this, id);
    }

    /// <summary>State of the sessions this PC starts.</summary>
    public ISessionManager OutgoingSessions => (_outgoing ?? this)._sessionManager;

    private bool IsConnectedTo(string? deviceId) => deviceId is not null && _sessionManager.CurrentSession?.RemoteDeviceId == deviceId;
    private const string AlreadyConnectedHere = "That PC is connected to this PC right now. End that session first.";

    /// <summary>Raised (background thread) when a connection was blocked for a security reason.</summary>
    public event EventHandler<string>? SecurityAlert;

    public bool IsInternetSignalingReady => _webRtcTransport.IsSignalingConnected;
    public bool LastLanAttemptUnreachable => (_outgoing ?? this)._lanTransport.LastFailureUnreachable;
    public string? InternetSignalingError => _webRtcTransport.LastSignalingError;
    public bool HasTurnRelay => _webRtcTransport.HasTurnRelay;

    /// <summary>Raised (on a background thread) when this PC starts being controlled.</summary>
    public event EventHandler<RemoteSession>? HostSessionStarted;

    /// <summary>Raised (on a background thread) when the controller sends a chat message to this host.</summary>
    public event EventHandler<ChatPayload>? HostChatReceived;

    public event EventHandler<IReadOnlyList<DiscoveredPeer>>? PeersUpdated
    {
        add => _discovery.PeersUpdated += value;
        remove => _discovery.PeersUpdated -= value;
    }

    private void WireTransportEvents(IPeerTransport t)
    {
        _filePaste.Attach(t);
        t.InputCommandPayloadReceived += OnInputPayloadReceived;
        t.SelectMonitorRequested += (_, idx) => _activeMonitorIndex = idx;
        t.QualitySettingsReceived += (_, q) =>
        {
            _targetFps = Math.Clamp(q.TargetFps, 5, 60);
            _jpegQuality = Math.Clamp(q.JpegQuality, 20, 95);
            _scale = Math.Clamp(q.Scale, 0.25, 1.0);

            // Newer programs say what they understand. Answer once, so that they know the same about this PC.
            if (q.Features != PeerFeature.None && _sessionManager.CurrentSession is { IsHost: true } s && _peerFeatures?.Item1 != s.SessionId)
            {
                _peerFeatures = Tuple.Create(s.SessionId, q.Features);
                _ = t.SendTokenJsonAsync(WireMessageType.PeerFeatures, PeerFeature.All);
            }
        };
        t.ClipboardTextReceived += (_, text) =>
        {
            if (text.Length > MaxClipboardChars) return;
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_clipboardMonitor is not null) _clipboardMonitor.SetTextFromRemote(text);
                else try { Clipboard.SetDataObject(text, true); } catch { /* ignore */ }
            });
        };
        t.ChatReceived += (_, chat) =>
        {
            if (_sessionManager.CurrentSession is { IsHost: true })
            {
                HostChatReceived?.Invoke(this, chat);
                if (_hostPanel is { } panel) Application.Current?.Dispatcher.BeginInvoke(() => panel.AddRemoteChat(chat.SenderName, chat.Message));
            }
        };
        t.FileOfferPayloadReceived += (_, payload) => OnFileOfferReceived(t, payload);
        t.FileChunkReceived += OnFileChunkReceived;
        t.FileCompleteReceived += (_, id) => OnFileCompleteReceived(t, id);
        t.VoiceAudioReceived += (_, pcm) =>
        {
            if (_sessionManager.CurrentSession is { IsHost: true } && _sessionManager.HasPermission(SessionPermissions.VoiceChat))
            {
                _hostVoiceAudio.StartPlayback();
                _hostVoiceAudio.PlayAudio(pcm);
            }
        };
        t.SessionDisconnected += OnSessionDisconnected;
        t.MonitorListPayloadReceived += (_, list) => RemoteMonitorList = list;
        t.ControlRequested += (_, _) => OnPermissionsRequested(t, SessionPermissions.MouseInput | SessionPermissions.KeyboardInput);
        t.PermissionsRequested += (_, wanted) => OnPermissionsRequested(t, wanted);
        t.WallpaperReceived += (_, jpeg) =>
        {
            var session = _sessionManager.CurrentSession;
            if (session is null || session.IsHost) return;
            if (ThumbnailStore.TrySave(session.RemoteDeviceId, jpeg))
            {
                _logger.LogInformation("Saved wallpaper picture for {DeviceId}", session.RemoteDeviceId);
                ThumbnailUpdated?.Invoke(this, session.RemoteDeviceId);
            }
        };
    }

    /// <summary>Raised (background thread) when a remote device's wallpaper picture was stored.</summary>
    public event EventHandler<string>? ThumbnailUpdated;

    /// <summary>Must be called on the UI thread.</summary>
    public void StartNode(DeviceIdentity identity, AppSettings settings)
    {
        _settings = settings;
        _identity = identity;
        _targetFps = settings.TargetFps;
        _jpegQuality = settings.JpegQuality;

        _clipboardMonitor ??= new ClipboardMonitor();
        _clipboardMonitor.TextCopied += OnLocalClipboardText;
        _clipboardMonitor.FilesChanged += OnLocalFilesCopied;
        _filePaste.Clipboard = _clipboardMonitor;
        _ = Task.Run(FilePasteService.CleanOldPastes);
        _outgoing?.StartOutgoing(identity, settings, _clipboardMonitor);

        // Wi-Fi → hotspot etc.: re-register with the signaling server right away (debounced).
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) =>
        {
            var stamp = Interlocked.Increment(ref _networkChangeStamp);
            _ = Task.Delay(2000).ContinueWith(_ =>
            {
                if (stamp == Volatile.Read(ref _networkChangeStamp)) _webRtcTransport.ReconnectSignalingNow();
            }, TaskScheduler.Default);
        };

        // Tell the technician (in chat, at most every 10 s) why a click or key did nothing.
        _inputInjector.InputBlocked += target =>
        {
            if (DateTime.UtcNow - _lastBlockNoticeUtc < TimeSpan.FromSeconds(10)) return;
            _lastBlockNoticeUtc = DateTime.UtcNow;
            _logger.LogInformation("Blocked remote input to protected window: {Target}", target);
            if (CurrentTransport is { } t && _sessionManager.HasPermission(SessionPermissions.SessionChat))
            {
                var text = target == "MyRemote"
                    ? "MyRemote: you cannot control MyRemote's own window on this PC."
                    : $"MyRemote: {target} is protected on this PC; ask the user to do it or to allow it.";
                _ = t.SendTokenJsonAsync(WireMessageType.ChatText, new ChatPayload("MyRemote", text, DateTimeOffset.UtcNow));
            }
        };

        // Client's microphone → technician (two-way voice).
        _hostVoiceAudio.AudioCaptured += pcm =>
        {
            if (_sessionManager.CurrentSession is { IsHost: true } && _sessionManager.HasPermission(SessionPermissions.VoiceChat) &&
                CurrentTransport is { IsSessionActive: true } t)
            {
                _ = t.SendTokenBinaryAsync(_sessionManager, WireMessageType.VoiceAudio, string.Empty, pcm);
            }
        };

        _listenPort = settings.ListenPort;
        try
        {
            _lanTransport.StartListening(identity, settings.ListenPort);
        }
        catch (Exception ex)
        {
            // Another program owns the port: LAN/direct-IP incoming is unavailable, but Internet mode still works.
            _logger.LogError(ex, "Cannot listen on TCP {Port}; LAN/direct incoming connections disabled. Change the port in Settings.", settings.ListenPort);
        }
        _webRtcTransport.StartSignaling(identity, settings);

        if (settings.EnableLanDiscovery)
        {
            _discovery.Start(identity, settings.DisplayName, settings.ListenPort, settings.DiscoveryPort);
        }
    }

    private void StartOutgoing(DeviceIdentity identity, AppSettings settings, ClipboardMonitor clipboard)
    {
        _identity = identity;
        _settings = settings;
        _clipboardMonitor = clipboard;
        _filePaste.Clipboard = clipboard;
        clipboard.TextCopied += OnLocalClipboardText; // only what the user copies here, never what came from another PC
    }

    public void UpdateLiveSettings(DeviceIdentity identity, AppSettings settings)
    {
        _settings = settings;
        if (_outgoing is { } outgoing) outgoing._settings = settings;
        _targetFps = Math.Clamp(settings.TargetFps, 5, 60);
        _jpegQuality = Math.Clamp(settings.JpegQuality, 20, 95);

        bool idle = _sessionManager.State == ConnectionState.Idle;

        if (settings.ListenPort != _listenPort && idle)
        {
            try
            {
                _lanTransport.StartListening(identity, settings.ListenPort);
                _listenPort = settings.ListenPort;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not listen on port {Port}; keeping {OldPort}", settings.ListenPort, _listenPort);
                _lanTransport.StartListening(identity, _listenPort);
            }
        }

        if (!_webRtcTransport.IsSignalingConnected || (_webRtcTransport.SignalingSettingsDiffer(settings) && idle))
        {
            _webRtcTransport.StartSignaling(identity, settings);
        }
        else
        {
            _webRtcTransport.UpdateIceSettings(settings);
        }

        if (settings.EnableLanDiscovery)
        {
            _discovery.Start(identity, settings.DisplayName, settings.ListenPort, settings.DiscoveryPort);
        }
        else
        {
            _discovery.Stop();
        }
    }

    private IPeerTransport TransportFor(RemoteSession session) =>
        session.Transport == TransportMode.LanDirect ? _lanTransport : _webRtcTransport;

    private IPeerTransport? CurrentTransport =>
        _sessionManager.CurrentSession is { } s ? TransportFor(s) : null;

    // ───────────────────────────── Consent ─────────────────────────────

    private HostSessionWindow? _hostPanel;
    private volatile HashSet<string> _presenceContacts = new(StringComparer.Ordinal);

    /// <summary>Only these Device IDs (known devices, recent partners) get an answer to "are you online?".</summary>
    public void SetPresenceContacts(IEnumerable<string> deviceIds) =>
        _presenceContacts = new HashSet<string>(deviceIds, StringComparer.Ordinal);

    /// <summary>true online · false offline · null unknown (this PC not on the internet service, or no answer).</summary>
    public Task<bool?> ProbeOnlineAsync(string deviceId, CancellationToken ct = default) =>
        _webRtcTransport.ProbeOnlineAsync(deviceId, TimeSpan.FromSeconds(8), ct);

    private async Task<SessionApprovalResult> HandleIncomingApprovalAsync(SessionRequest request, CancellationToken ct)
    {
        if (_outgoing?.IsConnectedTo(request.RequesterDeviceId) == true)
        {
            _logger.LogInformation("Declined {Requester}: this PC is connected to it", request.RequesterDeviceId);
            return new SessionApprovalResult(false, SessionPermissions.None, null, "The remote PC is connected to this PC right now.");
        }

        var (answer, permissions) = _resume.Decide(request, DateTime.UtcNow);
        switch (answer)
        {
            case ResumeAnswer.Continue:
                _logger.LogInformation("{Requester} is back after a lost connection; continuing the accepted session", request.RequesterDeviceId);
                return new SessionApprovalResult(true, permissions, _securityService.GenerateSessionToken(), null);
            case ResumeAnswer.RefuseResume:
                _logger.LogInformation("{Requester} tried to continue a session that is over", request.RequesterDeviceId);
                return new SessionApprovalResult(false, SessionPermissions.None, null, ResumeRefused);
            case ResumeAnswer.RefuseBusy:
                _logger.LogInformation("Declined {Requester}: waiting for another PC to reconnect", request.RequesterDeviceId);
                return new SessionApprovalResult(false, SessionPermissions.None, null, "The remote PC is in another session right now. Please try again in a few minutes.");
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return new SessionApprovalResult(false, SessionPermissions.None, null, "Host UI not available.");
        }

        _logger.LogInformation("Incoming session request from {Requester} ({Endpoint})", request.RequesterDeviceId, request.RequesterIpAddress);

        if (_settings.OnlyKnownDevicesMayRequest && !request.IsKnownDevice)
        {
            _logger.LogInformation("Declined {Requester}: this PC only accepts known devices", request.RequesterDeviceId);
            return new SessionApprovalResult(false, SessionPermissions.None, null, "This PC only accepts connections from devices it already knows.");
        }

        var decisionTask = await dispatcher.InvokeAsync(() =>
        {
            if (_hostPanel is { } old)
            {
                try { old.CloseAsExpired(); } catch { /* already closing */ }
            }

            var panel = new HostSessionWindow(request, _settings, RemotePeerTransport.ApprovalTimeout);
            WireHostPanel(panel);
            _hostPanel = panel;
            ct.Register(() => dispatcher.BeginInvoke(() => panel.CloseAsExpired()));
            System.Media.SystemSounds.Exclamation.Play();
            panel.Show();
            panel.Topmost = true;   // a request must be seen…
            panel.Activate();
            panel.Topmost = false;  // …but not stay above everything afterwards
            return panel.Decision;
        }).Task.ConfigureAwait(false);

        var decision = await decisionTask.ConfigureAwait(false);
        if (!decision.Accepted || ct.IsCancellationRequested)
        {
            var reason = decision.Expired ? "The remote user did not answer in time." : "Rejected by host user.";
            _logger.LogInformation("Session request from {Requester} not accepted: {Reason}", request.RequesterDeviceId, reason);
            return new SessionApprovalResult(false, SessionPermissions.None, null, reason);
        }

        _inputInjector.ProtectSystemTools = decision.ProtectSystemTools;
        _logger.LogInformation("Session request from {Requester} accepted with {Permissions} (system tools protected: {Protect})",
            request.RequesterDeviceId, decision.Permissions, decision.ProtectSystemTools);

        // If the session never starts (requester left in the meantime), tell the user instead of hanging.
        var acceptedPanel = _hostPanel;
        _ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ =>
        {
            if (_sessionManager.CurrentSession is not { IsHost: true } && acceptedPanel is not null)
            {
                dispatcher.BeginInvoke(() => acceptedPanel.EndIfNeverConnected("The other PC left before the session started."));
            }
        }, TaskScheduler.Default);

        return new SessionApprovalResult(true, decision.Permissions, _securityService.GenerateSessionToken(), null);
    }

    private void WireHostPanel(HostSessionWindow panel)
    {
        panel.PermissionsChanged += perms => _ = SetHostPermissionsAsync(perms);
        panel.ProtectToolsChanged += on =>
        {
            _inputInjector.ProtectSystemTools = on;
            _logger.LogInformation("System tools protection {State}", on ? "on" : "off");
        };
        panel.ChatSend += text => _ = SendHostChatAsync(text);
        panel.MicToggle += () =>
        {
            var error = ToggleHostMicrophone();
            return (IsHostMicOn, error);
        };
        panel.EndRequested += () => _ = DisconnectAsync("Ended by the user of the remote PC");
        panel.RequestAnswered += (wanted, allow) => _ = AnswerPermissionRequestAsync(wanted, allow);
        panel.PendingRequestCleared += () => Interlocked.Exchange(ref _controlPromptOpen, 0);
        panel.Closed += (_, _) =>
        {
            Interlocked.Exchange(ref _controlPromptOpen, 0);
            if (!ReferenceEquals(_hostPanel, panel)) return;
            _hostPanel = null;
            _resume.Close(); // no waiting that the user cannot see
        };
    }

    /// <summary>Brings the session panel back (e.g. from the main window banner).</summary>
    public void ShowHostPanel()
    {
        if (_hostPanel is not { } panel) return;
        panel.RestoreFullPanel(activate: true);
    }

    private async void OnSessionChanged(object? sender, RemoteSession? session)
    {
        if (session is not null) _lastSession = session;
        if (session is null || session.SessionId == _currentSessionId) return; // end, or permission update
        _currentSessionId = session.SessionId;
        StartHeartbeat(session);

        if (!session.IsHost) return;
        if (!_resume.OnSessionStarted(session.RemoteDeviceId))
        {
            _logger.LogInformation("The user stopped waiting while the other PC was coming back");
            await DisconnectAsync("Ended by the user of the remote PC").ConfigureAwait(false);
            return;
        }
        _hostOriginalGrant = session.GrantedPermissions;
        if (_peerFeatures?.Item1 != session.SessionId)
        {
            // Not the picture settings the previous technician chose.
            _jpegQuality = Math.Clamp(_settings.JpegQuality, 20, 95);
            _scale = 0.85;
        }

        try
        {
            HostSessionStarted?.Invoke(this, session);
            if (_hostPanel is { } panel) Application.Current?.Dispatcher.BeginInvoke(() => panel.SetConnected(session));
            _activeHistoryRowId = await _historyRepository.RecordStartAsync(new SessionHistoryEntry(
                0, session.RemoteDeviceId, session.RemoteDisplayName, true, session.Transport,
                DateTimeOffset.UtcNow, null, "Active")).ConfigureAwait(false);

            await StartHostStreamingAsync(TransportFor(session), session.SessionId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start host streaming");
        }
    }

    // ───────────────────────────── Host streaming ─────────────────────────────

    private async Task StartHostStreamingAsync(IPeerTransport transport, string sessionId)
    {
        _activeMonitorIndex = 0;
        SessionViewerWindow.HideFromCapture(true); // the PC being helped from here is nobody else's business
        var monitors = _captureService.GetMonitors();
        await transport.SendRawAsync(WireMessageType.MonitorList, JsonSerializer.SerializeToUtf8Bytes(monitors)).ConfigureAwait(false);

        // The technician's lists show this PC's wallpaper (never a screenshot).
        var wallpaper = _settings.ShareWallpaper ? await Task.Run(WallpaperThumbnail.CreateJpeg).ConfigureAwait(false) : null;
        if (wallpaper is not null)
        {
            await transport.SendRawAsync(WireMessageType.WallpaperThumbnail, wallpaper).ConfigureAwait(false);
        }

        _streamCts?.Cancel();
        var cts = new CancellationTokenSource();
        _streamCts = cts;
        var ct = cts.Token;

        _ = Task.Run(() => StreamAsync(transport, sessionId, ct), ct);
    }

    /// <summary>What the technician's program can do; only counts for the session in which it was announced.</summary>
    private volatile Tuple<string, PeerFeature>? _peerFeatures;

    private bool PeerSupports(PeerFeature feature) =>
        _peerFeatures is { } f && f.Item1 == _sessionManager.CurrentSession?.SessionId && f.Item2.HasFlag(feature);

    private async Task StreamAsync(IPeerTransport transport, string sessionId, CancellationToken ct)
    {
        long waits = 0, updates = 0, bytes = 0;
        try
        {
            using var grabber = new ScreenGrabber();
            var frame = new RawFrame();
            var encoder = new ScreenTileEncoder();
            IReadOnlyList<MonitorDescriptor> monitors = [];
            long monitorsAt = 0;
            int shownMonitor = -1;
            RemoteCursorShape? sentCursor = null;

            while (!ct.IsCancellationRequested && transport.IsSessionActive && _sessionManager.CurrentSession?.SessionId == sessionId)
            {
                long started = Environment.TickCount64;

                // Nothing is queued up while the link is busy; afterwards the newest picture is sent.
                if (transport.IsCongested)
                {
                    waits++;
                    await Task.Delay(5, ct).ConfigureAwait(false);
                    continue;
                }

                if (_sessionManager.HasPermission(SessionPermissions.ViewScreen))
                {
                    if (PeerSupports(PeerFeature.ScreenTiles))
                    {
                        if (monitors.Count == 0 || started - monitorsAt > 2000)
                        {
                            monitors = _captureService.GetMonitors();
                            monitorsAt = started;
                        }
                        int index = _activeMonitorIndex;
                        var monitor = index >= 0 && index < monitors.Count ? monitors[index] : monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
                        if (monitor is not null)
                        {
                            if (shownMonitor != monitor.Index) { encoder.Reset(); shownMonitor = monitor.Index; }
                            if (grabber.Grab(monitor, TileScale(monitor), frame, () => _inputInjector.LastInjectedPosition))
                            {
                                int quality = Math.Clamp(_jpegQuality, 35, 85);
                                var update = encoder.Next(frame, quality, Math.Min(92, quality + 20), transport.FrameBudgetBytes, DateTime.UtcNow);
                                if (update is not null)
                                {
                                    var message = ScreenTileCodec.Write(update);
                                    updates++;
                                    bytes += message.Length;
                                    await transport.SendRawAsync(WireMessageType.ScreenTiles, message, ct).ConfigureAwait(false);
                                }
                            }
                            var cursor = ScreenGrabber.CurrentCursor();
                            if (cursor != sentCursor)
                            {
                                sentCursor = cursor;
                                await transport.SendRawAsync(WireMessageType.CursorShape, new[] { (byte)cursor }, ct).ConfigureAwait(false);
                            }
                        }
                    }
                    else
                    {
                        // MyRemote 1.0 on the technician's PC: whole pictures.
                        var whole = _captureService.CaptureMonitor(_activeMonitorIndex, Math.Clamp(_jpegQuality - 15, 30, 95), _scale, _inputInjector.LastInjectedPosition);
                        if (whole is not null)
                        {
                            updates++;
                            bytes += whole.JpegBytes.Length;
                            await transport.SendRawAsync(WireMessageType.ScreenFrame, whole.JpegBytes, ct).ConfigureAwait(false);
                        }
                    }
                }

                int delayMs = Math.Max(2, (1000 / Math.Clamp(_targetFps, 5, 60)) - (int)(Environment.TickCount64 - started));
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* session ended */ }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Host streaming loop stopped unexpectedly");
        }
        finally
        {
            _logger.LogInformation("Host streaming stopped: {Updates} updates, {Kb:N0} KB, waited {Waits} times for the connection", updates, bytes / 1024, waits);
        }
    }

    /// <summary>Text stays readable only at full size, so the picture is reduced just for very large screens or "Fastest".</summary>
    private double TileScale(MonitorDescriptor monitor)
    {
        if (_scale >= 0.99) return 1.0;
        return _scale >= 0.8 ? Math.Min(1.0, 2560.0 / monitor.Width) : _scale;
    }

    // ───────────────────────────── Controller connect ─────────────────────────────

    public async Task<SessionApprovalResult> ConnectToPeerAsync(
        DeviceIdentity localIdentity,
        string localDisplayName,
        string hostIp,
        int port,
        string remoteLabel,
        string? expectedDeviceId = null,
        CancellationToken cancellationToken = default)
    {
        if (IsConnectedTo(expectedDeviceId) && _outgoing is not null) return new SessionApprovalResult(false, SessionPermissions.None, null, AlreadyConnectedHere);
        if (_outgoing is { } outgoing)
        {
            return await outgoing.ConnectToPeerAsync(localIdentity, localDisplayName, hostIp, port, remoteLabel, expectedDeviceId, cancellationToken).ConfigureAwait(false);
        }

        var result = await _lanTransport.ConnectAsync(
            localIdentity,
            localDisplayName,
            hostIp,
            port,
            SessionPermissions.AllControl,
            cancellationToken,
            expectedDeviceId).ConfigureAwait(false);

        if (result.Approved)
        {
            var remoteId = _sessionManager.CurrentSession?.RemoteDeviceId ?? hostIp;
            _lanTarget = (remoteId, hostIp, port);
            _activeHistoryRowId = await _historyRepository.RecordStartAsync(new SessionHistoryEntry(
                0, remoteId, remoteLabel, false, TransportMode.LanDirect, DateTimeOffset.UtcNow, null, "Active")).ConfigureAwait(false);

            await OpenViewerOrDisconnectAsync(_lanTransport, remoteLabel, $"Local network · {hostIp}").ConfigureAwait(false);
        }

        return result;
    }

    public async Task<SessionApprovalResult> ConnectInternetByDeviceIdAsync(
        DeviceIdentity localIdentity,
        string localDisplayName,
        string targetDeviceId,
        CancellationToken cancellationToken = default)
    {
        if (_outgoing is { } outgoing)
        {
            if (IsConnectedTo(targetDeviceId)) return new SessionApprovalResult(false, SessionPermissions.None, null, AlreadyConnectedHere);
            return await outgoing.ConnectInternetByDeviceIdAsync(localIdentity, localDisplayName, targetDeviceId, cancellationToken).ConfigureAwait(false);
        }

        var result = await _webRtcTransport.ConnectAsync(
            localIdentity,
            localDisplayName,
            targetDeviceId,
            SessionPermissions.AllControl,
            cancellationToken).ConfigureAwait(false);

        if (result.Approved)
        {
            _activeHistoryRowId = await _historyRepository.RecordStartAsync(new SessionHistoryEntry(
                0, targetDeviceId, targetDeviceId, false, _sessionManager.CurrentSession?.Transport ?? TransportMode.InternetDirect, DateTimeOffset.UtcNow, null, "Active")).ConfigureAwait(false);

            await OpenViewerOrDisconnectAsync(_webRtcTransport, targetDeviceId, _webRtcTransport.ActivePath ?? "Internet").ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Technician's side, after a lost connection: tries for two minutes to reach the same PC again, on the local
    /// network or over the internet, whichever works now. The other PC lets only this device back in, and only while
    /// its user has not ended the session.
    /// </summary>
    internal async Task<ReconnectResult> ReconnectAsync(string deviceId, CancellationToken ct)
    {
        if (_identity is not { } identity) return new ReconnectResult(null, "", "The connection was lost.");
        var giveUp = DateTime.UtcNow + SessionResume.Window;
        int refused = 0;
        string error = "The connection was lost and the other PC could not be reached again.";
        _logger.LogInformation("Connection to {DeviceId} lost; trying to reconnect", deviceId);
        try
        {
            for (int attempt = 1; DateTime.UtcNow < giveUp; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt * 2 - 1, 8)), ct).ConfigureAwait(false);
                if (_sessionManager.CurrentSession is not null) return new ReconnectResult(null, "", "Another session was started.");
                if (_sessionManager.State != ConnectionState.Idle) continue;

                var (result, transport, path) = await TryOnceAsync().ConfigureAwait(false);
                if (result.Approved)
                {
                    if (ct.IsCancellationRequested)
                    {
                        await transport.DisconnectAsync("Disconnected by controller").ConfigureAwait(false);
                        break;
                    }
                    _logger.LogInformation("Reconnected to {DeviceId} in attempt {Attempt}", deviceId, attempt);
                    _activeHistoryRowId = await _historyRepository.RecordStartAsync(new SessionHistoryEntry(
                        0, deviceId, deviceId, false, _sessionManager.CurrentSession?.Transport ?? TransportMode.InternetDirect, DateTimeOffset.UtcNow, null, "Active"), CancellationToken.None).ConfigureAwait(false);
                    return new ReconnectResult(transport, path, null);
                }
                _logger.LogInformation("Reconnect attempt {Attempt} failed: {Reason}", attempt, result.Reason);
                // Once may be too early (the other PC is just noticing the loss); twice is an answer.
                if (result.Reason == ResumeRefused && ++refused == 2) return new ReconnectResult(null, "", "The session was ended on the remote PC.");

                async Task<(SessionApprovalResult, IPeerTransport, string)> TryOnceAsync()
                {
                    var found = _discovery.CurrentPeers.FirstOrDefault(p => p.DeviceId == deviceId);
                    (string Ip, int Port)? lan = found is not null ? (found.IpAddress, found.Port)
                        : _lanTarget is { } last && last.DeviceId == deviceId ? (last.Ip, last.Port) : null;
                    if (lan is { } address)
                    {
                        var direct = await _lanTransport.ConnectAsync(identity, _settings.DisplayName, address.Ip, address.Port,
                            SessionPermissions.AllControl, ct, deviceId, resume: true).ConfigureAwait(false);
                        if (direct.Approved || ct.IsCancellationRequested || !_lanTransport.LastFailureUnreachable || !_webRtcTransport.IsSignalingConnected)
                            return (direct, _lanTransport, $"Local network · {address.Ip}");
                    }

                    // Short at first: the other PC ignores new connections until it has noticed the loss itself.
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(TimeSpan.FromSeconds(attempt == 1 ? 12 : 35));
                    var internet = await _webRtcTransport.ConnectAsync(identity, _settings.DisplayName, deviceId,
                        SessionPermissions.AllControl, limit.Token, resume: true).ConfigureAwait(false);
                    return (internet, _webRtcTransport, _webRtcTransport.ActivePath ?? "Internet");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { error = "You stopped reconnecting."; }
        catch (OperationCanceledException) { /* the last attempt ran out of time */ }
        return new ReconnectResult(null, "", ct.IsCancellationRequested ? "You stopped reconnecting." : error);
    }

    private async Task OpenViewerOrDisconnectAsync(IPeerTransport transport, string title, string pathLabel)
    {
        try
        {
            Application.Current.Dispatcher.Invoke(() => new SessionViewerWindow(transport, _sessionManager, _fileTransfer, title, pathLabel, _settings, _filePaste, this).Show());
            _logger.LogInformation("Viewer opened: {Title}", title);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not open the session viewer; ending the session");
            await transport.DisconnectAsync("Viewer failed to open on the technician's PC").ConfigureAwait(false);
            throw;
        }
    }

    // ───────────────────────────── Host controls ─────────────────────────────

    /// <summary>
    /// Ends the session of whoever is connected to this PC, or the waiting for a lost one. If there is neither, ends the
    /// session this PC started.
    /// </summary>
    public Task DisconnectAsync(string reason = "Disconnected by host")
    {
        bool waiting = _resume.Close();
        if (!waiting && _sessionManager.CurrentSession is null && _outgoing is { } outgoing) return outgoing.DisconnectAsync(reason);
        if (waiting && _sessionManager.CurrentSession is null && _hostPanel is { } panel)
        {
            Application.Current?.Dispatcher.BeginInvoke(() => panel.SetEnded("You ended the session."));
        }
        return CurrentTransport?.DisconnectAsync(reason) ?? Task.CompletedTask;
    }

    public Task RevokeInputAsync() =>
        _sessionManager.CurrentSession is { IsHost: true } s
            ? SetHostPermissionsAsync(s.GrantedPermissions & ~(SessionPermissions.MouseInput | SessionPermissions.KeyboardInput))
            : Task.CompletedTask;

    public Task RestoreInputAsync() =>
        _sessionManager.CurrentSession is { IsHost: true } s
            ? SetHostPermissionsAsync(s.GrantedPermissions | SessionPermissions.MouseInput | SessionPermissions.KeyboardInput)
            : Task.CompletedTask;

    /// <summary>
    /// The person being connected to changes what the technician may do (panel tiles, banner buttons, answered
    /// requests). Viewing the screen is always included; the technician is told immediately.
    /// </summary>
    public async Task SetHostPermissionsAsync(SessionPermissions permissions)
    {
        var session = _sessionManager.CurrentSession;
        if (session is not { IsHost: true }) return;
        var updated = (permissions | SessionPermissions.ViewScreen) & SessionPermissions.AllControl;
        if (updated.HasFlag(SessionPermissions.MouseInput)) updated |= SessionPermissions.KeyboardInput;
        else updated &= ~SessionPermissions.KeyboardInput;

        _sessionManager.UpdatePermissions(updated);
        if (!updated.HasFlag(SessionPermissions.MouseInput)) _inputInjector.ReleaseAll(); // no button or key may stay pressed
        await TransportFor(session).SendTokenJsonAsync(WireMessageType.PermissionUpdate, updated).ConfigureAwait(false);
        _logger.LogInformation("Permissions for {DeviceId} set to {Permissions}", session.RemoteDeviceId, updated);
        InputControlChanged?.Invoke(this, updated.HasFlag(SessionPermissions.MouseInput));
        if (_hostPanel is { } panel) Application.Current?.Dispatcher.BeginInvoke(() => panel.ApplyPermissions(updated));
    }

    /// <summary>Raised when the host revokes (false) or restores (true) the technician's input.</summary>
    public event EventHandler<bool>? InputControlChanged;

    public bool CanRestoreInput =>
        _sessionManager.CurrentSession is { IsHost: true } s && (s.GrantedPermissions & SessionPermissions.MouseInput) == 0;

    /// <summary>Technician asks for more permissions. Per-permission 10 s cooldown, never leaves viewer stuck waiting.</summary>
    private void OnPermissionsRequested(IPeerTransport transport, SessionPermissions wanted)
    {
        var session = _sessionManager.CurrentSession;
        if (session is not { IsHost: true }) return;
        wanted &= ~session.GrantedPermissions;
        if (wanted == SessionPermissions.None)
        {
            _ = TransportFor(session).SendTokenJsonAsync(WireMessageType.PermissionUpdate, session.GrantedPermissions);
            return;
        }

        var now = DateTime.UtcNow;
        var allowedNow = SessionPermissions.None;
        lock (_lastRequestByPerm)
        {
            foreach (var flag in new[]
            {
                SessionPermissions.MouseInput,
                SessionPermissions.KeyboardInput,
                SessionPermissions.ClipboardShare,
                SessionPermissions.FileTransfer,
                SessionPermissions.VoiceChat,
                SessionPermissions.SessionChat
            })
            {
                if (!wanted.HasFlag(flag)) continue;
                if (!_lastRequestByPerm.TryGetValue(flag, out var prev) || now - prev >= TimeSpan.FromSeconds(10))
                {
                    allowedNow |= flag;
                    _lastRequestByPerm[flag] = now;
                }
            }
        }

        if (allowedNow == SessionPermissions.None)
        {
            _ = TransportFor(session).SendTokenJsonAsync(WireMessageType.PermissionUpdate, session.GrantedPermissions);
            return;
        }

        _logger.LogInformation("{DeviceId} asks for {Permissions}", session.RemoteDeviceId, allowedNow);

        if (_hostPanel is { } panel)
        {
            Interlocked.Exchange(ref _controlPromptOpen, 1);
            Application.Current?.Dispatcher.BeginInvoke(() => panel.ShowPermissionRequest(allowedNow)); // answered via panel.RequestAnswered
            return;
        }

        if (Interlocked.Exchange(ref _controlPromptOpen, 1) == 1)
        {
            _ = TransportFor(session).SendTokenJsonAsync(WireMessageType.PermissionUpdate, session.GrantedPermissions);
            return;
        }

        Application.Current?.Dispatcher.BeginInvoke(async () =>
        {
            bool allow = Dialogs.MrDialog.Confirm("Allow more access?",
                $"{session.RemoteDisplayName} ({session.RemoteDeviceId}) asks for: {HostSessionWindow.Describe(allowedNow)}.",
                yes: "Allow", no: "Deny", topmost: true);
            await AnswerPermissionRequestAsync(allowedNow, allow);
        });
    }

    private async Task AnswerPermissionRequestAsync(SessionPermissions wanted, bool allow)
    {
        try
        {
            var current = _sessionManager.CurrentSession;
            if (current is not { IsHost: true }) return;
            if (allow)
            {
                lock (_lastRequestByPerm)
                {
                    foreach (var flag in Enum.GetValues<SessionPermissions>())
                    {
                        if (flag != SessionPermissions.None && wanted.HasFlag(flag)) _lastRequestByPerm.Remove(flag);
                    }
                }
                await SetHostPermissionsAsync(current.GrantedPermissions | wanted).ConfigureAwait(false);
            }
            else
            {
                // Answer anyway so the technician's "waiting…" ends.
                await TransportFor(current).SendTokenJsonAsync(WireMessageType.PermissionUpdate, current.GrantedPermissions).ConfigureAwait(false);
                _logger.LogInformation("Permission request declined");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _controlPromptOpen, 0);
        }
    }

    /// <summary>Technician side: ask for additional permissions.</summary>
    public Task RequestPermissionsAsync(SessionPermissions wanted) =>
        CurrentTransport is { } t && _sessionManager.CurrentSession is { IsHost: false }
            ? t.SendTokenJsonAsync(WireMessageType.PermissionRequest, wanted)
            : Task.CompletedTask;

    // ── Host microphone (two-way voice) ──

    public bool IsHostMicOn => _hostVoiceAudio.IsCapturing && !_hostVoiceAudio.IsMuted;

    /// <summary>Turns this PC's microphone on/off during an incoming session. Returns an error message or null.</summary>
    public string? ToggleHostMicrophone()
    {
        var session = _sessionManager.CurrentSession;
        if (session is not { IsHost: true }) return "No active session.";
        if (!_sessionManager.HasPermission(SessionPermissions.VoiceChat)) return "Voice was not allowed for this session.";

        if (IsHostMicOn)
        {
            _hostVoiceAudio.IsMuted = true;
            return null;
        }

        if (!_hostVoiceAudio.IsCapturing)
        {
            var error = _hostVoiceAudio.StartCapture();
            if (error is not null) return error;
        }
        _hostVoiceAudio.IsMuted = false;
        return null;
    }

    // ── Keep-alive ──

    private void StartHeartbeat(RemoteSession session)
    {
        _sessionStartedUtc = DateTime.UtcNow;
        _heartbeatTimer?.Dispose();
        var transport = TransportFor(session);
        _heartbeatTimer = new System.Threading.Timer(async _ =>
        {
            if (_sessionManager.CurrentSession?.SessionId != session.SessionId)
            {
                return;
            }

            var lastSeen = transport.LastReceivedUtc > _sessionStartedUtc ? transport.LastReceivedUtc : _sessionStartedUtc;
            if (DateTime.UtcNow - lastSeen > PeerSilenceLimit)
            {
                _logger.LogWarning("No data from {DeviceId} for {Seconds:0} s; ending the session", session.RemoteDeviceId, (DateTime.UtcNow - lastSeen).TotalSeconds);
                transport.Drop("Connection lost (the other PC stopped responding)");
                return;
            }

            try { await transport.SendRawAsync(WireMessageType.Heartbeat, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false); }
            catch { /* the watchdog handles a dead link */ }
        }, null, HeartbeatInterval, HeartbeatInterval);
    }

    /// <summary>Host → controller chat message.</summary>
    public Task SendHostChatAsync(string text)
    {
        var transport = CurrentTransport;
        if (transport is null || !_sessionManager.HasPermission(SessionPermissions.SessionChat)) return Task.CompletedTask;
        return transport.SendTokenJsonAsync(WireMessageType.ChatText, new ChatPayload(_settings.DisplayName, text, DateTimeOffset.UtcNow));
    }

    private void OnLocalClipboardText(string text)
    {
        var transport = CurrentTransport;
        if (transport is null || !transport.IsSessionActive) return;
        if (!_sessionManager.HasPermission(SessionPermissions.ClipboardShare)) return;
        if (text.Length > MaxClipboardChars) return;
        _ = transport.SendTokenJsonAsync(WireMessageType.ClipboardText, text);
    }

    /// <summary>Helped PC: files were copied here (or something else was, then the list is empty).</summary>
    private void OnLocalFilesCopied(IReadOnlyList<string> paths)
    {
        if (_sessionManager.CurrentSession is not { IsHost: true } || CurrentTransport is not { IsSessionActive: true } t) return;
        if (_sessionManager.HasPermission(SessionPermissions.FileTransfer) && PeerSupports(PeerFeature.FilePaste)) _filePaste.OnCopiedHere(t, paths);
    }

    // ───────────────────────────── Inbound handlers ─────────────────────────────

    private void OnInputPayloadReceived(object? sender, byte[] payload)
    {
        try
        {
            var env = JsonSerializer.Deserialize<TokenEnvelope<RemoteInputEvent>>(payload);
            if (env is null) return;
            _inputInjector.TryInject(env.Data, env.SessionToken);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Malformed input payload ignored");
        }
    }

    private void OnFileOfferReceived(IPeerTransport transport, byte[] payload)
    {
        if (_sessionManager.CurrentSession is { IsHost: false })
        {
            _filePaste.OnOfferFromHost(payload);
            return;
        }

        TokenEnvelope<FileOfferMetadata>? env;
        try { env = JsonSerializer.Deserialize<TokenEnvelope<FileOfferMetadata>>(payload); }
        catch (JsonException) { return; }

        var session = _sessionManager.CurrentSession;
        if (env is null || session is null || !_securityService.ValidateSessionToken(session.SessionToken, env.SessionToken)) return;
        var offer = env.Data;

        if (!_sessionManager.HasPermission(SessionPermissions.FileTransfer) ||
            offer.TotalBytes < 0 || offer.TotalBytes > FileTransferService.MaxFileSizeBytes)
        {
            _ = transport.SendTokenJsonAsync(WireMessageType.FileAccept, new FileDecisionPayload(offer.TransferId, false, "File transfer not allowed."));
            return;
        }

        _ = offer.IsBundle ? _filePaste.ReceivePasteAsync(transport, offer) : ReceiveFileAsync(transport, offer);
    }

    /// <summary>A single file for Downloads\MyRemote. Asks without blocking the transport's receive thread.</summary>
    private async Task ReceiveFileAsync(IPeerTransport transport, FileOfferMetadata offer)
    {
        bool accepted = false;
        try
        {
            var name = FileBundle.SafePart(FileTransferService.SanitizeFileName(offer.FileName));
            if (await _filePaste.AskAsync(leavingThisPc: false, $"{name}  ({FilePasteService.FormatSize(offer.TotalBytes)})\n\nIt is saved in Downloads\\MyRemote.").ConfigureAwait(false))
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "MyRemote");
                accepted = _fileTransfer.BeginReceive(offer, folder);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not prepare incoming file");
        }
        await transport.SendTokenJsonAsync(WireMessageType.FileAccept,
            new FileDecisionPayload(offer.TransferId, accepted, accepted ? null : "The remote user did not accept the file.")).ConfigureAwait(false);
    }

    private void OnFileChunkReceived(object? sender, FileChunkPayload chunk)
    {
        try
        {
            var progress = _fileTransfer.AppendChunk(chunk.TransferId, chunk.Data);
            if (progress is not null) _filePaste.OnProgress(progress);
            if (progress is { IsCancelled: true })
            {
                _logger.LogWarning("Incoming file {File} cancelled: {Error}", progress.FileName, progress.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to append incoming file chunk");
            _fileTransfer.CancelReceive(chunk.TransferId);
        }
    }

    private async void OnFileCompleteReceived(IPeerTransport transport, string transferId)
    {
        try
        {
            if (_filePaste.IsBundle(transferId))
            {
                await _filePaste.CompleteAsync(transport, transferId).ConfigureAwait(false);
                return;
            }
            if (_sessionManager.CurrentSession is not { IsHost: true }) return;

            var result = await _fileTransfer.CompleteReceiveAsync(transferId).ConfigureAwait(false);
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (result.IsCompleted && _filePaste.AllowedIncomingForSession)
                {
                    return; // allowed for the whole session: no window for every file
                }
                if (result.IsCompleted)
                {
                    Dialogs.MrDialog.Show("File received", $"'{result.FileName}' is in Downloads\\MyRemote (integrity verified).", Dialogs.DialogKind.Success);
                }
                else if (result.ErrorMessage != "Unknown transfer ID.")
                {
                    Dialogs.MrDialog.Show("File not received", $"'{result.FileName}': {result.ErrorMessage}", Dialogs.DialogKind.Warning);
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to finalize incoming file");
        }
    }

    private async void OnSessionDisconnected(object? sender, string reason)
    {
        var ended = _lastSession;
        _lastSession = null;
        RemoteMonitorList = null;
        bool wait = sender is IPeerTransport { ConnectionLost: true } && ended is { IsHost: true } && (_hostPanel is not null || TestWithoutPanel) &&
                    _peerFeatures is { } f && f.Item1 == ended.SessionId && f.Item2.HasFlag(PeerFeature.Resume);
        if (wait)
        {
            _resume.Open(ended!, DateTime.UtcNow);
            _logger.LogInformation("Connection to {DeviceId} lost; it may continue this session for {Minutes} minutes", ended!.RemoteDeviceId, SessionResume.Window.TotalMinutes);
            _ = EndWaitingLaterAsync(_hostPanel);
        }
        // A refused or failed attempt while waiting (no session of its own) leaves the waiting as it is.
        if (_hostPanel is { } endedPanel && (wait || !_resume.IsOpen))
        {
            var until = DateTime.UtcNow + SessionResume.Window;
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (wait) endedPanel.SetWaiting(until);
                else endedPanel.SetEnded(reason);
            });
        }
        Interlocked.Exchange(ref _controlPromptOpen, 0); // an unanswered request must not block the next session
        _streamCts?.Cancel();
        _inputInjector.ReleaseAll(); // a connection lost in the middle of a drag or shortcut must not leave it pressed
        _filePaste.OnSessionEnded();
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
        _currentSessionId = null;
        _hostVoiceAudio.Stop();
        _hostVoiceAudio.IsMuted = true;
        if (ended is { IsHost: true }) SessionViewerWindow.HideFromCapture(false);
        _logger.LogInformation("Session ended: {Reason}", reason);
        if (_activeHistoryRowId is long rowId)
        {
            _activeHistoryRowId = null;
            try { await _historyRepository.RecordEndAsync(rowId, DateTimeOffset.UtcNow, reason).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to record session end"); }
        }
    }

    private async Task EndWaitingLaterAsync(HostSessionWindow? panel)
    {
        await Task.Delay(SessionResume.Window).ConfigureAwait(false);
        while (!_resume.CloseIfOver(DateTime.UtcNow)) await Task.Delay(500).ConfigureAwait(false);
        if (panel is null || _sessionManager.CurrentSession is { IsHost: true }) return;
        _ = Application.Current?.Dispatcher.BeginInvoke(() => panel.EndWaiting("The other PC did not come back."));
    }

    public void Dispose()
    {
        _streamCts?.Cancel();
        _sessionManager.SessionChanged -= OnSessionChanged;
        _outgoing?.Dispose();
        _hostVoiceAudio.Dispose();
        if (_incoming is null) // otherwise they belong to the other coordinator
        {
            _clipboardMonitor?.Dispose();
            _discovery.Dispose();
        }
        _lanTransport.Dispose();
        _webRtcTransport.Dispose();
    }
}
