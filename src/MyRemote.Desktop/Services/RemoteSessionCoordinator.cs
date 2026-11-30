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

/// <summary>
/// Coordinates LAN discovery, LAN TLS & Internet WebRTC sessions, screen streaming, input injection, clipboard,
/// chat and file transfer. Host-side streaming is driven by <see cref="ISessionManager.SessionChanged"/>, so it
/// only ever starts after a session really exists.
/// </summary>
public sealed class RemoteSessionCoordinator : IDisposable
{
    private const int MaxClipboardChars = 256 * 1024;
    private static readonly TimeSpan MaxCongestionStall = TimeSpan.FromSeconds(2);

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
    private static readonly TimeSpan PeerSilenceLimit = TimeSpan.FromSeconds(30);
    private System.Threading.Timer? _heartbeatTimer;
    private DateTime _sessionStartedUtc;
    private SessionPermissions _hostOriginalGrant;
    private int _controlPromptOpen;
    private int _networkChangeStamp;
    private DateTime _lastBlockNoticeUtc = DateTime.MinValue;
    private DateTime _lastControlRequestUtc = DateTime.MinValue;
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
    private int _fileOfferPending; // only one file prompt at a time (a controller cannot spam dialogs)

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

    /// <summary>Raised (background thread) when a connection was blocked for a security reason.</summary>
    public event EventHandler<string>? SecurityAlert;

