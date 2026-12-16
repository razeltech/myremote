using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using MyRemote.Core.Models;
using MyRemote.Desktop.Dialogs;

namespace MyRemote.Desktop;

/// <summary>What the person being connected to decided in the request phase.</summary>
public sealed record HostDecision(bool Accepted, SessionPermissions Permissions, bool ProtectSystemTools, bool Expired);

/// <summary>
/// Shown on the PC being connected to: first as the connection request (who, verified identity, which permissions),
/// then — after Accept — as the live session panel (timer, permission tiles that can be changed at any time,
/// requests from the technician, mic, chat, End session).
/// </summary>
public partial class HostSessionWindow : Window
{
    public sealed record ChatLine(string Time, string Who, string Text, Brush WhoBrush);

    private readonly TaskCompletionSource<HostDecision> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly ObservableCollection<ChatLine> _chat = [];
    private readonly DateTime _expiresAtUtc;
    private readonly string _remoteName;
    private DateTime? _connectedAtUtc;
    private bool _connected;
    private bool _ended;
    private DateTime? _waitingUntilUtc; // connection lost; the same PC may continue until then
    private bool _suppressTileEvents;
    private SessionPermissions _pendingRequest;
    private HostFloatingBarWindow? _floatingBar;
    private bool _protectSystemTools = true;
    private bool _isMicOn;
    private bool _hasUnreadChat;

    public HostSessionWindow(SessionRequest request, AppSettings settings, TimeSpan timeout)
    {
        InitializeComponent();
        ChatList.ItemsSource = _chat;
        _remoteName = request.RequesterDisplayName;
        _expiresAtUtc = DateTime.UtcNow + timeout;

        NameText.Text = request.RequesterDisplayName;
        IdText.Text = request.RequesterDeviceId;
        InitialsText.Text = Initials(request.RequesterDisplayName);
        CodeRun.Text = string.IsNullOrEmpty(request.SecurityCode) ? "—" : request.SecurityCode;
        ApplyTrust(request.IsKnownDevice);

        _suppressTileEvents = true;
        var asked = request.RequestedPermissions;
        ControlTile.IsChecked = settings.AllowInputByDefaultInPrompt && asked.HasFlag(SessionPermissions.MouseInput);
        ClipboardTile.IsChecked = settings.AllowClipboardByDefaultInPrompt && asked.HasFlag(SessionPermissions.ClipboardShare);
        FilesTile.IsChecked = settings.AllowFileTransferByDefaultInPrompt && asked.HasFlag(SessionPermissions.FileTransfer);
        VoiceTile.IsChecked = false;
        ChatTile.IsChecked = asked.HasFlag(SessionPermissions.SessionChat);
        ProtectTile.IsChecked = settings.ProtectSystemToolsByDefault;
        _suppressTileEvents = false;

        AddSystemLine("Connection request received");
        ChatBox.IsEnabled = false;
        SendButton.IsEnabled = false;

        // Accept becomes clickable after 1.5 s (no accidental Enter/click while typing elsewhere).
        var enable = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        enable.Tick += (_, _) => { enable.Stop(); AcceptButton.IsEnabled = true; };
        enable.Start();

        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        StateChanged += (_, _) => OnHostWindowStateChanged();
        Activated += (_, _) =>
        {
            _hasUnreadChat = false;
            _floatingBar?.SetUnreadChat(false);
            ChatToastWindow.DismissActive();
        };
        Tick();
    }

    // ───────────── Events for the coordinator ─────────────

    /// <summary>Resolves when the request is accepted, declined, or expires.</summary>
    public Task<HostDecision> Decision => _decision.Task;

    /// <summary>During the session: the user changed a permission tile (new full set).</summary>
    public event Action<SessionPermissions>? PermissionsChanged;
    public event Action<bool>? ProtectToolsChanged;
    public event Action<string>? ChatSend;
    public event Func<(bool On, string? Error)>? MicToggle;
    public event Action? EndRequested;
    /// <summary>Answer to a technician's permission request (true = allowed).</summary>
    public event Action<SessionPermissions, bool>? RequestAnswered;
    /// <summary>Raised when a pending permission request was cleared outside Allow/Deny (e.g. via tile or disconnect).</summary>
    public event Action? PendingRequestCleared;

