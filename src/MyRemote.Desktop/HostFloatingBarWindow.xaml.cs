using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using MyRemote.Core.Models;

namespace MyRemote.Desktop;

/// <summary>
/// Compact, draggable always-on-top bar shown when <see cref="HostSessionWindow"/> is minimized during a session.
/// Uses a borderless window inside MyRemote's own process so Win32InputInjector blocks any remote interaction with it.
/// </summary>
public partial class HostFloatingBarWindow : Window
{
    public HostFloatingBarWindow(string remoteName)
    {
        InitializeComponent();
        NameText.Text = remoteName;
        Loaded += (_, _) => PositionInitial();
    }

    public event Action<SessionPermissions>? PermissionToggled;
    public event Action<bool>? ProtectToolsToggled;
    public event Action? MicClicked;
    public event Action? RestoreRequested;
    public event Action? EndClicked;

    private SessionPermissions _currentPermissions = SessionPermissions.ViewScreen;
    private bool _protectSystemTools = true;
    private bool _hasPositioned;

    public void UpdateStatus(bool connected, bool waiting, string timerText)
    {
        TimerText.Text = timerText;
        StatusDot.Fill = (Brush)FindResource(
            connected ? "AccentSuccessBrush" :
            waiting ? "AccentWarningBrush" :
            "TextMutedBrush");
        PermissionsBtn.IsEnabled = connected;
        if (!connected)
        {
            MicBtn.IsEnabled = false;
            MicBtn.Tag = null;
        }
    }

    public void UpdatePermissions(SessionPermissions permissions, bool protectSystemTools, bool micOn, bool isConnected)
    {
        _currentPermissions = permissions;
        _protectSystemTools = protectSystemTools;
        MicBtn.IsEnabled = isConnected && permissions.HasFlag(SessionPermissions.VoiceChat);
        MicBtn.Tag = micOn ? "On" : null;
        MicBtn.ToolTip = !MicBtn.IsEnabled ? "Voice permission is off" : micOn ? "Mic on (click to mute)" : "Mic off (click to talk)";
    }

    public void SetUnreadChat(bool unread) =>
        UnreadDot.Visibility = unread ? Visibility.Visible : Visibility.Collapsed;

    private void PositionInitial()
    {
        if (_hasPositioned) return;
        _hasPositioned = true;
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left + 8, area.Left + (area.Width - ActualWidth) / 2);
        Top = area.Top + 10;
    }

    private void DragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch (InvalidOperationException) { /* window closing */ }
        }
    }

    private void PermissionsBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = PermissionsBtn,
            Placement = PlacementMode.Bottom
        };

        AddToggle(menu, "Mouse & keyboard",
            _currentPermissions.HasFlag(SessionPermissions.MouseInput),
            SessionPermissions.MouseInput | SessionPermissions.KeyboardInput);
        AddToggle(menu, "Clipboard",
            _currentPermissions.HasFlag(SessionPermissions.ClipboardShare),
            SessionPermissions.ClipboardShare);
        AddToggle(menu, "File transfer",
            _currentPermissions.HasFlag(SessionPermissions.FileTransfer),
            SessionPermissions.FileTransfer);
        AddToggle(menu, "Voice",
            _currentPermissions.HasFlag(SessionPermissions.VoiceChat),
            SessionPermissions.VoiceChat);
        AddToggle(menu, "Chat",
            _currentPermissions.HasFlag(SessionPermissions.SessionChat),
            SessionPermissions.SessionChat);

        menu.Items.Add(new Separator { Background = (Brush)FindResource("BorderSubtleBrush"), Margin = new Thickness(4) });

        var protectItem = new MenuItem
        {
            Header = "Protect system tools",
            IsCheckable = true,
            IsChecked = _protectSystemTools,
            StaysOpenOnClick = true
        };
        protectItem.Click += (_, _) =>
        {
            _protectSystemTools = protectItem.IsChecked;
            ProtectToolsToggled?.Invoke(_protectSystemTools);
        };
        menu.Items.Add(protectItem);

        menu.IsOpen = true;
    }

    private void AddToggle(ContextMenu menu, string label, bool isChecked, SessionPermissions flag)
    {
        var item = new MenuItem
        {
            Header = label,
            IsCheckable = true,
            IsChecked = isChecked,
            StaysOpenOnClick = true
        };
        item.Click += (_, _) =>
        {
            if (item.IsChecked) _currentPermissions |= flag;
            else _currentPermissions &= ~flag;
            PermissionToggled?.Invoke(_currentPermissions);
        };
        menu.Items.Add(item);
    }

    private void MicBtn_Click(object sender, RoutedEventArgs e) => MicClicked?.Invoke();
    private void RestoreBtn_Click(object sender, RoutedEventArgs e) => RestoreRequested?.Invoke();
    private void EndBtn_Click(object sender, RoutedEventArgs e) => EndClicked?.Invoke();
}