    public bool IsInternetSignalingReady => _webRtcTransport.IsSignalingConnected;
    public bool LastLanAttemptUnreachable => _lanTransport.LastFailureUnreachable;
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
        t.InputCommandPayloadReceived += OnInputPayloadReceived;
        t.SelectMonitorRequested += (_, idx) => _activeMonitorIndex = idx;
        t.QualitySettingsReceived += (_, q) =>
        {
            _targetFps = Math.Clamp(q.TargetFps, 5, 60);
            _jpegQuality = Math.Clamp(q.JpegQuality, 20, 95);
            _scale = Math.Clamp(q.Scale, 0.25, 1.0);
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
        t.FileCompleteReceived += OnFileCompleteReceived;
        t.VoiceAudioReceived += (_, pcm) =>
        {
            if (_sessionManager.CurrentSession is { IsHost: true } && _sessionManager.HasPermission(SessionPermissions.VoiceChat))
            {
                _hostVoiceAudio.StartPlayback();
                _hostVoiceAudio.PlayAudio(pcm);
            }
        };
        t.SessionDisconnected += OnSessionDisconnected;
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
        _targetFps = settings.TargetFps;
        _jpegQuality = settings.JpegQuality;

        _clipboardMonitor ??= new ClipboardMonitor();
        _clipboardMonitor.TextCopied += OnLocalClipboardText;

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

    public void UpdateLiveSettings(DeviceIdentity identity, AppSettings settings)
    {
        _settings = settings;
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
                dispatcher.BeginInvoke(() => acceptedPanel.SetEnded("The other PC left before the session started."));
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
        panel.Closed += (_, _) =>
        {
            Interlocked.Exchange(ref _controlPromptOpen, 0);
            if (ReferenceEquals(_hostPanel, panel)) _hostPanel = null;
        };
    }

    /// <summary>Brings the session panel back (e.g. from the main window banner).</summary>
    public void ShowHostPanel()
    {
        if (_hostPanel is not { } panel) return;
        panel.Show();
        if (panel.WindowState == WindowState.Minimized) panel.WindowState = WindowState.Normal;
        panel.Activate();
    }

    private async void OnSessionChanged(object? sender, RemoteSession? session)
    {
        if (session is null || session.SessionId == _currentSessionId) return; // end, or permission update
        _currentSessionId = session.SessionId;
        StartHeartbeat(session);

        if (!session.IsHost) return;
        _hostOriginalGrant = session.GrantedPermissions;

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

        _ = Task.Run(async () =>
        {
            var congestedSince = (DateTime?)null;
            long skipped = 0;

            // Adaptive quality: when the link keeps backing up, send smaller frames; recover when it is clear again.
            (int Quality, double Scale)[] steps = [(0, 1.0), (-15, 0.85), (-25, 0.7), (-35, 0.55)];
            int level = 0;
            var windowStart = DateTime.UtcNow;
            int windowSkips = 0, calmWindows = 0;
            try
            {
                while (!ct.IsCancellationRequested && transport.IsSessionActive && _sessionManager.CurrentSession?.SessionId == sessionId)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();

                    // "Latest frame wins": while the link is backed up, don't queue more frames; send a fresh one later.
                    if (transport.IsCongested)
                    {
                        congestedSince ??= DateTime.UtcNow;
                        if (DateTime.UtcNow - congestedSince < MaxCongestionStall)
                        {
                            skipped++;
                            windowSkips++;
                            await Task.Delay(10, ct).ConfigureAwait(false);
                            continue;
                        }
                    }
                    congestedSince = null;

                    if (DateTime.UtcNow - windowStart >= TimeSpan.FromSeconds(2))
                    {
                        // ≥ 60 waits of 10 ms in 2 s = congested ≥ 30% of the time.
                        if (windowSkips >= 60 && level < steps.Length - 1)
                        {
                            level++;
                            calmWindows = 0;
                            _logger.LogInformation("Slow connection: lowering stream quality to level {Level}", level);
                        }
                        else if (windowSkips <= 10 && level > 0 && ++calmWindows >= 3)
                        {
                            level--;
                            calmWindows = 0;
                            _logger.LogInformation("Connection recovered: raising stream quality to level {Level}", level);
                        }
                        windowStart = DateTime.UtcNow;
                        windowSkips = 0;
                    }

                    if (_sessionManager.HasPermission(SessionPermissions.ViewScreen))
                    {
                        int quality = Math.Clamp(_jpegQuality + steps[level].Quality, 30, 95);
                        double scale = Math.Clamp(_scale * steps[level].Scale, 0.3, 1.0);
                        var frame = _captureService.CaptureMonitor(_activeMonitorIndex, quality, scale, _inputInjector.LastInjectedPosition);
                        if (frame is not null)
                        {
                            await transport.SendRawAsync(WireMessageType.ScreenFrame, frame.JpegBytes, ct).ConfigureAwait(false);
                        }
                    }

                    int delayMs = Math.Max(5, (1000 / Math.Clamp(_targetFps, 5, 60)) - (int)sw.ElapsedMilliseconds);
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
                _logger.LogInformation("Host streaming stopped (frames skipped for congestion: {Skipped})", skipped);
            }
        }, ct);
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

    private async Task OpenViewerOrDisconnectAsync(IPeerTransport transport, string title, string pathLabel)
    {
        try
        {
            Application.Current.Dispatcher.Invoke(() => new SessionViewerWindow(transport, _sessionManager, _fileTransfer, title, pathLabel, _settings).Show());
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

    public Task DisconnectAsync(string reason = "Disconnected by host") =>
        CurrentTransport?.DisconnectAsync(reason) ?? Task.CompletedTask;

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
        await TransportFor(session).SendTokenJsonAsync(WireMessageType.PermissionUpdate, updated).ConfigureAwait(false);
        _logger.LogInformation("Permissions for {DeviceId} set to {Permissions}", session.RemoteDeviceId, updated);
        InputControlChanged?.Invoke(this, updated.HasFlag(SessionPermissions.MouseInput));
        if (_hostPanel is { } panel) Application.Current?.Dispatcher.BeginInvoke(() => panel.ApplyPermissions(updated));
    }

    /// <summary>Raised when the host revokes (false) or restores (true) the technician's input.</summary>
    public event EventHandler<bool>? InputControlChanged;

    public bool CanRestoreInput =>
        _sessionManager.CurrentSession is { IsHost: true } s && (s.GrantedPermissions & SessionPermissions.MouseInput) == 0;

    /// <summary>Technician asks for more permissions. One prompt at a time, at most every 10 s (no spam).</summary>
    private void OnPermissionsRequested(IPeerTransport transport, SessionPermissions wanted)
    {
        var session = _sessionManager.CurrentSession;
        if (session is not { IsHost: true }) return;
        wanted &= ~session.GrantedPermissions;
        if (wanted == SessionPermissions.None) return;
        if (DateTime.UtcNow - _lastControlRequestUtc < TimeSpan.FromSeconds(10)) return;
        if (Interlocked.Exchange(ref _controlPromptOpen, 1) == 1) return;
        _lastControlRequestUtc = DateTime.UtcNow;
        _logger.LogInformation("{DeviceId} asks for {Permissions}", session.RemoteDeviceId, wanted);

        Application.Current?.Dispatcher.BeginInvoke(async () =>
        {
            if (_hostPanel is { } panel)
            {
                panel.ShowPermissionRequest(wanted); // answered via panel.RequestAnswered
                return;
            }

            bool allow = Dialogs.MrDialog.Confirm("Allow more access?",
                $"{session.RemoteDisplayName} ({session.RemoteDeviceId}) asks for: {HostSessionWindow.Describe(wanted)}.",
                yes: "Allow", no: "Deny", topmost: true);
            await AnswerPermissionRequestAsync(wanted, allow);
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
                await transport.DisconnectAsync("Connection lost (the other PC stopped responding)").ConfigureAwait(false);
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

        if (Interlocked.Exchange(ref _fileOfferPending, 1) == 1)
        {
            _ = transport.SendTokenJsonAsync(WireMessageType.FileAccept, new FileDecisionPayload(offer.TransferId, false, "Another file offer is still waiting for an answer."));
            return;
        }

        // Ask asynchronously: never block the transport's receive thread on a dialog.
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try
            {
            bool acceptFile = Dialogs.MrDialog.Confirm("Incoming file",
                $"{session.RemoteDisplayName} wants to send you a file:\n\n{FileTransferService.SanitizeFileName(offer.FileName)}  ({offer.TotalBytes:N0} bytes)\n\nAccept it into Downloads\\MyRemote?",
                yes: "Accept file", no: "Decline", topmost: true);

            bool accepted = false;
            if (acceptFile)
            {
                var recvDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Downloads",
                    "MyRemote");
                try { accepted = _fileTransfer.BeginReceive(offer, recvDir); }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not prepare incoming file"); }
            }

            _ = transport.SendTokenJsonAsync(WireMessageType.FileAccept,
                new FileDecisionPayload(offer.TransferId, accepted, accepted ? null : "Declined by the remote user."));
            }
            finally
            {
                Interlocked.Exchange(ref _fileOfferPending, 0);
            }
        });
    }

    private void OnFileChunkReceived(object? sender, FileChunkPayload chunk)
    {
        try
        {
            var progress = _fileTransfer.AppendChunk(chunk.TransferId, chunk.Data);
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

    private async void OnFileCompleteReceived(object? sender, string transferId)
    {
        try
        {
            var result = await _fileTransfer.CompleteReceiveAsync(transferId).ConfigureAwait(false);
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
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
        if (_hostPanel is { } endedPanel) Application.Current?.Dispatcher.BeginInvoke(() => endedPanel.SetEnded(reason));
        Interlocked.Exchange(ref _controlPromptOpen, 0); // an unanswered request must not block the next session
        _streamCts?.Cancel();
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
        _currentSessionId = null;
        _hostVoiceAudio.Stop();
        _hostVoiceAudio.IsMuted = true;
        _logger.LogInformation("Session ended: {Reason}", reason);
        if (_activeHistoryRowId is long rowId)
        {
            _activeHistoryRowId = null;
            try { await _historyRepository.RecordEndAsync(rowId, DateTimeOffset.UtcNow, reason).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to record session end"); }
        }
    }

    public void Dispose()
    {
        _streamCts?.Cancel();
        _sessionManager.SessionChanged -= OnSessionChanged;
        _clipboardMonitor?.Dispose();
        _hostVoiceAudio.Dispose();
        _discovery.Dispose();
        _lanTransport.Dispose();
        _webRtcTransport.Dispose();
    }
}
