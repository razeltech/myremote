using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyRemote.Core.Models;
using MyRemote.Desktop;
using MyRemote.Desktop.Dialogs;
using MyRemote.Desktop.ViewModels;

namespace MyRemote.Tests;

/// <summary>
/// Builds and renders the main windows with sample data. Always checks that they construct; when
/// MYREMOTE_RENDER_DIR is set it also writes PNGs for a visual review.
/// </summary>
public class UiPreviewTests
{
    /// <summary>Plain object with the same property names the main window binds to.</summary>
    public sealed class PreviewModel
    {
        public string DeviceId { get; set; } = "482-910-334";
        public string PublicKeyFingerprint { get; set; } = "A1B2-C3D4-E5F6-0718-293A";
        public string CopyButtonLabel { get; set; } = "Copy ID";
        public string PartnerIdInput { get; set; } = string.Empty;
        public bool IsWorkbenchVisible { get; set; } = true;
        public bool IsSessionsVisible { get; set; }
        public bool IsLogsVisible { get; set; }
        public bool IsSettingsVisible { get; set; }
        public bool IsAboutVisible { get; set; }
        public bool IsRecentTab { get; set; } = true;
        public bool IsDiscoveredTab { get; set; }
        public bool IsInternetOnline { get; set; } = true;
        public string OnlineLabel { get; set; } = "Ready";
        public string InternetStatusText { get; set; } = "Ready for connections over the internet and this network";
        public string StatusMessage { get; set; } = "Connected to 730-215-846";
        public string DiscoveredTabLabel { get; set; } = "On this network (1)";
        public string ThemeToggleLabel { get; set; } = "Switch to Light";
        public bool HasNoRecentDevices => RecentDevices.Count == 0;
        public bool HasNoDiscoveredPeers => DiscoveredPeers.Count == 0;
        public bool IsFirewallBlocked { get; set; }
        public bool IsHostSessionActive { get; set; }
        public ObservableCollection<RecentDevice> RecentDevices { get; } =
        [
            new("730-215-846", "Design-Studio", false, DateTimeOffset.UtcNow.AddMinutes(-12), 7, true),
            new("123-456-789", "Accounts-PC", true, DateTimeOffset.UtcNow.AddDays(-2), 1),
            new("555-010-777", "Reception laptop", false, DateTimeOffset.UtcNow.AddDays(-9), 3)
        ];
        public ObservableCollection<DiscoveredPeer> DiscoveredPeers { get; } =
        [
            new("730-215-846", "Design-Studio", "192.168.1.42", 48720, "Windows", DateTimeOffset.UtcNow)
        ];
    }

    private static void Render(FrameworkElement root, string file, int width, int height)
    {
        var dir = Environment.GetEnvironmentVariable("MYREMOTE_RENDER_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(Path.Combine(dir, file));
        enc.Save(fs);
    }

    [Fact]
    public void MainWindow_HomePage_RendersWithCards()
    {
        var error = UiSmokeTests.RunStaPublic(() =>
        {
            var w = new MainWindow { DataContext = new PreviewModel(), Width = 1180, Height = 760, Left = -5000, Top = -5000, ShowActivated = false };
            w.Show();
            w.UpdateLayout();
            Render((FrameworkElement)w.Content, "main-home.png", 1164, 721);
            w.Hide();
        });
        Assert.Null(error);
    }

    [Fact]
    public void Dialogs_Render()
    {
        var error = UiSmokeTests.RunStaPublic(() =>
        {
            var c = new ConnectingDialog("730-215-846") { Left = -5000, Top = -5000, ShowActivated = false };
            c.SetPhase("Waiting for 730-215-846 to accept your request…");
            c.Show();
            c.UpdateLayout();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            Render((FrameworkElement)c.Content, "dialog-connecting.png", (int)c.ActualWidth, (int)c.ActualHeight);
            c.CloseQuietly();
        });
        Assert.Null(error);
    }

    [Fact]
    public void HostSessionPanel_RendersBothPhases()
    {
        var error = UiSmokeTests.RunStaPublic(() =>
        {
            var req = new SessionRequest("r", "482-910-334", "Front-Desk", "Internet", SessionPermissions.AllControl,
                DateTimeOffset.UtcNow, "n", "AB12-CD34-EF56-7890-1A2B", true);
            var w = new HostSessionWindow(req, new AppSettings(), TimeSpan.FromSeconds(60)) { Left = -5000, Top = -5000, ShowActivated = false };
            w.Show();
            w.UpdateLayout();
            Render((FrameworkElement)w.Content, "host-request.png", (int)w.ActualWidth, (int)w.ActualHeight);

            var s = new RemoteSession("s", "730-215-846", "482-910-334", "Front-Desk", "Internet", true, TransportMode.InternetDirect,
                SessionPermissions.ViewScreen | SessionPermissions.MouseInput | SessionPermissions.KeyboardInput | SessionPermissions.SessionChat,
                DateTimeOffset.UtcNow, "t", "AB12-CD34-EF56-7890-1A2B", true);
            w.SetConnected(s);
            w.ShowPermissionRequest(SessionPermissions.ClipboardShare | SessionPermissions.FileTransfer);
            w.AddRemoteChat("Front-Desk", "Hi, I am opening the printer settings now.");
            w.UpdateLayout();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            Render((FrameworkElement)w.Content, "host-session.png", (int)w.ActualWidth, (int)w.ActualHeight);
            w.CloseAsExpired();
        });
        Assert.Null(error);
    }
}
