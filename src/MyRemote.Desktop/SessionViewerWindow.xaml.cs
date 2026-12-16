using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.Desktop.Dialogs;
using MyRemote.Desktop.Services;
using MyRemote.FileTransfer;
using MyRemote.Input;
using MyRemote.Network;
using MyRemote.Network.Protocol;
using MyRemote.ScreenCapture;

namespace MyRemote.Desktop;

public partial class SessionViewerWindow : Window
{
    private IPeerTransport _transport; // replaced when a lost session continues
    private readonly RemoteSessionCoordinator? _coordinator;
    private readonly ISessionManager _sessionManager;
    private readonly FileTransferService _fileTransferService;
    private readonly DispatcherTimer _statsTimer;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly VoiceAudioService _voiceAudio = new();

    private IReadOnlyList<MonitorDescriptor> _monitors = [];
    private int _selectedMonitorIndex;
    private int _frameCount;
    private long _bytesReceived;
    private bool _isFullScreen;
    private bool _isChatOpen;
    private DateTime _lastMouseMoveSent = DateTime.MinValue;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<FileDecisionPayload>> _pendingFileDecisions = new();
    private string _fileStatus = string.Empty;
    private bool _isSendingFile;
    private readonly FilePasteService? _filePaste;
    private readonly RemoteScreenPainter _painter;
    private volatile bool _usesTiles; // the remote PC sends changed parts; late whole pictures are ignored
    private (double X, double Y) _lastPosition;
    private int _decodePending; // controller side "latest frame wins": never queue more than one frame for the UI

    public SessionViewerWindow(
        IPeerTransport transport,
        ISessionManager sessionManager,
        FileTransferService fileTransferService,
        string remoteTitle,
        string? pathLabel = null,
        AppSettings? viewerSettings = null,
        FilePasteService? filePaste = null,
        RemoteSessionCoordinator? coordinator = null)
    {
        // Fields first: XAML may raise events while InitializeComponent runs (that crashed an early build).
        _transport = transport;
        _sessionManager = sessionManager;
        _fileTransferService = fileTransferService;
        _filePaste = filePaste;
        _coordinator = coordinator;
        InitializeComponent();
        _painter = new RemoteScreenPainter(RemoteScreenImage);
        WatchCaptureHiding();
        _moveTimer.Tick += (_, _) => SendPendingMove();
        _barTimer.Tick += (_, _) => HideBar();

        var s = sessionManager.CurrentSession;
        _remoteDeviceId = s?.RemoteDeviceId;
        RemoteTitleText.Text = remoteTitle;
        PathRun.Text = pathLabel ?? "Connected";
        Title = $"MyRemote — {remoteTitle}";
        if (viewerSettings is not null)
        {
            _qualityIndex = Math.Clamp(viewerSettings.DefaultViewQuality, 0, QualityOptions.Length - 1);
            bool fullScreen = viewerSettings.StartSessionsFullScreen;
            ContentRendered += (_, _) =>
            {
                SendQuality(); // also tells the remote PC what this version understands
                if (fullScreen && !_isFullScreen) ToggleFullScreen_Click(this, new RoutedEventArgs());
            };
        }
        ApplyTrustBadge(s);

        AttachTransport(transport);

        _voiceAudio.AudioCaptured += pcm =>
        {
            if (_transport.IsSessionActive && _sessionManager.HasPermission(SessionPermissions.VoiceChat))
            {
                _ = _transport.SendTokenBinaryAsync(_sessionManager, WireMessageType.VoiceAudio, string.Empty, pcm);
            }
        };

        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += (_, _) =>
        {
            var elapsed = DateTimeOffset.UtcNow - _startedAt;
            DurationRun.Text = elapsed.ToString(@"hh\:mm\:ss");
            int fps = Interlocked.Exchange(ref _frameCount, 0);
            long kb = Interlocked.Exchange(ref _bytesReceived, 0) / 1024;
            // Only changes are sent, so a quiet screen needs no updates at all.
            var picture = _usesTiles && fps == 0 ? "no changes" : _usesTiles ? $"{fps} updates/s" : $"{fps} FPS";
            TelemetryRun.Text = string.IsNullOrEmpty(_fileStatus)
                ? $"{picture} · {kb} KB/s"
                : $"{picture} · {kb} KB/s · {_fileStatus}";
        };
        _statsTimer.Start();

        // Shortcuts (Alt+Tab, Win, Ctrl+Esc, Alt+F4 …) go to the remote PC while this window is active.
        _keyboard = new KeyboardCapture(OnCapturedKey);
        Activated += (_, _) => _keyboard.Start();
        Deactivated += (_, _) =>
        {
            ReleaseCapturedKeys();
            ReleaseButtons();
        };
    }

