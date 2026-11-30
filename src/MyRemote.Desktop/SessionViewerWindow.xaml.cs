using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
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
    private readonly IPeerTransport _transport;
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
    private int _decodePending; // controller side "latest frame wins": never queue more than one frame for the UI

    public SessionViewerWindow(
        IPeerTransport transport,
        ISessionManager sessionManager,
        FileTransferService fileTransferService,
        string remoteTitle,
        string? pathLabel = null,
        AppSettings? viewerSettings = null)
    {
        // Fields first: XAML may raise events while InitializeComponent runs (that caused the 1.1.0 viewer crash).
        _transport = transport;
        _sessionManager = sessionManager;
        _fileTransferService = fileTransferService;
        InitializeComponent();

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
                if (_qualityIndex != 1)
                {
                    var (_, q, scale) = QualityOptions[_qualityIndex];
                    _ = _transport.SendTokenJsonAsync(WireMessageType.QualitySettings, new QualityPayload(30, q, scale));
                }
                if (fullScreen && !_isFullScreen) ToggleFullScreen_Click(this, new RoutedEventArgs());
            };
        }
        ApplyTrustBadge(s);

        _transport.ScreenFrameReceived += OnScreenFrameReceived;
        _transport.MonitorListPayloadReceived += OnMonitorListReceived;
        _transport.ChatReceived += OnChatReceived;
        _transport.VoiceAudioReceived += OnVoiceAudioReceived;
        _transport.FileDecisionReceived += OnFileDecisionReceived;
        _transport.PermissionsUpdated += OnPermissionsUpdated;
        _transport.SessionDisconnected += OnSessionDisconnected;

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
            TelemetryRun.Text = string.IsNullOrEmpty(_fileStatus)
                ? $"{fps} FPS · {kb} KB/s"
                : $"{fps} FPS · {kb} KB/s · {_fileStatus}";
        };
        _statsTimer.Start();

        // Shortcuts (Alt+Tab, Win, Ctrl+Esc, Alt+F4 …) go to the remote PC while this window is active.
        _keyboard = new KeyboardCapture(OnCapturedKey);
        Activated += (_, _) => _keyboard.Start();
        Deactivated += (_, _) => ReleaseCapturedKeys();
    }

    private readonly KeyboardCapture _keyboard;
    private readonly HashSet<ushort> _keysDownRemotely = [];

    /// <summary>Returns true to keep the key away from this PC.</summary>
    private bool OnCapturedKey(ushort vk, bool isDown)
    {
        if (vk == 0x7A) return false;                                  // F11 stays local (full screen)
        if (ChatInputBox.IsKeyboardFocused) return false;              // typing in the chat box
        if (!_sessionManager.HasPermission(SessionPermissions.KeyboardInput)) return false;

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
                RemoteScreenImage.Source = bmp;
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
            _monitors = list;
            _selectedMonitorIndex = 0;
            MonitorBtn.IsEnabled = list.Count > 1;
            MonitorBtn.ToolTip = list.Count > 1 ? $"Choose screen ({list.Count} screens)" : "The remote PC has one screen";
        });
    }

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
        _controlRequestPending = true;
        AskControlBtn.IsEnabled = false;
        ControlPausedText.Text = "Asked for control — waiting for the remote user…";
        _ = _transport.SendTokenJsonAsync(WireMessageType.PermissionRequest, SessionPermissions.MouseInput | SessionPermissions.KeyboardInput);
    }

    /// <summary>Ask the remote user for a permission they did not give (clipboard, files, voice, chat).</summary>
    private void AskFor(SessionPermissions wanted)
    {
        if (wanted.HasFlag(SessionPermissions.MouseInput)) { AskForControl(); return; }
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

    private void QualityBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = QualityBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        for (int i = 0; i < QualityOptions.Length; i++)
        {
            var (label, q, scale) = QualityOptions[i];
            var item = new MenuItem { Header = label, IsChecked = i == _qualityIndex };
            int idx = i;
            item.Click += (_, _) =>
            {
                _qualityIndex = idx;
                _ = _transport.SendTokenJsonAsync(WireMessageType.QualitySettings, new QualityPayload(30, q, scale));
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

    private void OnSessionDisconnected(object? sender, string reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_endedByMe)
            {
                Close();
                return;
            }

            Hide();
            var choice = MrDialog.Show("Session ended", reason, DialogKind.Info,
                buttons: [new DialogButton("close", "Close", IsCancel: true), new DialogButton("reconnect", "Reconnect", IsPrimary: true)]);
            Close();
            if (choice == "reconnect" && _remoteDeviceId is { } id) ReconnectRequested?.Invoke(id);
        });
    }

    private (double nx, double ny) GetNormalizedCoords(System.Windows.Input.MouseEventArgs e)
    {
        var pos = e.GetPosition(RemoteScreenImage);
        double w = Math.Max(1.0, RemoteScreenImage.ActualWidth);
        double h = Math.Max(1.0, RemoteScreenImage.ActualHeight);
        return (Math.Clamp(pos.X / w, 0.0, 1.0), Math.Clamp(pos.Y / h, 0.0, 1.0));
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

    private void RemoteScreen_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if ((DateTime.UtcNow - _lastMouseMoveSent).TotalMilliseconds < 16) return;
        _lastMouseMoveSent = DateTime.UtcNow;
        var (nx, ny) = GetNormalizedCoords(e);
        SendInput(new RemoteInputEvent(InputEventType.MouseMove, nx, ny));
    }

    private void RemoteScreen_MouseDown(object sender, MouseButtonEventArgs e)
    {
        ScreenHost.Focus();
        var (nx, ny) = GetNormalizedCoords(e);
        var btn = e.ChangedButton switch
        {
            MouseButton.Left => RemoteMouseButton.Left,
            MouseButton.Right => RemoteMouseButton.Right,
            MouseButton.Middle => RemoteMouseButton.Middle,
            _ => RemoteMouseButton.None
        };
        if (btn != RemoteMouseButton.None)
        {
            SendInput(new RemoteInputEvent(InputEventType.MouseDown, nx, ny, btn));
        }
    }

    private void RemoteScreen_MouseUp(object sender, MouseButtonEventArgs e)
    {
        var (nx, ny) = GetNormalizedCoords(e);
        var btn = e.ChangedButton switch
        {
            MouseButton.Left => RemoteMouseButton.Left,
            MouseButton.Right => RemoteMouseButton.Right,
            MouseButton.Middle => RemoteMouseButton.Middle,
            _ => RemoteMouseButton.None
        };
        if (btn != RemoteMouseButton.None)
        {
            SendInput(new RemoteInputEvent(InputEventType.MouseUp, nx, ny, btn));
        }
    }

    private void RemoteScreen_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var (nx, ny) = GetNormalizedCoords(e);
        SendInput(new RemoteInputEvent(InputEventType.MouseWheel, nx, ny, WheelDelta: e.Delta));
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
        if (Clipboard.ContainsText())
        {
            _ = _transport.SendTokenJsonAsync(WireMessageType.ClipboardText, Clipboard.GetText());
        }
    }

    private async void SendFile_Click(object sender, RoutedEventArgs e)
    {
        if (!_sessionManager.HasPermission(SessionPermissions.FileTransfer))
        {
            ShowNotAllowed("File transfer not allowed", SessionPermissions.FileTransfer);
            return;
        }
        if (_isSendingFile)
        {
            MrDialog.Show("Please wait", "A file is already being sent.", DialogKind.Info, owner: this);
            return;
        }

        var dlg = new OpenFileDialog();
        if (dlg.ShowDialog(this) != true) return;

        _isSendingFile = true;
        try
        {
            _fileStatus = "Preparing file…";
            var offer = await _fileTransferService.PrepareOfferAsync(dlg.FileName);

            // 1. Offer, then wait for the remote user to accept before sending any data.
            var decisionTcs = new TaskCompletionSource<FileDecisionPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingFileDecisions[offer.TransferId] = decisionTcs;
            _fileStatus = $"Waiting for remote user to accept {offer.FileName}…";
            await _transport.SendTokenJsonAsync(WireMessageType.FileOffer, offer);

            var finished = await Task.WhenAny(decisionTcs.Task, Task.Delay(TimeSpan.FromMinutes(2)));
            _pendingFileDecisions.TryRemove(offer.TransferId, out _);
            if (finished != decisionTcs.Task)
            {
                MrDialog.Show("No answer", "The remote user did not answer the file offer.", DialogKind.Info, owner: this);
                return;
            }

            var decision = await decisionTcs.Task;
            if (!decision.Accepted)
            {
                MrDialog.Show("File not sent", decision.Reason ?? "The remote user declined the file.", DialogKind.Info, owner: this);
                return;
            }

            // 2. Stream binary chunks (transport applies backpressure), showing progress.
            byte[] buffer = new byte[FileTransferService.ChunkSizeBytes];
            long sent = 0;
            await using (var fs = File.OpenRead(dlg.FileName))
            {
                int read;
                while ((read = await fs.ReadAsync(buffer)) > 0)
                {
                    if (!_transport.IsSessionActive) throw new IOException("Session ended during transfer.");
                    await _transport.SendTokenBinaryAsync(_sessionManager, WireMessageType.FileChunk, offer.TransferId, buffer.AsMemory(0, read));
                    sent += read;
                    _fileStatus = $"Sending {offer.FileName}: {(offer.TotalBytes == 0 ? 100 : sent * 100 / offer.TotalBytes)}%";
                }
            }

            await _transport.SendTokenJsonAsync(WireMessageType.FileComplete, offer.TransferId);
            MrDialog.Show("File sent", $"{offer.FileName} ({offer.TotalBytes:N0} bytes) was delivered; the remote PC verifies its integrity.", DialogKind.Success, owner: this);
        }
        catch (Exception ex)
        {
            MrDialog.Error("File transfer failed", ex.Message, owner: this);
        }
        finally
        {
            _isSendingFile = false;
            _fileStatus = string.Empty;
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
        await _transport.DisconnectAsync("Disconnected by controller");
        Close();
    }

    protected override async void OnClosed(EventArgs e)
    {
        ReleaseCapturedKeys();
        _keyboard.Dispose();
        _statsTimer.Stop();
        _voiceAudio.Dispose();
        _transport.ScreenFrameReceived -= OnScreenFrameReceived;
        _transport.MonitorListPayloadReceived -= OnMonitorListReceived;
        _transport.ChatReceived -= OnChatReceived;
        _transport.VoiceAudioReceived -= OnVoiceAudioReceived;
        _transport.FileDecisionReceived -= OnFileDecisionReceived;
        _transport.PermissionsUpdated -= OnPermissionsUpdated;
        _transport.SessionDisconnected -= OnSessionDisconnected;
        if (_transport.IsSessionActive)
        {
            await _transport.DisconnectAsync("Viewer window closed");
        }
        base.OnClosed(e);
    }
}
