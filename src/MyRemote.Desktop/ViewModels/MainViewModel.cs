using System.Collections.ObjectModel;
using System.Net;
using System.Windows;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.Desktop.Dialogs;
using MyRemote.Desktop.Services;
using MyRemote.Network;
using AppThemeMode = MyRemote.Core.Models.ThemeMode;

namespace MyRemote.Desktop.ViewModels;

public enum NavSection
{
    Workbench = 0,
    Sessions = 1,
    Logs = 2,
    Settings = 3,
    About = 4
}

public sealed class MainViewModel : ObservableObject
{
    private readonly IDeviceIdentityProvider _identityProvider;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ISessionHistoryRepository _historyRepository;
    private readonly IKnownPeersRepository _knownPeersRepository;
    private bool _enableReverseConnections = true;
    private readonly FirewallService _firewall;
    private bool _isFirewallBlocked;
    private readonly ISecurityService _securityService;
    private readonly ISessionManager _sessionManager;
    private readonly RemoteSessionCoordinator _coordinator;
    private readonly InternetDiagnosticsService _diagnosticsService;
    private readonly ThemeService _themeService;
    private readonly MyRemote.Core.Logging.RollingFileLoggerProvider _logProvider;
    private readonly ILogger<MainViewModel> _logger;

    private DeviceIdentity? _localIdentity;
    private NavSection _activeSection = NavSection.Workbench;
    private string _deviceId = "--- --- ---";
    private string _publicKeyFingerprint = string.Empty;
    private string _partnerIdInput = string.Empty;
    private string _statusMessage = "Ready for incoming or outgoing connections";
    private ConnectionState _connectionState = ConnectionState.Idle;
    private string _copyButtonLabel = "Copy ID";
    private bool _isSettingsSavedNoticeVisible;
    private bool _isHostSessionActive;
    private string _activeHostBannerText = string.Empty;
    private string _diagnosticsOutput = "Click 'Run Network Diagnostics' to check STUN reflexive address and IPv6 availability.";

    // Settings fields
    private string _displayName = Environment.MachineName;
    private AppThemeMode _selectedTheme = AppThemeMode.Dark;
    private int _listenPort = 48720;
    private int _discoveryPort = 48721;
    private bool _enableLanDiscovery = true;
    private int _targetFps = 30;
    private int _jpegQuality = 75;
    private bool _allowInputByDefault = true;
    private bool _allowClipboardByDefault;
    private bool _allowFileTransferByDefault;
    private string _stunServer = "stun.l.google.com:19302";
    private string _customSignalingUrl = string.Empty;
    private string _customTurnServer = string.Empty;
    private string _turnUsername = string.Empty;
    private string _turnPassword = string.Empty;
    private string _hostChatInput = string.Empty;
    private string _internetStatusText = "Internet: connecting…";
    private readonly System.Windows.Threading.DispatcherTimer _statusTimer;