    private readonly KeyboardCapture _keyboard;
    private readonly HashSet<ushort> _keysDownRemotely = [];

    /// <summary>Returns true to keep the key away from this PC.</summary>
    private bool OnCapturedKey(ushort vk, bool isDown)
    {
        if (vk == 0x7A) return false;                                  // F11 stays local (full screen)
        if (ChatInputBox.IsKeyboardFocused) return false;              // typing in the chat box
        if (!_sessionManager.HasPermission(SessionPermissions.KeyboardInput)) return false;

        if (isDown && TryPasteLocalFiles(vk,
                ctrl: _keysDownRemotely.Contains(VkLeftCtrl) || _keysDownRemotely.Contains(VkRightCtrl),
                otherModifier: _keysDownRemotely.Overlaps([0xA0, 0xA1, 0xA4, 0xA5, 0x5B, 0x5C]))) return true;

        if (isDown) _keysDownRemotely.Add(vk);
        else if (!_keysDownRemotely.Remove(vk)) return true;           // release of a key pressed before capture
        SendInput(new RemoteInputEvent(isDown ? InputEventType.KeyDown : InputEventType.KeyUp, VirtualKey: vk));
        return true;
    }

    /// <summary>On focus loss: release keys still held on the remote PC (no stuck Alt/Ctrl there) and stop capturing.</summary>
    private void ReleaseCapturedKeys()
    {
        _keyboard.Stop();
        foreach (var vk in _keysDownRemotely.ToArray())
        {
            SendInput(new RemoteInputEvent(InputEventType.KeyUp, VirtualKey: vk));
        }
        _keysDownRemotely.Clear();
    }