    public bool WasExpired { get; private set; }

    // ───────────── Request phase ─────────────

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        _decision.TrySetResult(new HostDecision(true, CurrentPermissions(), ProtectTile.IsChecked == true, false));
        EnterConnecting();
    }

    private void Decline_Click(object sender, RoutedEventArgs e)
    {
        _decision.TrySetResult(new HostDecision(false, SessionPermissions.None, false, false));
        _ended = true;
        Close();
    }

    /// <summary>Timeout, or the requester gave up.</summary>
    public void CloseAsExpired()
    {
        if (_connected || _ended) return;
        WasExpired = true;
        _decision.TrySetResult(new HostDecision(false, SessionPermissions.None, false, true));
        _ended = true;
        Close();
    }

    private void EnterConnecting()
    {
        RequestButtons.Visibility = Visibility.Collapsed;
        WarningText.Visibility = Visibility.Collapsed;
        CountdownText.Text = string.Empty;
        StatusText.Text = "Connecting…";
        Title = $"MyRemote — {_remoteName}";
    }

    // ───────────── Session phase (called by the coordinator) ─────────────

    public void SetConnected(RemoteSession session)
    {
        if (_ended) return;
        if (_waitingUntilUtc is not null)
        {
            _waitingUntilUtc = null;
            _connected = true;
            SetTilesEnabled(true);
            CountdownText.Text = string.Empty;
            StatusDot.Fill = (Brush)FindResource("AccentSuccessBrush");
            Title = $"MyRemote — {_remoteName} is connected";
            AddSystemLine("Connected again");
            ApplyPermissions(session.GrantedPermissions);
            Tick();
            return;
        }
        EnterConnecting();          // request-only parts go away, whichever way we got here
        // Out of the way: bottom-right corner of the screen it is on (the helper can still minimize or move it).
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - ActualWidth - 12);
        Top = Math.Max(area.Top, area.Bottom - ActualHeight - 12);
        _connected = true;
        _connectedAtUtc = DateTime.UtcNow;
        _protectSystemTools = ProtectTile.IsChecked == true;
        SessionButtons.Visibility = Visibility.Visible;
        StatusDot.Fill = (Brush)FindResource("AccentSuccessBrush");
        Title = $"MyRemote — {_remoteName} is connected";
        AddSystemLine("Session started");
        ApplyPermissions(session.GrantedPermissions);
        Tick();
    }

    public void ApplyPermissions(SessionPermissions permissions)
    {
        _suppressTileEvents = true;
        ControlTile.IsChecked = permissions.HasFlag(SessionPermissions.MouseInput);
        ClipboardTile.IsChecked = permissions.HasFlag(SessionPermissions.ClipboardShare);
        FilesTile.IsChecked = permissions.HasFlag(SessionPermissions.FileTransfer);
        VoiceTile.IsChecked = permissions.HasFlag(SessionPermissions.VoiceChat);
        ChatTile.IsChecked = permissions.HasFlag(SessionPermissions.SessionChat);
        _suppressTileEvents = false;
        bool chat = permissions.HasFlag(SessionPermissions.SessionChat);
        ChatBox.IsEnabled = chat;
        SendButton.IsEnabled = chat;
        MicButton.IsEnabled = permissions.HasFlag(SessionPermissions.VoiceChat);
        if (!MicButton.IsEnabled)
        {
            _isMicOn = false;
            MicText.Text = "Mic off";
            MicButton.Tag = null;
        }
        _floatingBar?.UpdatePermissions(permissions, _protectSystemTools, _isMicOn, _connected);
    }

    /// <summary>The connection was lost. Says so, and that the same person may come back, until the time is over or the user ends it.</summary>
    public void SetWaiting(DateTime untilUtc)
    {
        if (_ended) return;
        _waitingUntilUtc = untilUtc;
        _connected = false;
        _isMicOn = false;
        _pendingRequest = SessionPermissions.None;
        StatusDot.Fill = (Brush)FindResource("AccentWarningBrush");
        Title = $"MyRemote — waiting for {_remoteName}";
        RequestBar.Visibility = Visibility.Collapsed;
        PendingRequestCleared?.Invoke();
        MicText.Text = "Mic off";
        MicButton.Tag = null;
        MicButton.IsEnabled = false;
        ChatBox.IsEnabled = false;
        SendButton.IsEnabled = false;
        SetTilesEnabled(false);
        AddSystemLine("Connection lost");
        _floatingBar?.UpdatePermissions(CurrentPermissions(), _protectSystemTools, false, false);
        Tick();
    }

    /// <summary>Accepted, but the session never began (the other PC left in the meantime).</summary>
    public void EndIfNeverConnected(string reason)
    {
        if (_connectedAtUtc is null) SetEnded(reason);
    }

    public void EndWaiting(string reason)
    {
        if (_waitingUntilUtc is not null) SetEnded(reason);
    }

    private void SetTilesEnabled(bool on)
    {
        foreach (var tile in new[] { ControlTile, ClipboardTile, FilesTile, VoiceTile, ChatTile, ProtectTile }) tile.IsEnabled = on;
    }

    public void SetEnded(string reason)
    {
        if (_ended) return;
        _ended = true;
        _connected = false;
        _waitingUntilUtc = null;
        _pendingRequest = SessionPermissions.None;
        CloseFloatingBar();
        ChatToastWindow.DismissActive();
        RestoreFullPanel(activate: false);
        StatusDot.Fill = (Brush)FindResource("TextMutedBrush");
        StatusText.Text = "Session ended";
        CountdownText.Text = reason;
        SessionButtons.Visibility = Visibility.Collapsed;
        RequestBar.Visibility = Visibility.Collapsed;
        PendingRequestCleared?.Invoke();
        AddSystemLine($"Session ended: {reason}");
        ChatBox.IsEnabled = false;
        SendButton.IsEnabled = false;
        SetTilesEnabled(false);

        var close = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        close.Tick += (_, _) => { close.Stop(); Close(); };
        close.Start();
    }

    public void AddRemoteChat(string who, string text)
    {
        _chat.Add(new ChatLine(DateTime.Now.ToString("HH:mm"), who + ": ", text, (Brush)FindResource("AccentPrimaryBrush")));
        if (ChatList.Items.Count > 0) ChatList.ScrollIntoView(ChatList.Items[^1]);
        if (!IsVisible || WindowState == WindowState.Minimized || !IsActive)
        {
            _hasUnreadChat = true;
            _floatingBar?.SetUnreadChat(true);
            if (_connected && IsLoaded && Left > -2000)
            {
                ChatToastWindow.ShowMessage(who, text, () =>
                {
                    RestoreFullPanel(activate: true);
                    ChatBox.Focus();
                });
            }
        }
    }

    /// <summary>The technician asks for more permissions; shows Allow / Deny in the panel.</summary>
    public void ShowPermissionRequest(SessionPermissions wanted)
    {
        var added = wanted & ~_pendingRequest;
        _pendingRequest |= wanted;
        RequestText.Text = $"{_remoteName} asks for: {Describe(_pendingRequest)}";
        RequestBar.Visibility = Visibility.Visible;
        if (added != SessionPermissions.None) AddSystemLine($"Asked for {Describe(added)}");
        RestoreFullPanel(activate: true);
    }

    /// <summary>Restores the full host session panel from minimized/floating-bar state.</summary>
    public void RestoreFullPanel(bool activate = true)
    {
        _floatingBar?.Hide();
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (activate) Activate();
    }

    private void OnHostWindowStateChanged()
    {
        if (WindowState != WindowState.Minimized || _ended || (!_connected && _waitingUntilUtc is null)) return;
        EnsureFloatingBar();
        ShowInTaskbar = false;
        Hide();
        _floatingBar!.Show();
    }

    private void EnsureFloatingBar()
    {
        if (_floatingBar is not null) return;
        var bar = new HostFloatingBarWindow(_remoteName);
        bar.PermissionToggled += perms =>
        {
            if (!_connected) return;
            ApplyPermissions(perms);
            ClearPendingSatisfiedBy(perms);
            PermissionsChanged?.Invoke(perms);
        };
        bar.ProtectToolsToggled += on =>
        {
            _protectSystemTools = on;
            _suppressTileEvents = true;
            ProtectTile.IsChecked = on;
            _suppressTileEvents = false;
            if (_connected) ProtectToolsChanged?.Invoke(on);
        };
        bar.MicClicked += () => Mic_Click(this, new RoutedEventArgs());
        bar.RestoreRequested += () => RestoreFullPanel(activate: true);
        bar.EndClicked += () => EndRequested?.Invoke();
        bar.UpdatePermissions(CurrentPermissions(), _protectSystemTools, _isMicOn, _connected);
        bar.SetUnreadChat(_hasUnreadChat);
        _floatingBar = bar;
    }

    private void CloseFloatingBar()
    {
        if (_floatingBar is null) return;
        try { _floatingBar.Close(); } catch { /* already closing */ }
        _floatingBar = null;
    }

    private void ClearPendingSatisfiedBy(SessionPermissions currentPerms)
    {
        if (_pendingRequest == SessionPermissions.None) return;
        var remaining = _pendingRequest & ~currentPerms;
        if (remaining == _pendingRequest) return;
        var satisfied = _pendingRequest & currentPerms;
        _pendingRequest = remaining;
        if (satisfied != SessionPermissions.None) AddSystemLine($"You allowed {Describe(satisfied)}");
        if (_pendingRequest == SessionPermissions.None)
        {
            RequestBar.Visibility = Visibility.Collapsed;
            PendingRequestCleared?.Invoke();
        }
        else
        {
            RequestText.Text = $"{_remoteName} asks for: {Describe(_pendingRequest)}";
        }
    }

    private void AllowRequest_Click(object sender, RoutedEventArgs e) => AnswerRequest(true);
    private void DenyRequest_Click(object sender, RoutedEventArgs e) => AnswerRequest(false);

    private void AnswerRequest(bool allow)
    {
        var answered = _pendingRequest;
        _pendingRequest = SessionPermissions.None;
        RequestBar.Visibility = Visibility.Collapsed;
        AddSystemLine(allow ? $"You allowed {Describe(answered)}" : "You declined the request");
        RequestAnswered?.Invoke(answered, allow);
    }

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressTileEvents) return;
        if (ReferenceEquals(sender, ProtectTile))
        {
            _protectSystemTools = ProtectTile.IsChecked == true;
            _floatingBar?.UpdatePermissions(CurrentPermissions(), _protectSystemTools, _isMicOn, _connected);
            if (_connected) ProtectToolsChanged?.Invoke(_protectSystemTools);
            return;
        }
        var currentPerms = CurrentPermissions();
        ClearPendingSatisfiedBy(currentPerms);
        _floatingBar?.UpdatePermissions(currentPerms, _protectSystemTools, _isMicOn, _connected);
        if (_connected) PermissionsChanged?.Invoke(currentPerms);
    }

    private void Mic_Click(object sender, RoutedEventArgs e)
    {
        var result = MicToggle?.Invoke();
        if (result is null) return;
        if (result.Value.Error is { } error)
        {
            RestoreFullPanel(activate: true);
            MrDialog.Show("Microphone", error, DialogKind.Warning, owner: this);
            return;
        }
        _isMicOn = result.Value.On;
        MicText.Text = _isMicOn ? "Mic on" : "Mic off";
        MicButton.Tag = _isMicOn ? "On" : null;
        _floatingBar?.UpdatePermissions(CurrentPermissions(), _protectSystemTools, _isMicOn, _connected);
    }

    private void End_Click(object sender, RoutedEventArgs e) => EndRequested?.Invoke();

    private void Send_Click(object sender, RoutedEventArgs e) => SendChat();

    private void ChatBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SendChat();
            e.Handled = true;
        }
    }

    private void SendChat()
    {
        var text = ChatBox.Text.Trim();
        if (text.Length == 0) return;
        ChatBox.Clear();
        _chat.Add(new ChatLine(DateTime.Now.ToString("HH:mm"), "You: ", text, (Brush)FindResource("AccentSuccessBrush")));
        ChatSend?.Invoke(text);
    }

    // ───────────── Helpers ─────────────

    private SessionPermissions CurrentPermissions()
    {
        var p = SessionPermissions.ViewScreen;
        if (ControlTile.IsChecked == true) p |= SessionPermissions.MouseInput | SessionPermissions.KeyboardInput;
        if (ClipboardTile.IsChecked == true) p |= SessionPermissions.ClipboardShare;
        if (FilesTile.IsChecked == true) p |= SessionPermissions.FileTransfer;
        if (VoiceTile.IsChecked == true) p |= SessionPermissions.VoiceChat;
        if (ChatTile.IsChecked == true) p |= SessionPermissions.SessionChat;
        return p;
    }

    private void Tick()
    {
        if (_connected && _connectedAtUtc is { } start)
        {
            var elapsed = DateTime.UtcNow - start;
            StatusText.Text = $"Connected  {elapsed:hh\\:mm\\:ss}";
            _floatingBar?.UpdateStatus(true, false, $"{elapsed:hh\\:mm\\:ss}");
            return;
        }
        if (_waitingUntilUtc is { } until)
        {
            var rest = until - DateTime.UtcNow;
            if (rest < TimeSpan.Zero) rest = TimeSpan.Zero;
            StatusText.Text = "Connection lost";
            CountdownText.Text = $"{_remoteName} can continue for {rest:m\\:ss}. Press End session to stop this.";
            _floatingBar?.UpdateStatus(false, true, $"{rest:m\\:ss}");
            return;
        }
        if (_ended || _decision.Task.IsCompleted) return;

        var left = _expiresAtUtc - DateTime.UtcNow;
        if (left <= TimeSpan.Zero)
        {
            CloseAsExpired();
            return;
        }
        CountdownText.Text = $"Declines automatically in {Math.Ceiling(left.TotalSeconds):0} s";
    }

    private void AddSystemLine(string text) =>
        _chat.Add(new ChatLine(DateTime.Now.ToString("HH:mm"), "• ", text, (Brush)FindResource("TextMutedBrush")));

    private void ApplyTrust(bool known)
    {
        var brush = (Brush)FindResource(known ? "AccentSuccessBrush" : "AccentWarningBrush");
        TrustBadge.BorderBrush = brush;
        TrustIcon.Foreground = brush;
        TrustText.Foreground = brush;
        TrustIcon.Text = known ? "" : "";
        TrustText.Text = known
            ? "Verified · you have accepted this PC before"
            : "Verified · NEW device: compare the security code on the phone";
    }

    public static string Describe(SessionPermissions p)
    {
        var parts = new List<string>();
        if (p.HasFlag(SessionPermissions.MouseInput) || p.HasFlag(SessionPermissions.KeyboardInput)) parts.Add("mouse & keyboard");
        if (p.HasFlag(SessionPermissions.ClipboardShare)) parts.Add("clipboard");
        if (p.HasFlag(SessionPermissions.FileTransfer)) parts.Add("file transfer");
        if (p.HasFlag(SessionPermissions.VoiceChat)) parts.Add("voice");
        if (p.HasFlag(SessionPermissions.SessionChat)) parts.Add("chat");
        return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
    }

    private static string Initials(string name)
    {
        var words = name.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        var s = words.Length switch
        {
            0 => "?",
            1 => words[0][..Math.Min(2, words[0].Length)],
            _ => $"{words[0][0]}{words[1][0]}"
        };
        return s.ToUpperInvariant();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_connected && !_ended)
        {
            // Closing the panel during a session: ask, so the session isn't left without its controls.
            if (MrDialog.Confirm("End the session?", $"{_remoteName} is connected to this PC. Closing this window ends the session.",
                    yes: "End session", no: "Keep it open", kind: DialogKind.Warning, owner: this))
            {
                EndRequested?.Invoke();
            }
            e.Cancel = true;
            return;
        }

        if (!_decision.Task.IsCompleted)
        {
            _decision.TrySetResult(new HostDecision(false, SessionPermissions.None, false, false)); // closed = decline
        }
        CloseFloatingBar();
        ChatToastWindow.DismissActive();
        _timer.Stop();
        base.OnClosing(e);
    }
}