    public MainViewModel(
        IDeviceIdentityProvider identityProvider,
        ISettingsRepository settingsRepository,
        ISessionHistoryRepository historyRepository,
        IKnownPeersRepository knownPeersRepository,
        ISecurityService securityService,
        ISessionManager sessionManager,
        RemoteSessionCoordinator coordinator,
        InternetDiagnosticsService diagnosticsService,
        ThemeService themeService,
        MyRemote.Core.Logging.RollingFileLoggerProvider logProvider,
        ILogger<MainViewModel> logger,
        FirewallService firewall,
        string logDirectory)
    {
        _identityProvider = identityProvider;
        _settingsRepository = settingsRepository;
        _historyRepository = historyRepository;
        _knownPeersRepository = knownPeersRepository;
        _firewall = firewall;
        _securityService = securityService;
        _sessionManager = sessionManager;
        _coordinator = coordinator;
        _diagnosticsService = diagnosticsService;
        _themeService = themeService;
        _logProvider = logProvider;
        _logger = logger;
        LogDirectory = logDirectory;

        foreach (var existing in _logProvider.GetRecentLines())
        {
            LogEntries.Add(existing);
        }
        _logProvider.LogWritten += line =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                LogEntries.Add(line);
                while (LogEntries.Count > 500) LogEntries.RemoveAt(0);
            });
        };

        _sessionManager.StateChanged += (_, state) => Application.Current?.Dispatcher.Invoke(() => OnSessionStateAsync(state));
        _coordinator.OutgoingSessions.StateChanged += (_, state) => Application.Current?.Dispatcher.Invoke(() => OnSessionStateAsync(state));

        _coordinator.HostSessionStarted += (_, session) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                HostChatMessages.Clear();
                IsInputRevoked = false;
                HostMicLabel = "Mic: off";
                ActiveSection = NavSection.Workbench;
                // The session panel is the control centre; the big main window would only cover what the helper needs to see.
                if (Application.Current?.MainWindow is { IsVisible: true } main) main.WindowState = WindowState.Minimized;
                _ = RefreshKnownDevicesAsync();
            });
        };

        SessionViewerWindow.ReconnectRequested += id =>
            Application.Current?.Dispatcher.BeginInvoke(async () => await ConnectByIdAsync(id));

        _coordinator.ThumbnailUpdated += (_, _) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(async () =>
            {
                await RefreshHistoryAsync();
                await RefreshKnownDevicesAsync();
                var peers = DiscoveredPeers.ToList();
                DiscoveredPeers.Clear();
                foreach (var p in peers) DiscoveredPeers.Add(p);
            });
        };

        _coordinator.InputControlChanged += (_, granted) =>
            Application.Current?.Dispatcher.BeginInvoke(() => IsInputRevoked = !granted);

        _coordinator.SecurityAlert += (_, message) =>
        {
            _logger.LogWarning("Security alert: {Message}", message);
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                StatusMessage = message;
                MrDialog.Show("Connection blocked", message, DialogKind.Security);
            });
        };

        _coordinator.HostChatReceived += (_, chat) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                HostChatMessages.Add($"[{chat.SentAtUtc.ToLocalTime():HH:mm}] {chat.SenderName}: {chat.Message}");
                while (HostChatMessages.Count > 200) HostChatMessages.RemoveAt(0);
                // Chat appears in the session panel; popping windows up would steal focus from the helper's work.
            });
        };

        _statusTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _statusTimer.Tick += (_, _) =>
        {
            RefreshInternetStatus();
            if (IsInternetOnline) _ = RefreshPresenceAsync();
        };
        _statusTimer.Start();

        _coordinator.PeersUpdated += (_, peers) =>
        {
            Application.Current?.Dispatcher.Invoke(() =>
            {
                DiscoveredPeers.Clear();
                foreach (var p in peers) DiscoveredPeers.Add(p);
                OnPropertyChanged(nameof(HasNoDiscoveredPeers));
                OnPropertyChanged(nameof(DiscoveredTabLabel));
                RefreshRecentOnline();
            });
        };

        CopyIdCommand = new AsyncRelayCommand(CopyIdAsync);
        ToggleThemeCommand = new AsyncRelayCommand(ToggleThemeAsync);
        SaveSettingsCommand = new AsyncRelayCommand(SaveSettingsAsync);
        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => !string.IsNullOrWhiteSpace(PartnerIdInput));
        DisconnectHostCommand = new AsyncRelayCommand(() => _coordinator.DisconnectAsync("Terminated by host"));
        RevokeInputCommand = new AsyncRelayCommand(() => _coordinator.RevokeInputAsync());
        RestoreInputCommand = new AsyncRelayCommand(() => _coordinator.RestoreInputAsync());
        ToggleHostMicCommand = new RelayCommand(() =>
        {
            var error = _coordinator.ToggleHostMicrophone();
            if (error is not null) MrDialog.Show("Microphone", error, DialogKind.Warning);
            HostMicLabel = _coordinator.IsHostMicOn ? "Mic: on" : "Mic: off";
        });
        RunDiagnosticsCommand = new AsyncRelayCommand(RunDiagnosticsAsync);
        CopyLogsCommand = new RelayCommand(CopyLogs);
        OpenLogFolderCommand = new RelayCommand(OpenLogFolder);
        ClearLogsCommand = new RelayCommand(() => LogEntries.Clear());
        SendHostChatCommand = new AsyncRelayCommand(SendHostChatAsync, () => !string.IsNullOrWhiteSpace(HostChatInput));
        AllowFirewallCommand = new AsyncRelayCommand(AllowFirewallAsync);
        DownloadUpdateCommand = new AsyncRelayCommand(ApplyUpdateAsync, () => !IsDownloadingUpdate);
        OpenUpdateReleaseCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrEmpty(_updateReleaseUrl)) UpdateCheckService.OpenTrustedUrl(_updateReleaseUrl);
        });
        DismissUpdateCommand = new RelayCommand(() => IsUpdateAvailable = false, () => !IsDownloadingUpdate);
        CheckUpdatesCommand = new AsyncRelayCommand(() => CheckForUpdatesAsync(userInitiated: true));
    }

    public string LogDirectory { get; }
    public string AppVersion { get; } =
        typeof(MainViewModel).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "dev";
    public string WindowTitle => $"MyRemote {AppVersion}";

    public ObservableCollection<DiscoveredPeer> DiscoveredPeers { get; } = [];
    public ObservableCollection<SessionHistoryEntry> RecentSessions { get; } = [];
    public ObservableCollection<string> LogEntries { get; } = [];
    public ObservableCollection<string> HostChatMessages { get; } = [];
    public ObservableCollection<KnownPeer> KnownDevices { get; } = [];
    public bool HasNoKnownDevices => KnownDevices.Count == 0;
    public bool EnableReverseConnections { get => _enableReverseConnections; set => SetProperty(ref _enableReverseConnections, value); }
    private bool _protectSystemToolsByDefault = true;
    private string _signalingToken = string.Empty;
    public bool ProtectSystemToolsByDefault { get => _protectSystemToolsByDefault; set => SetProperty(ref _protectSystemToolsByDefault, value); }
    private bool _onlyKnownDevicesMayRequest;
    private bool _shareWallpaper = true;
    private bool _startSessionsFullScreen;
    private int _defaultViewQuality = 1;
    public bool OnlyKnownDevicesMayRequest { get => _onlyKnownDevicesMayRequest; set => SetProperty(ref _onlyKnownDevicesMayRequest, value); }
    public bool ShareWallpaper { get => _shareWallpaper; set => SetProperty(ref _shareWallpaper, value); }
    public bool StartSessionsFullScreen { get => _startSessionsFullScreen; set => SetProperty(ref _startSessionsFullScreen, value); }
    public int DefaultViewQuality { get => _defaultViewQuality; set => SetProperty(ref _defaultViewQuality, Math.Clamp(value, 0, 2)); }
    public IReadOnlyList<string> ViewQualityOptions { get; } = ["Best picture", "Balanced", "Fastest (slow connections)"];
    public ICommand ShowHostPanelCommand => _showHostPanelCommand ??= new RelayCommand(() => _coordinator.ShowHostPanel());
    private ICommand? _showHostPanelCommand;
    public bool HasNoDiscoveredPeers => DiscoveredPeers.Count == 0;

    public NavSection ActiveSection
    {
        get => _activeSection;
        set
        {
            if (SetProperty(ref _activeSection, value))
            {
                OnPropertyChanged(nameof(IsWorkbenchVisible));
                OnPropertyChanged(nameof(IsSessionsVisible));
                OnPropertyChanged(nameof(IsLogsVisible));
                OnPropertyChanged(nameof(IsSettingsVisible));
                OnPropertyChanged(nameof(IsAboutVisible));
            }
        }
    }

    public bool IsWorkbenchVisible => ActiveSection == NavSection.Workbench;
    public bool IsSessionsVisible => ActiveSection == NavSection.Sessions;
    public bool IsLogsVisible => ActiveSection == NavSection.Logs;
    public bool IsSettingsVisible => ActiveSection == NavSection.Settings;
    public bool IsAboutVisible => ActiveSection == NavSection.About;

    public string DeviceId { get => _deviceId; private set => SetProperty(ref _deviceId, value); }
    public string PublicKeyFingerprint { get => _publicKeyFingerprint; private set => SetProperty(ref _publicKeyFingerprint, value); }
    public string PartnerIdInput { get => _partnerIdInput; set => SetProperty(ref _partnerIdInput, value); }
    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }
    public ConnectionState ConnectionState { get => _connectionState; private set => SetProperty(ref _connectionState, value); }
    public string ConnectionStateLabel => ConnectionState.ToString();
    public bool IsConnected => ConnectionState == ConnectionState.Connected;
    public string CopyButtonLabel { get => _copyButtonLabel; private set => SetProperty(ref _copyButtonLabel, value); }
    public bool IsSettingsSavedNoticeVisible { get => _isSettingsSavedNoticeVisible; private set => SetProperty(ref _isSettingsSavedNoticeVisible, value); }
    public bool IsHostSessionActive { get => _isHostSessionActive; private set => SetProperty(ref _isHostSessionActive, value); }
    public string ActiveHostBannerText { get => _activeHostBannerText; private set => SetProperty(ref _activeHostBannerText, value); }
    public string DiagnosticsOutput { get => _diagnosticsOutput; private set => SetProperty(ref _diagnosticsOutput, value); }

    public string DisplayName { get => _displayName; set => SetProperty(ref _displayName, value); }
    public AppThemeMode SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (SetProperty(ref _selectedTheme, value))
            {
                _themeService.ApplyTheme(value);
                OnPropertyChanged(nameof(ThemeToggleLabel));
            }
        }
    }
    public string ThemeToggleLabel => SelectedTheme == AppThemeMode.Dark ? "Switch to Light" : "Switch to Dark";
    public int ListenPort { get => _listenPort; set => SetProperty(ref _listenPort, value); }
    public int DiscoveryPort { get => _discoveryPort; set => SetProperty(ref _discoveryPort, value); }
    public bool EnableLanDiscovery { get => _enableLanDiscovery; set => SetProperty(ref _enableLanDiscovery, value); }
    public int TargetFps { get => _targetFps; set => SetProperty(ref _targetFps, value); }
    public int JpegQuality { get => _jpegQuality; set => SetProperty(ref _jpegQuality, value); }
    public bool AllowInputByDefault { get => _allowInputByDefault; set => SetProperty(ref _allowInputByDefault, value); }
    public bool AllowClipboardByDefault { get => _allowClipboardByDefault; set => SetProperty(ref _allowClipboardByDefault, value); }
    public bool AllowFileTransferByDefault { get => _allowFileTransferByDefault; set => SetProperty(ref _allowFileTransferByDefault, value); }
    public string StunServer { get => _stunServer; set => SetProperty(ref _stunServer, value); }
    public string CustomSignalingUrl { get => _customSignalingUrl; set => SetProperty(ref _customSignalingUrl, value); }
    public string CustomTurnServer { get => _customTurnServer; set => SetProperty(ref _customTurnServer, value); }
    public string TurnUsername { get => _turnUsername; set => SetProperty(ref _turnUsername, value); }
    public string TurnPassword { get => _turnPassword; set => SetProperty(ref _turnPassword, value); }
    public string HostChatInput { get => _hostChatInput; set => SetProperty(ref _hostChatInput, value); }
    public string InternetStatusText { get => _internetStatusText; private set => SetProperty(ref _internetStatusText, value); }

    public ICommand CopyIdCommand { get; }
    public ICommand ToggleThemeCommand { get; }
    public ICommand SaveSettingsCommand { get; }
    public ICommand ConnectCommand { get; }
    public ICommand DisconnectHostCommand { get; }
    public ICommand RevokeInputCommand { get; }
    public ICommand RestoreInputCommand { get; }
    public ICommand ToggleHostMicCommand { get; }

    private bool _isInputRevoked;
    private string _hostMicLabel = "Mic: off";

    /// <summary>Host side: the technician's mouse/keyboard is currently paused.</summary>
    public bool IsInputRevoked
    {
        get => _isInputRevoked;
        private set
        {
            if (SetProperty(ref _isInputRevoked, value)) OnPropertyChanged(nameof(IsInputActive));
        }
    }

    public bool IsInputActive => !IsInputRevoked;
    public string HostMicLabel { get => _hostMicLabel; private set => SetProperty(ref _hostMicLabel, value); }
    public ICommand RunDiagnosticsCommand { get; }
    public ICommand CopyLogsCommand { get; }
    public ICommand OpenLogFolderCommand { get; }
    public ICommand ClearLogsCommand { get; }
    public ICommand SendHostChatCommand { get; }
    public ICommand AllowFirewallCommand { get; }
    public ICommand DownloadUpdateCommand { get; }
    public ICommand OpenUpdateReleaseCommand { get; }
    public ICommand DismissUpdateCommand { get; }
    public ICommand CheckUpdatesCommand { get; }

    private bool _isUpdateAvailable;
    private bool _isDownloadingUpdate;
    private string _updateBannerTitle = string.Empty;
    private string _updateBannerSubtitle = string.Empty;
    private string _updateButtonLabel = "Update now";
    private string _updateCheckStatus = string.Empty;
    private ReleaseUpdateInfo? _pendingUpdate;
    private string _updateReleaseUrl = string.Empty;

    public bool IsUpdateAvailable { get => _isUpdateAvailable; private set => SetProperty(ref _isUpdateAvailable, value); }
    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set
        {
            if (SetProperty(ref _isDownloadingUpdate, value))
            {
                OnPropertyChanged(nameof(CanDismissUpdate));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
    public bool CanDismissUpdate => !IsDownloadingUpdate;
    public string UpdateBannerTitle { get => _updateBannerTitle; private set => SetProperty(ref _updateBannerTitle, value); }
    public string UpdateBannerSubtitle { get => _updateBannerSubtitle; private set => SetProperty(ref _updateBannerSubtitle, value); }
    public string UpdateButtonLabel { get => _updateButtonLabel; private set => SetProperty(ref _updateButtonLabel, value); }
    public string UpdateCheckStatus { get => _updateCheckStatus; private set => SetProperty(ref _updateCheckStatus, value); }

    /// <summary>True when Windows Firewall stops other PCs on the local network from connecting to this PC.</summary>
    public bool IsFirewallBlocked { get => _isFirewallBlocked; private set => SetProperty(ref _isFirewallBlocked, value); }

    /// <summary>One card per remote device (latest session), for the Workbench.</summary>
    public ObservableCollection<RecentDevice> RecentDevices { get; } = [];

    public async Task InitializeAsync()
    {
        _localIdentity = await _identityProvider.GetOrCreateIdentityAsync();
        DeviceId = _localIdentity.DeviceId;
        PublicKeyFingerprint = _localIdentity.PublicKeyFingerprint;

        var settings = await _settingsRepository.LoadAsync();
        if (string.IsNullOrEmpty(settings.SignalingToken))
        {
            settings.SignalingToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
            await _settingsRepository.SaveAsync(settings);
        }
        ApplyLoadedSettings(settings);
        await RefreshHistoryAsync();
        await RefreshKnownDevicesAsync();

        _coordinator.StartNode(_localIdentity, settings);
        IsFirewallBlocked = !await Task.Run(_firewall.IsInboundAllowed);
        if (IsFirewallBlocked) _logger.LogWarning("Windows Firewall blocks incoming connections to MyRemote on this PC");
        _logger.LogInformation("MainViewModel initialized for DeviceId {DeviceId}", DeviceId);
        _ = CheckForUpdatesAsync(userInitiated: false);
    }

    private async Task CheckForUpdatesAsync(bool userInitiated)
    {
        if (userInitiated) UpdateCheckStatus = "Checking for updates…";
        var info = await UpdateCheckService.CheckAsync(AppVersion, _logger);
        if (info is null)
        {
            if (userInitiated) UpdateCheckStatus = $"You are on the latest version ({AppVersion}), or GitHub could not be reached.";
            return;
        }
        _pendingUpdate = info;
        _updateReleaseUrl = info.ReleaseUrl;
        UpdateBannerTitle = $"MyRemote {info.Version} is available";
        UpdateBannerSubtitle = $"You are running {AppVersion}. Click Update now to download {info.AssetName}, verify SHA-256, and restart.";
        UpdateButtonLabel = "Update now";
        UpdateCheckStatus = $"Update available: {info.Version}";
        IsUpdateAvailable = true;
    }

    private async Task ApplyUpdateAsync()
    {
        if (_pendingUpdate is not { } info || IsDownloadingUpdate) return;
        if (IsHostSessionActive || _coordinator.OutgoingSessions.CurrentSession is not null)
        {
            MrDialog.Show("Session active", "Please end your active remote session before updating MyRemote.", DialogKind.Info);
            return;
        }

        IsDownloadingUpdate = true;
        UpdateButtonLabel = "Downloading…";
        var originalSubtitle = UpdateBannerSubtitle;
        try
        {
            var progress = new Progress<double>(pct =>
            {
                int p = (int)Math.Round(pct * 100);
                UpdateButtonLabel = p >= 100 ? "Verifying…" : $"Downloading {p}%";
                UpdateBannerSubtitle = $"Downloading {info.AssetName} ({p}%) and verifying SHA-256…";
            });

            var stagedPath = await UpdateCheckService.DownloadAndVerifyAsync(info, progress);
            var target = UpdateCheckService.ResolveTarget(Environment.ProcessPath, info.AssetName);
            if (!target.CanSwapInPlace)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{stagedPath}\"") { UseShellExecute = true });
                UpdateBannerSubtitle = $"Verified download saved to {stagedPath}.";
                UpdateButtonLabel = "Update now";
                IsDownloadingUpdate = false;
                return;
            }

            UpdateButtonLabel = "Restarting…";
            if (UpdateCheckService.LaunchSwapAndRestart(stagedPath, target, Environment.ProcessId))
            {
                (Application.Current as App)?.ExitApplication();
                return;
            }

            UpdateCheckService.OpenTrustedUrl(info.DownloadUrl);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "In-app update failed");
            UpdateBannerSubtitle = originalSubtitle;
            UpdateButtonLabel = "Update now";
            IsDownloadingUpdate = false;
            MrDialog.Error("Update failed", "Could not download or verify the update. You can open Release notes to download manually.", ex.Message);
        }
    }

    public Task ConnectToDiscoveredPeerAsync(DiscoveredPeer peer) => ConnectByIdAsync(peer.DeviceId);

    private async Task RefreshHistoryAsync()
    {
        var recent = await _historyRepository.GetRecentAsync(100);
        RecentSessions.Clear();
        foreach (var item in recent.Take(30)) RecentSessions.Add(item);

        RecentDevices.Clear();
        foreach (var group in recent
                     .Where(e => _securityService.IsValidDeviceId(e.RemoteDeviceId))
                     .GroupBy(e => e.RemoteDeviceId)
                     .Take(12))
        {
            var latest = group.First(); // history comes newest first
            var name = group.Select(e => e.RemoteDisplayName).FirstOrDefault(n => n != latest.RemoteDeviceId) ?? latest.RemoteDisplayName;
            _presence.TryGetValue(latest.RemoteDeviceId, out var online);
            RecentDevices.Add(new RecentDevice(latest.RemoteDeviceId, name, latest.WasHost, latest.StartedAtUtc, group.Count(),
                DiscoveredPeers.Any(p => p.DeviceId == latest.RemoteDeviceId), online));
        }
        OnPropertyChanged(nameof(HasNoRecentDevices));
        _coordinator.SetPresenceContacts(recent.Select(e => e.RemoteDeviceId).Concat(KnownDevices.Select(k => k.DeviceId)));
        _ = RefreshPresenceAsync();
    }

    private readonly Dictionary<string, bool?> _presence = [];
    private bool _presenceRunning;
    private DateTime _lastPresenceUtc;

    /// <summary>Asks each recent PC "are you online?" over the internet service (at most once a minute).</summary>
    private async Task RefreshPresenceAsync(bool force = false)
    {
        if (_presenceRunning || (!force && DateTime.UtcNow - _lastPresenceUtc < TimeSpan.FromSeconds(55))) return;
        _presenceRunning = true;
        _lastPresenceUtc = DateTime.UtcNow;
        try
        {
            var ids = RecentDevices.Select(r => r.DeviceId).ToList();
            var results = await Task.WhenAll(ids.Select(async id => (id, online: await _coordinator.ProbeOnlineAsync(id))));
            foreach (var (id, online) in results)
            {
                // Keep the last known state when the check itself could not run.
                if (online is not null || !_presence.ContainsKey(id)) _presence[id] = online;
            }
            for (int i = 0; i < RecentDevices.Count; i++)
            {
                var r = RecentDevices[i];
                if (_presence.TryGetValue(r.DeviceId, out var o) && o != r.IsOnline) RecentDevices[i] = r with { IsOnline = o };
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Presence check failed");
        }
        finally
        {
            _presenceRunning = false;
        }
    }

    /// <summary>Marks recent PCs that are visible on the local network right now (green dot).</summary>
    private void RefreshRecentOnline()
    {
        for (int i = 0; i < RecentDevices.Count; i++)
        {
            var r = RecentDevices[i];
            bool online = DiscoveredPeers.Any(p => p.DeviceId == r.DeviceId);
            if (online != r.IsOnLan) RecentDevices[i] = r with { IsOnLan = online };
        }
    }

    public bool HasNoRecentDevices => RecentDevices.Count == 0;

    private bool _isRecentTab = true;
    public bool IsRecentTab
    {
        get => _isRecentTab;
        set
        {
            if (SetProperty(ref _isRecentTab, value)) OnPropertyChanged(nameof(IsDiscoveredTab));
        }
    }
    public bool IsDiscoveredTab
    {
        get => !_isRecentTab;
        set => IsRecentTab = !value;
    }

    private bool _isInternetOnline;
    public bool IsInternetOnline { get => _isInternetOnline; private set => SetProperty(ref _isInternetOnline, value); }
    public string OnlineLabel => IsInternetOnline ? "Ready" : "Connecting…";

    public string DiscoveredTabLabel => DiscoveredPeers.Count == 0 ? "On this network" : $"On this network ({DiscoveredPeers.Count})";

    /// <summary>Text the user can paste into WhatsApp/e-mail so a client knows how to connect.</summary>
    public string InviteText =>
        $"Connect to my PC with MyRemote.\nDevice ID: {DeviceId}\nSecurity code: {PublicKeyFingerprint}\n(Compare the security code with the one shown in MyRemote before accepting.)";

    public void CopyInvite()
    {
        try
        {
            Clipboard.SetDataObject(InviteText, true);
            StatusMessage = "Invite copied: paste it into a message to the other person.";
        }
        catch
        {
            StatusMessage = "Clipboard is busy; try again.";
        }
    }

    public void CopyText(string text, string what)
    {
        try { Clipboard.SetDataObject(text, true); StatusMessage = $"{what} copied"; }
        catch { StatusMessage = "Clipboard is busy; try again."; }
    }

    public async Task RemoveRecentAsync(string deviceId)
    {
        if (!MrDialog.Confirm("Remove from recent?", $"{deviceId} will disappear from Recent connections. Its verified key stays in Known devices.",
                yes: "Remove", no: "Cancel", kind: DialogKind.Question)) return;
        await _historyRepository.DeleteDeviceAsync(deviceId);
        await RefreshHistoryAsync();
    }

    private void ApplyLoadedSettings(AppSettings s)
    {
        DisplayName = string.IsNullOrWhiteSpace(s.DisplayName) ? Environment.MachineName : s.DisplayName;
        SelectedTheme = s.Theme;
        ListenPort = s.ListenPort;
        DiscoveryPort = s.DiscoveryPort;
        EnableLanDiscovery = s.EnableLanDiscovery;
        TargetFps = s.TargetFps;
        JpegQuality = s.JpegQuality;
        AllowInputByDefault = s.AllowInputByDefaultInPrompt;
        AllowClipboardByDefault = s.AllowClipboardByDefaultInPrompt;
        AllowFileTransferByDefault = s.AllowFileTransferByDefaultInPrompt;
        StunServer = s.StunServer;
        CustomSignalingUrl = s.CustomSignalingUrl;
        CustomTurnServer = s.CustomTurnServer;
        TurnUsername = s.TurnUsername;
        TurnPassword = s.TurnPassword;
        EnableReverseConnections = s.EnableReverseConnections;
        ProtectSystemToolsByDefault = s.ProtectSystemToolsByDefault;
        OnlyKnownDevicesMayRequest = s.OnlyKnownDevicesMayRequest;
        ShareWallpaper = s.ShareWallpaper;
        StartSessionsFullScreen = s.StartSessionsFullScreen;
        DefaultViewQuality = s.DefaultViewQuality;
        _signalingToken = s.SignalingToken;
    }

    public async Task RefreshKnownDevicesAsync()
    {
        var all = await _knownPeersRepository.GetAllAsync();
        KnownDevices.Clear();
        foreach (var k in all) KnownDevices.Add(k);
        OnPropertyChanged(nameof(HasNoKnownDevices));
    }

    public async Task ForgetKnownDeviceAsync(KnownPeer peer)
    {
        if (!MrDialog.Confirm($"Forget {peer.DisplayName}?",
                $"{peer.DeviceId} will be treated as a NEW device next time, and you will be asked to confirm its security code again.",
                yes: "Forget", no: "Cancel", kind: DialogKind.Warning)) return;
        await _knownPeersRepository.DeleteAsync(peer.DeviceId);
        _logger.LogInformation("Forgot known device {DeviceId}", peer.DeviceId);
        await RefreshKnownDevicesAsync();
    }

    private void RefreshInternetStatus()
    {
        IsInternetOnline = _coordinator.IsInternetSignalingReady;
        OnPropertyChanged(nameof(OnlineLabel));
        InternetStatusText = _coordinator.IsInternetSignalingReady
            ? "Ready for connections over the internet and this network"
            : _coordinator.InternetSignalingError is { } err
                ? err
                : "Connecting to the internet service… (this network still works)";
    }

    private async Task SendHostChatAsync()
    {
        var text = HostChatInput.Trim();
        if (string.IsNullOrEmpty(text)) return;
        HostChatInput = string.Empty;
        HostChatMessages.Add($"[{DateTime.Now:HH:mm}] You: {text}");
        await _coordinator.SendHostChatAsync(text);
    }

    private async Task CopyIdAsync()
    {
        try
        {
            Clipboard.SetDataObject(DeviceId, false);
            CopyButtonLabel = "Copied";
            await Task.Delay(1800);
            CopyButtonLabel = "Copy ID";
        }
        catch
        {
            StatusMessage = "Clipboard is busy; copy your ID manually.";
        }
    }

    private async Task ToggleThemeAsync()
    {
        SelectedTheme = SelectedTheme == AppThemeMode.Dark ? AppThemeMode.Light : AppThemeMode.Dark;
        await SaveSettingsAsync();
    }

    private async Task SaveSettingsAsync()
    {
        var settings = new AppSettings
        {
            DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? Environment.MachineName : DisplayName.Trim(),
            Theme = SelectedTheme,
            ListenPort = Math.Clamp(ListenPort, 1024, 65535),
            DiscoveryPort = Math.Clamp(DiscoveryPort, 1024, 65535),
            EnableLanDiscovery = EnableLanDiscovery,
            TargetFps = Math.Clamp(TargetFps, 5, 60),
            JpegQuality = Math.Clamp(JpegQuality, 20, 95),
            AllowInputByDefaultInPrompt = AllowInputByDefault,
            AllowClipboardByDefaultInPrompt = AllowClipboardByDefault,
            AllowFileTransferByDefaultInPrompt = AllowFileTransferByDefault,
            StunServer = StunServer.Trim(),
            CustomSignalingUrl = CustomSignalingUrl.Trim(),
            CustomTurnServer = CustomTurnServer.Trim(),
            TurnUsername = TurnUsername.Trim(),
            TurnPassword = TurnPassword,
            EnableReverseConnections = EnableReverseConnections,
            ProtectSystemToolsByDefault = ProtectSystemToolsByDefault,
            OnlyKnownDevicesMayRequest = OnlyKnownDevicesMayRequest,
            ShareWallpaper = ShareWallpaper,
            StartSessionsFullScreen = StartSessionsFullScreen,
            DefaultViewQuality = DefaultViewQuality,
            SignalingToken = _signalingToken
        };

        await _settingsRepository.SaveAsync(settings);
        if (_localIdentity is not null)
        {
            _coordinator.UpdateLiveSettings(_localIdentity, settings);
        }
        StatusMessage = "Settings saved";
        IsSettingsSavedNoticeVisible = true;
        await Task.Delay(2000);
        IsSettingsSavedNoticeVisible = false;
    }

    private async Task ConnectAsync()
    {
        var raw = PartnerIdInput.Trim();
        if (_securityService.IsValidDeviceId(raw))
        {
            await ConnectByIdAsync(_securityService.FormatDeviceId(raw));
            return;
        }

        // Direct IP or IP:Port (LAN, VPN, port-forwarded internet)
        var parts = raw.Split(':', StringSplitOptions.TrimEntries);
        if (IPAddress.TryParse(parts[0], out _))
        {
            int port = parts.Length > 1 && int.TryParse(parts[1], out int p) ? p : ListenPort;
            await ConnectWithDialogAsync(parts[0], (dlg, ct) => ConnectEndpointAsync(parts[0], port, parts[0], null, ct));
            return;
        }

        MrDialog.Show("Check the address", "Enter the other PC's 9-digit Device ID (for example 482-910-334) or an IP address.", DialogKind.Info);
    }

    /// <summary>Somebody connected to this PC comes first; otherwise the session this PC started.</summary>
    private async Task OnSessionStateAsync(ConnectionState changedTo)
    {
        var session = _sessionManager.CurrentSession ?? _coordinator.OutgoingSessions.CurrentSession;
        ConnectionState = _sessionManager.State != ConnectionState.Idle ? _sessionManager.State : _coordinator.OutgoingSessions.State;
        OnPropertyChanged(nameof(ConnectionStateLabel));
        OnPropertyChanged(nameof(IsConnected));
        IsHostSessionActive = _sessionManager.CurrentSession is { IsHost: true };
        ActiveHostBannerText = session is null
            ? string.Empty
            : session.IsHost
                ? $"ACTIVE REMOTE CONTROL by {session.RemoteDisplayName} ({session.RemoteDeviceId}, {session.RemoteEndpoint}) — Permissions: {session.GrantedPermissions}. Press Ctrl+Alt+F12 at any time to end it."
                : $"Controlling {session.RemoteDeviceId} ({session.RemoteEndpoint})";
        if (changedTo == ConnectionState.Idle) await RefreshHistoryAsync();
    }

    private bool _connectInProgress;

    /// <summary>
    /// Connect by Device ID: same network first (fast); if that PC can't be reached directly (e.g. its firewall),
    /// automatically over the internet path, where the other PC dials out and the firewall is not in the way.
    /// </summary>
    public Task ConnectByIdAsync(string formatted)
    {
        PartnerIdInput = formatted;
        var peer = DiscoveredPeers.FirstOrDefault(p => p.DeviceId == formatted); // snapshot on the UI thread
        var lanPeerCount = DiscoveredPeers.Count;
        var displayName = DisplayName;
        return ConnectWithDialogAsync(formatted, async (dlg, ct) =>
        {
            if (peer is not null)
            {
                _logger.LogInformation("Connecting to {Id} over LAN ({Ip}) — found by local discovery", formatted, peer.IpAddress);
                dlg.SetPhase("Connecting over your local network…");
                var lan = await ConnectEndpointAsync(peer.IpAddress, peer.Port, peer.DisplayName, peer.DeviceId, ct);
                if (lan.Approved || ct.IsCancellationRequested || !_coordinator.LastLanAttemptUnreachable) return lan;
                _logger.LogInformation("{Id} not reachable directly on the LAN; falling back to the internet path", formatted);
            }
            else
            {
                _logger.LogInformation("Connecting to {Id} over the internet (not seen by local discovery; {Count} LAN peer(s) visible)", formatted, lanPeerCount);
            }

            if (_localIdentity is null) return new SessionApprovalResult(false, SessionPermissions.None, null, "Not ready yet.");
            dlg.SetPhase("Finding the PC over the internet…");
            return await _coordinator.ConnectInternetByDeviceIdAsync(_localIdentity, displayName, formatted, ct);
        });
    }

    /// <summary>Shows the Connecting dialog while <paramref name="attempt"/> runs; on failure offers Retry.</summary>
    private async Task ConnectWithDialogAsync(string target, Func<ConnectingDialog, CancellationToken, Task<SessionApprovalResult>> attempt)
    {
        if (_connectInProgress) return;
        _connectInProgress = true;
        try
        {
            while (true)
            {
                var dlg = new ConnectingDialog(target);
                void OnState(object? _, ConnectionState s)
                {
                    if (s == ConnectionState.AwaitingHostApproval) dlg.SetPhase($"Waiting for {target} to accept your request…");
                    else if (s == ConnectionState.Connecting) dlg.SetPhase("Connecting securely…");
                }

                _coordinator.OutgoingSessions.StateChanged += OnState;
                dlg.Show();
                StatusMessage = $"Connecting to {target}…";
                SessionApprovalResult result;
                try
                {
                    // Run the network work off the UI thread so the window never freezes, and stop waiting the moment
                    // the user cancels (the attempt then cleans itself up in the background).
                    var work = Task.Run(() => attempt(dlg, dlg.Token));
                    var cancelled = Task.Delay(Timeout.Infinite, dlg.Token);
                    var first = await Task.WhenAny(work, cancelled);
                    result = first == work
                        ? await work
                        : new SessionApprovalResult(false, SessionPermissions.None, null, "Cancelled.");
                }
                catch (OperationCanceledException)
                {
                    result = new SessionApprovalResult(false, SessionPermissions.None, null, "Cancelled.");
                }
                finally
                {
                    _coordinator.OutgoingSessions.StateChanged -= OnState;
                    dlg.CloseQuietly();
                }

                if (result.Approved)
                {
                    StatusMessage = $"Connected to {target}";
                    await RefreshKnownDevicesAsync();
                    return;
                }

                if (dlg.Token.IsCancellationRequested)
                {
                    StatusMessage = "Connection cancelled";
                    return;
                }

                var reason = result.Reason ?? "Unknown error.";
                StatusMessage = $"Could not connect: {reason}";
                bool declined = reason.Contains("reject", StringComparison.OrdinalIgnoreCase) ||
                                reason.Contains("declin", StringComparison.OrdinalIgnoreCase) ||
                                reason.Contains("did not accept", StringComparison.OrdinalIgnoreCase);
                bool security = reason.Contains("SECURITY", StringComparison.Ordinal) || reason.Contains("forged", StringComparison.OrdinalIgnoreCase) ||
                                reason.Contains("man-in-the-middle", StringComparison.OrdinalIgnoreCase);
                var choice = MrDialog.Show(
                    declined ? "Request declined" : security ? "Connection blocked" : "Could not connect",
                    declined ? $"{target} did not accept the request." : reason,
                    declined ? DialogKind.Info : security ? DialogKind.Security : DialogKind.Error,
                    buttons: [new DialogButton("close", "Close", IsCancel: true), new DialogButton("retry", "Try again", IsPrimary: true)]);
                if (choice != "retry") return;
            }
        }
        finally
        {
            _connectInProgress = false;
        }
    }

    private Task<SessionApprovalResult> ConnectEndpointAsync(string hostIp, int port, string label, string? expectedDeviceId, CancellationToken ct)
    {
        if (_localIdentity is null) return Task.FromResult(new SessionApprovalResult(false, SessionPermissions.None, null, "Not ready yet."));
        return _coordinator.ConnectToPeerAsync(_localIdentity, DisplayName, hostIp, port, label, expectedDeviceId, ct);
    }

    private async Task AllowFirewallAsync()
    {
        StatusMessage = "Windows will ask for permission to allow MyRemote on home/work networks…";
        if (await _firewall.AllowInboundAsync())
        {
            IsFirewallBlocked = !await Task.Run(_firewall.IsInboundAllowed);
            StatusMessage = IsFirewallBlocked ? "Firewall rule could not be added." : "Done: PCs on your network can now connect to this PC.";
        }
        else
        {
            StatusMessage = "Firewall change cancelled.";
        }
    }

    private async Task RunDiagnosticsAsync()
    {
        DiagnosticsOutput = "Running STUN & IPv6 network diagnostics...";
        var report = await _diagnosticsService.RunDiagnosticsAsync(StunServer);
        DiagnosticsOutput = report.Summary;
        _logger.LogInformation("Network diagnostics: {Summary}", report.Summary);
    }

    private void CopyLogs()
    {
        try
        {
            Clipboard.SetDataObject(string.Join(Environment.NewLine, LogEntries), false);
            StatusMessage = "Audit logs copied to clipboard";
        }
        catch
        {
            StatusMessage = "Failed to copy logs to clipboard";
        }
    }

    private void OpenLogFolder()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = LogDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open log directory");
        }
    }
}