    private void OnScreenFrameReceived(object? sender, byte[] jpegBytes)
    {
        // Refuse anything that is not a sane-sized JPEG before the decoder touches it.
        if (!JpegInfo.IsAcceptableFrame(jpegBytes)) return;
        Interlocked.Add(ref _bytesReceived, jpegBytes.Length);
        if (Interlocked.Exchange(ref _decodePending, 1) == 1) return; // UI still busy with the previous frame
        Interlocked.Increment(ref _frameCount);

        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                using var ms = new MemoryStream(jpegBytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                if (!_usesTiles) RemoteScreenImage.Source = bmp;
            }
            catch
            {
                // Ignore corrupted frame
            }
            finally
            {
                Interlocked.Exchange(ref _decodePending, 0);
            }
        });
    }

    private void OnMonitorListReceived(object? sender, byte[] payload)
    {
        List<MonitorDescriptor>? list;
        try { list = JsonSerializer.Deserialize<List<MonitorDescriptor>>(payload); }
        catch (JsonException) { return; }
        if (list is null) return;
        list = list.Take(16).Where(m => m.Width is > 0 and <= 16384 && m.Height is > 0 and <= 16384).ToList();
        Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(payload, _shownMonitorList)) return; // the event and the stored copy can both arrive
            _shownMonitorList = payload;
            _monitors = list;
            _selectedMonitorIndex = 0;
            MonitorBtn.IsEnabled = list.Count > 1;
            RestoreMonitor(list.Count);
            MonitorBtn.ToolTip = list.Count > 1 ? $"Choose screen ({list.Count} screens)" : "The remote PC has one screen";
        });
    }

    private byte[]? _shownMonitorList;
    private bool _controlRequestPending;
    private SessionPermissions _askPending;   // non-control permissions asked for, waiting for the answer
    private bool _endedByMe;
    private readonly string? _remoteDeviceId;

    /// <summary>Raised when the technician clicks "Reconnect" after a session ended (Device ID).</summary>
    public static event Action<string>? ReconnectRequested;

    private bool HasInputControl => _sessionManager.HasPermission(SessionPermissions.MouseInput);

    private void OnPermissionsUpdated(object? sender, SessionPermissions permissions)
    {
        Dispatcher.BeginInvoke(() =>
        {
            bool hasControl = (permissions & SessionPermissions.MouseInput) != 0;
            ControlPausedBar.Visibility = hasControl ? Visibility.Collapsed : Visibility.Visible;
            if (!permissions.HasFlag(SessionPermissions.VoiceChat) && !_voiceAudio.IsMuted) StopVoiceLocally();
            if (_askPending != SessionPermissions.None)
            {
                var asked = _askPending;
                _askPending = SessionPermissions.None;
                var got = asked & permissions;
                var missing = asked & ~permissions;
                if (got != SessionPermissions.None)
                    MrDialog.Show("Access allowed", $"The remote user allowed: {HostSessionWindow.Describe(got)}.", DialogKind.Success, owner: this);
                else if (missing != SessionPermissions.None)
                    MrDialog.Show("Not allowed", $"The remote user declined: {HostSessionWindow.Describe(missing)}.", DialogKind.Info, owner: this);
            }
            AskControlBtn.IsEnabled = true;
            if (_controlRequestPending)
            {
                _controlRequestPending = false;
                ControlPausedText.Text = hasControl
                    ? ""
                    : "The remote user declined. You can still watch.";
            }
            else if (!hasControl)
            {
                ControlPausedText.Text = "The remote user paused your mouse and keyboard. You can still watch.";
            }
        });
    }

    private void AskControl_Click(object sender, RoutedEventArgs e) => AskForControl();

    private void AskForControl()
    {
        if (_controlRequestPending) return;
        _controlRequestPending = true;
        AskControlBtn.IsEnabled = false;
        ControlPausedText.Text = "Asked for control — waiting for the remote user…";
        _ = _transport.SendTokenJsonAsync(WireMessageType.PermissionRequest, SessionPermissions.MouseInput | SessionPermissions.KeyboardInput);
    }

    /// <summary>Ask the remote user for a permission they did not give (clipboard, files, voice, chat).</summary>
    private void AskFor(SessionPermissions wanted)
    {
        if (wanted.HasFlag(SessionPermissions.MouseInput)) { AskForControl(); return; }
        if (_askPending.HasFlag(wanted)) return;
        _askPending |= wanted;
        _ = _transport.SendTokenJsonAsync(WireMessageType.PermissionRequest, wanted);
    }

    /// <summary>"Not allowed" message with an "Ask them" button instead of a dead end.</summary>
    private void ShowNotAllowed(string title, SessionPermissions wanted)
    {
        if (_askPending.HasFlag(wanted))
        {
            MrDialog.Show(title, "You already asked — waiting for the remote user to answer on their screen.", DialogKind.Info, owner: this);
            return;
        }
        var choice = MrDialog.Show(title,
            $"The remote user did not allow {HostSessionWindow.Describe(wanted)} for this session. You can ask them; they decide on their screen.",
            DialogKind.Info, owner: this, buttons: [MrDialog.CloseButton, new DialogButton("ask", "Ask them", IsPrimary: true)]);
        if (choice == "ask") AskFor(wanted);
    }

    private void ChatInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            SendChat_Click(sender, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void ApplyTrustBadge(RemoteSession? s)
    {
        bool known = s?.RemoteIsKnownDevice == true;
        var brush = (System.Windows.Media.Brush)FindResource(known ? "AccentSuccessBrush" : "AccentWarningBrush");
        TrustBadge.BorderBrush = brush;
        TrustIcon.Foreground = brush;
        TrustText.Foreground = brush;
        TrustIcon.Text = known ? "\uE73E" : "\uE7BA";   // check mark / warning
        TrustText.Text = known ? "Verified · known device" : "Verified · NEW device";
        TrustBadge.ToolTip = string.IsNullOrEmpty(s?.RemoteSecurityCode)
            ? null
            : $"Identity verified cryptographically.\nSecurity code: {s.RemoteSecurityCode}\n" +
              (known ? "You have connected to this PC before." : "First connection: ask them to read their security code and compare.");
    }

    private void MonitorBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MonitorBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var m in _monitors)
        {
            var item = new MenuItem
            {
                Header = $"Screen {m.Index + 1}   {m.Width}×{m.Height}{(m.IsPrimary ? "   (main)" : "")}",
                IsChecked = m.Index == _selectedMonitorIndex
            };
            int index = m.Index;
            item.Click += (_, _) =>
            {
                _selectedMonitorIndex = index;
                _ = _transport.SendTokenJsonAsync(WireMessageType.SelectMonitor, index);
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.IsOpen = true;
    }

    private static readonly (string Label, int Quality, double Scale)[] QualityOptions =
    [
        ("Best picture", 85, 1.0),
        ("Balanced", 70, 0.85),
        ("Fastest (slow connections)", 50, 0.65)
    ];

    private int _qualityIndex = 1;

    private void SendQuality()
    {
        var (_, quality, scale) = QualityOptions[_qualityIndex];
        var features = PeerFeature.ScreenTiles;
        if (_filePaste is not null) features |= PeerFeature.FilePaste;
        if (_coordinator is not null) features |= PeerFeature.Resume;
        _ = _transport.SendTokenJsonAsync(WireMessageType.QualitySettings, new QualityPayload(30, quality, scale, features));
    }

    private void QualityBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = QualityBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        for (int i = 0; i < QualityOptions.Length; i++)
        {
            var label = QualityOptions[i].Label;
            var item = new MenuItem { Header = label, IsChecked = i == _qualityIndex };
            int idx = i;
            item.Click += (_, _) =>
            {
                _qualityIndex = idx;
                SendQuality();
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuItem { Header = "Quality also lowers automatically on slow connections", IsEnabled = false });
        menu.Items.Add(new Separator { Margin = new Thickness(4, 4, 4, 4), Background = (System.Windows.Media.Brush)FindResource("BorderSubtleBrush") });
        menu.Items.Add(new MenuItem { Header = "Permissions", IsEnabled = false, FontWeight = FontWeights.SemiBold });
        foreach (var (perm, label) in new[]
                 {
                     (SessionPermissions.MouseInput, "Mouse and keyboard"),
                     (SessionPermissions.ClipboardShare, "Clipboard"),
                     (SessionPermissions.FileTransfer, "File transfer"),
                     (SessionPermissions.VoiceChat, "Voice"),
                     (SessionPermissions.SessionChat, "Chat")
                 })
        {
            bool has = _sessionManager.HasPermission(perm);
            bool waiting = perm == SessionPermissions.MouseInput ? _controlRequestPending : _askPending.HasFlag(perm);
            var item = new MenuItem
            {
                Header = has ? $"✓  {label}" : waiting ? $"…  {label} — asked, waiting" : $"Ask for {label.ToLowerInvariant()}",
                IsEnabled = !has && !waiting
            };
            var wanted = perm;
            item.Click += (_, _) => AskFor(wanted);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void OnChatReceived(object? sender, ChatPayload chat)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ChatMessagesList.Items.Add($"[{chat.SentAtUtc.ToLocalTime():HH:mm}] {chat.SenderName}: {chat.Message}");
            while (ChatMessagesList.Items.Count > 200) ChatMessagesList.Items.RemoveAt(0);
            if (ChatMessagesList.Items.Count > 0) ChatMessagesList.ScrollIntoView(ChatMessagesList.Items[^1]);
            if ((!_isChatOpen || WindowState == WindowState.Minimized || !IsActive) && IsLoaded && Left > -2000)
            {
                ChatToastWindow.ShowMessage(chat.SenderName, chat.Message, () =>
                {
                    if (!_isChatOpen) ToggleChat_Click(this, new RoutedEventArgs());
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Activate();
                    ChatInputBox.Focus();
                });
            }
        });
    }

    private void OnFileDecisionReceived(object? sender, FileDecisionPayload decision)
    {
        if (_pendingFileDecisions.TryRemove(decision.TransferId, out var tcs))
        {
            tcs.TrySetResult(decision);
        }
    }

    private void OnVoiceAudioReceived(object? sender, byte[] pcm)
    {
        _voiceAudio.StartPlayback();
        _voiceAudio.PlayAudio(pcm);
    }

    private void ToggleVoice_Click(object sender, RoutedEventArgs e)
    {
        if (!_sessionManager.HasPermission(SessionPermissions.VoiceChat))
        {
            ShowNotAllowed("Voice not allowed", SessionPermissions.VoiceChat);
            return;
        }

        if (_voiceAudio.IsMuted)
        {
            _voiceAudio.StartPlayback();
            if (!_voiceAudio.IsCapturing && _voiceAudio.StartCapture() is { } micError)
            {
                MrDialog.Show("Microphone unavailable", micError, DialogKind.Warning, owner: this);
                return;
            }
            _voiceAudio.IsMuted = false;
            VoiceBtn.Tag = "On";
            VoiceBtn.ToolTip = "Voice: on (click to mute)";
        }
        else
        {
            StopVoiceLocally();
        }
    }

    private void StopVoiceLocally()
    {
        _voiceAudio.IsMuted = true;
        VoiceBtn.Tag = null;
        VoiceBtn.ToolTip = "Voice: off (click to talk)";
    }

    private (double nx, double ny) GetNormalizedCoords(System.Windows.Input.MouseEventArgs e)
    {
        var pos = e.GetPosition(RemoteScreenImage);
        double w = Math.Max(1.0, RemoteScreenImage.ActualWidth);
        double h = Math.Max(1.0, RemoteScreenImage.ActualHeight);
        _lastPosition = (Math.Clamp(pos.X / w, 0.0, 1.0), Math.Clamp(pos.Y / h, 0.0, 1.0));
        return _lastPosition;
    }

    private MonitorDescriptor? ActiveMonitor =>
        _selectedMonitorIndex >= 0 && _selectedMonitorIndex < _monitors.Count ? _monitors[_selectedMonitorIndex] : null;

    private void SendInput(RemoteInputEvent ev)
    {
        if (!_transport.IsSessionActive) return;
        var needed = ev.Type is InputEventType.KeyDown or InputEventType.KeyUp ? SessionPermissions.KeyboardInput : SessionPermissions.MouseInput;
        if (!_sessionManager.HasPermission(needed)) return; // paused by the remote user
        var mon = ActiveMonitor;
        var enriched = mon is null
            ? ev
            : ev with { MonitorLeft = mon.Left, MonitorTop = mon.Top, MonitorWidth = mon.Width, MonitorHeight = mon.Height };
        _ = _transport.SendTokenJsonAsync(WireMessageType.InputCommand, enriched);
    }

    private readonly HashSet<RemoteMouseButton> _buttonsDown = [];
    private readonly DispatcherTimer _moveTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(8) };
    private (double X, double Y)? _pendingMove;

    private void RemoteScreen_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _pendingMove = GetNormalizedCoords(e);
        SendPendingMove();
    }

    /// <summary>At most one position per 12 ms and none while the link is busy, but the last position is always sent.</summary>
    private void SendPendingMove()
    {
        if (_pendingMove is not { } p) { _moveTimer.Stop(); return; }
        var now = DateTime.UtcNow;
        var since = now - _lastMouseMoveSent;
        if (since.TotalMilliseconds < 12 || (_transport.IsCongested && since.TotalMilliseconds < 100))
        {
            _moveTimer.Start();
            return;
        }
        _moveTimer.Stop();
        _pendingMove = null;
        _lastMouseMoveSent = now;
        SendInput(new RemoteInputEvent(InputEventType.MouseMove, p.X, p.Y));
    }

    private static RemoteMouseButton ToRemote(MouseButton button) => button switch
    {
        MouseButton.Left => RemoteMouseButton.Left,
        MouseButton.Right => RemoteMouseButton.Right,
        MouseButton.Middle => RemoteMouseButton.Middle,
        _ => RemoteMouseButton.None
    };

    private void RemoteScreen_MouseDown(object sender, MouseButtonEventArgs e)
    {
        ScreenHost.Focus();
        var btn = ToRemote(e.ChangedButton);
        if (btn == RemoteMouseButton.None) return;
        _pendingMove = null; // the click carries its own position
        _buttonsDown.Add(btn);
        RemoteScreenImage.CaptureMouse(); // dragging may leave the picture; the release must still arrive
        var (nx, ny) = GetNormalizedCoords(e);
        SendInput(new RemoteInputEvent(InputEventType.MouseDown, nx, ny, btn));
    }

    private void RemoteScreen_MouseUp(object sender, MouseButtonEventArgs e)
    {
        var btn = ToRemote(e.ChangedButton);
        if (!_buttonsDown.Remove(btn)) return;
        _pendingMove = null;
        var (nx, ny) = GetNormalizedCoords(e);
        SendInput(new RemoteInputEvent(InputEventType.MouseUp, nx, ny, btn));
        if (_buttonsDown.Count == 0) RemoteScreenImage.ReleaseMouseCapture();
    }

    private void RemoteScreen_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e) => ReleaseButtons();

    /// <summary>Another window took over in the middle of a click or drag: let go on the remote PC as well.</summary>
    private void ReleaseButtons()
    {
        foreach (var btn in _buttonsDown.ToArray())
        {
            SendInput(new RemoteInputEvent(InputEventType.MouseUp, _lastPosition.X, _lastPosition.Y, btn));
        }
        _buttonsDown.Clear();
    }

    private void RemoteScreen_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        _pendingMove = null;
        var (nx, ny) = GetNormalizedCoords(e);
        SendInput(new RemoteInputEvent(InputEventType.MouseWheel, nx, ny, WheelDelta: e.Delta));
    }

    private void OnCursorShape(object? sender, byte shape)
    {
        var cursor = (RemoteCursorShape)shape switch
        {
            RemoteCursorShape.Text => Cursors.IBeam,
            RemoteCursorShape.Hand => Cursors.Hand,
            RemoteCursorShape.Wait => Cursors.Wait,
            RemoteCursorShape.Busy => Cursors.AppStarting,
            RemoteCursorShape.Cross => Cursors.Cross,
            RemoteCursorShape.SizeAll => Cursors.SizeAll,
            RemoteCursorShape.SizeWE => Cursors.SizeWE,
            RemoteCursorShape.SizeNS => Cursors.SizeNS,
            RemoteCursorShape.SizeNWSE => Cursors.SizeNWSE,
            RemoteCursorShape.SizeNESW => Cursors.SizeNESW,
            RemoteCursorShape.No => Cursors.No,
            _ => Cursors.Arrow
        };
        Dispatcher.BeginInvoke(() => RemoteScreenImage.Cursor = cursor);
    }

    private void OnScreenTilesReceived(object? sender, byte[] payload)
    {
        if (!_painter.Enqueue(payload)) return;
        _usesTiles = true;
        Interlocked.Add(ref _bytesReceived, payload.Length);
        Interlocked.Increment(ref _frameCount);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullScreen_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (ChatInputBox.IsKeyboardFocused || _keyboard.IsActive) return; // the hook already forwards keys
        int vk = KeyInterop.VirtualKeyFromKey(e.Key == Key.System ? e.SystemKey : e.Key);
        if (vk > 0 && vk <= 0xFE)
        {
            if (TryPasteLocalFiles((ushort)vk, Keyboard.Modifiers.HasFlag(ModifierKeys.Control), (Keyboard.Modifiers & ~ModifierKeys.Control) != 0))
            {
                e.Handled = true;
                return;
            }
            SendInput(new RemoteInputEvent(InputEventType.KeyDown, VirtualKey: (ushort)vk));
        }
    }

    private void Window_PreviewKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (ChatInputBox.IsKeyboardFocused || _keyboard.IsActive) return;
        int vk = KeyInterop.VirtualKeyFromKey(e.Key == Key.System ? e.SystemKey : e.Key);
        if (vk > 0 && vk <= 0xFE)
        {
            SendInput(new RemoteInputEvent(InputEventType.KeyUp, VirtualKey: (ushort)vk));
        }
    }

    private void SyncClipboard_Click(object sender, RoutedEventArgs e)
    {
        if (!_sessionManager.HasPermission(SessionPermissions.ClipboardShare))
        {
            ShowNotAllowed("Clipboard not allowed", SessionPermissions.ClipboardShare);
            return;
        }
        try
        {
            if (Clipboard.ContainsText() && Clipboard.GetText() is { Length: > 0 } text) _ = _transport.SendTokenJsonAsync(WireMessageType.ClipboardText, text);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MrDialog.Show("Clipboard busy", "Another program is using the clipboard. Please try again.", DialogKind.Info, owner: this);
        }
    }

    private void ToggleChat_Click(object sender, RoutedEventArgs e)
    {
        _isChatOpen = !_isChatOpen;
        ChatColumn.Width = _isChatOpen ? new GridLength(280) : new GridLength(0);
    }

    private void SendChat_Click(object sender, RoutedEventArgs e)
    {
        var text = ChatInputBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        if (!_sessionManager.HasPermission(SessionPermissions.SessionChat))
        {
            ShowNotAllowed("Chat not allowed", SessionPermissions.SessionChat);
            return;
        }
        ChatInputBox.Clear();
        if (text.Length > MyRemote.Security.InputSanitizer.MaxChatChars) text = text[..MyRemote.Security.InputSanitizer.MaxChatChars];
        ChatMessagesList.Items.Add($"[{DateTime.Now:HH:mm}] You: {text}");
        _ = _transport.SendTokenJsonAsync(WireMessageType.ChatText, new ChatPayload("Controller", text, DateTimeOffset.UtcNow));
    }

    private void ToggleFullScreen_Click(object sender, RoutedEventArgs e)
    {
        _isFullScreen = !_isFullScreen;
        WindowStyle = _isFullScreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        WindowState = _isFullScreen ? WindowState.Maximized : WindowState.Normal;
        FullScreenBtn.Content = _isFullScreen ? "\uE73F" : "\uE740";
        FullScreenBtn.ToolTip = _isFullScreen ? "Leave full screen (F11)" : "Full screen (F11)";
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        _endedByMe = true;
        if (_reconnectCts is not null)
        {
            Close(); // stops reconnecting
            return;
        }
        await _transport.DisconnectAsync("Disconnected by controller");
        Close();
    }

    protected override async void OnClosed(EventArgs e)
    {
        ReleaseCapturedKeys();
        _keyboard.Dispose();
        _statsTimer.Stop();
        _voiceAudio.Dispose();
        _closed = true;
        _reconnectCts?.Cancel();
        DetachTransport(_transport);
        _pasteCts?.Cancel();
        _moveTimer.Stop();
        _barTimer.Stop();
        _painter.Dispose();
        if (_transport.IsSessionActive)
        {
            await _transport.DisconnectAsync("Viewer window closed");
        }
        base.OnClosed(e);
    }
}
