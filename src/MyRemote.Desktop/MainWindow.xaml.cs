using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using MyRemote.Core.Models;
using MyRemote.Desktop.ViewModels;

namespace MyRemote.Desktop;

public partial class MainWindow : Window
{
    private const int WmHotkey = 0x0312;
    private const int EmergencyHotkeyId = 0x4D52; // "MR"
    private const uint ModAlt = 0x0001, ModControl = 0x0002, ModNoRepeat = 0x4000;
    private const uint VkF12 = 0x7B;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => RegisterEmergencyHotkey();
        Closed += (_, _) => UnregisterHotKey(new WindowInteropHelper(this).Handle, EmergencyHotkeyId);
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    // ───────────── Emergency hotkey ─────────────

    /// <summary>Ctrl+Alt+F12 ends any incoming session immediately, even when the window is hidden in the tray.</summary>
    private void RegisterEmergencyHotkey()
    {
        var handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(handle)?.AddHook(WndProc);
        // If another app already owns the combination this fails silently; the banner's End button still works.
        RegisterHotKey(handle, EmergencyHotkeyId, ModControl | ModAlt | ModNoRepeat, VkF12);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == EmergencyHotkeyId)
        {
            if (Vm?.DisconnectHostCommand.CanExecute(null) == true) Vm.DisconnectHostCommand.Execute(null);
            handled = true;
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!App.IsExplicitExit)
        {
            e.Cancel = true;
            Hide();
            (Application.Current as App)?.NotifyMinimizedToTray();
            return;
        }
        base.OnClosing(e);
    }

    // ───────────── Navigation & menu ─────────────

    private void Go(NavSection section)
    {
        if (Vm is not null) Vm.ActiveSection = section;
    }

    private void NavHome_Click(object sender, RoutedEventArgs e) => Go(NavSection.Workbench);
    private void NavSessions_Click(object sender, RoutedEventArgs e) => Go(NavSection.Sessions);
    private void NavLogs_Click(object sender, RoutedEventArgs e) => Go(NavSection.Logs);
    private void NavAbout_Click(object sender, RoutedEventArgs e) => Go(NavSection.About);

    private void NavSettings_Click(object sender, RoutedEventArgs e)
    {
        NavGeneral.IsChecked = true;
        Go(NavSection.Settings);
    }

    private void NavKnownDevices_Click(object sender, RoutedEventArgs e)
    {
        NavDevices.IsChecked = true;
        Go(NavSection.Settings);
    }

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (MenuButton.ContextMenu is { } menu)
        {
            menu.PlacementTarget = MenuButton;
            menu.Placement = PlacementMode.Bottom;
            menu.HorizontalOffset = -170;
            menu.DataContext = DataContext;
            menu.IsOpen = true;
        }
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        if (Vm?.ToggleThemeCommand.CanExecute(null) == true) Vm.ToggleThemeCommand.Execute(null);
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => (Application.Current as App)?.ExitApplication();

    private void SettingsNav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string target }) return;
        foreach (var name in new[] { "SetGeneral", "SetPermissions", "SetViewing", "SetConnection", "SetDevices", "SetDiagnostics" })
        {
            if (FindName(name) is UIElement panel)
            {
                panel.Visibility = name == target ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    // ───────────── Connect ─────────────

    private void PartnerBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Vm?.ConnectCommand.CanExecute(null) == true)
        {
            Vm.ConnectCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void Invite_Click(object sender, RoutedEventArgs e) => Vm?.CopyInvite();

    private async void RecentCard_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is FrameworkElement { Tag: RecentDevice recent })
        {
            if (recent.IsOffline)
            {
                var choice = Dialogs.MrDialog.Show($"{recent.Title} is offline",
                    "MyRemote is not running on that PC, or it is not connected to the internet. Ask them to open MyRemote, then try again.",
                    Dialogs.DialogKind.Info, owner: this,
                    buttons: [Dialogs.MrDialog.CloseButton, new Dialogs.DialogButton("try", "Try anyway", IsPrimary: true)]);
                if (choice != "try") return;
            }
            await Vm.ConnectByIdAsync(recent.DeviceId);
        }
    }

    private async void DiscoveredCard_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is FrameworkElement { Tag: DiscoveredPeer peer })
        {
            await Vm.ConnectToDiscoveredPeerAsync(peer);
        }
    }

    private void RecentMenu_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // don't also "click" the card underneath
        if (Vm is null || sender is not Button { Tag: RecentDevice recent } button) return;
        ShowCardMenu(button,
            ("", "Connect", async () => await Vm.ConnectByIdAsync(recent.DeviceId)),
            ("", "Copy Device ID", () => { Vm.CopyText(recent.DeviceId, "Device ID"); return Task.CompletedTask; }),
            ("", "Remove from recent", () => Vm.RemoveRecentAsync(recent.DeviceId)));
    }

    private void DiscoveredMenu_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Vm is null || sender is not Button { Tag: DiscoveredPeer peer } button) return;
        ShowCardMenu(button,
            ("", "Connect", async () => await Vm.ConnectToDiscoveredPeerAsync(peer)),
            ("", "Copy Device ID", () => { Vm.CopyText(peer.DeviceId, "Device ID"); return Task.CompletedTask; }));
    }

    private static void ShowCardMenu(Button anchor, params (string Glyph, string Text, Func<Task> Action)[] items)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var (glyph, text, action) in items)
        {
            var header = new TextBlock();
            header.Inlines.Add(new System.Windows.Documents.Run(glyph) { FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets") });
            header.Inlines.Add(new System.Windows.Documents.Run("  " + text));
            var item = new MenuItem { Header = header };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async void ForgetDevice_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is FrameworkElement { Tag: KnownPeer peer })
        {
            await Vm.ForgetKnownDeviceAsync(peer);
        }
    }
}
