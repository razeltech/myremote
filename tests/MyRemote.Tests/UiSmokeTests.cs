using System.Windows;
using MyRemote.Core.Models;
using MyRemote.Desktop;
using MyRemote.FileTransfer;

namespace MyRemote.Tests;

/// <summary>Builds the real WPF windows (no network) so construction-time crashes are caught before release.</summary>
public class UiSmokeTests
{
    private static readonly object AppInitLock = new();

    internal static Exception? RunStaPublic(Action action) => RunSta(action);

    private static Exception? RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                lock (AppInitLock)
                {
                    if (Application.Current is null)
                    {
                        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                        foreach (var name in new[] { "Themes/DarkTheme.xaml", "Themes/SharedStyles.xaml" })
                        {
                            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                            {
                                Source = new Uri($"pack://application:,,,/MyRemote;component/{name}", UriKind.Absolute)
                            });
                        }
                    }
                }
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return error;
    }

    /// <summary>Regression: the viewer threw NullReferenceException in its constructor (2026-11-30 field test), so it never opened.</summary>
    [Fact]
    public void SessionViewerWindow_ConstructsWithoutError()
    {
        using var node = new TestNode("Viewer");
        using var transport = node.CreateLan();
        var error = RunSta(() =>
        {
            var w = new SessionViewerWindow(transport, node.Sessions, new FileTransferService(node.Sessions), "Test PC");
            w.Close();
        });
        Assert.Null(error);
    }

    [Fact]
    public void MainWindow_WithThumbnailTiles_ConstructsWithoutError()
    {
        var error = RunSta(() =>
        {
            var w = new MainWindow();
            w.Close();
        });
        Assert.Null(error);
    }

    [Fact]
    public void WallpaperThumbnail_IsSmallValidJpeg()
    {
        byte[]? jpeg = null;
        var error = RunSta(() => jpeg = MyRemote.ScreenCapture.WallpaperThumbnail.CreateJpeg());
        Assert.Null(error);
        Assert.NotNull(jpeg);
        Assert.True(jpeg!.Length <= MyRemote.ScreenCapture.WallpaperThumbnail.MaxBytes);
        Assert.True(MyRemote.ScreenCapture.JpegInfo.TryGetSize(jpeg, out var w, out var h));
        Assert.Equal((320, 180), (w, h));
    }

    [Fact]
    public void ThumbnailStore_OnlyAcceptsVerifiedIdsAndRealJpegs()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"myremote-thumbs-{Guid.NewGuid():N}");
        var old = MyRemote.Desktop.Services.ThumbnailStore.Directory;
        MyRemote.Desktop.Services.ThumbnailStore.Directory = dir;
        try
        {
            byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0, 180, 1, 64, 0x03, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1, 0xFF, 0xD9];
            Assert.True(MyRemote.Desktop.Services.ThumbnailStore.TrySave("123-456-789", jpeg));
            Assert.True(File.Exists(Path.Combine(dir, "123-456-789.jpg")));
            Assert.False(MyRemote.Desktop.Services.ThumbnailStore.TrySave(@"..\..\evil", jpeg));   // path trick
            Assert.False(MyRemote.Desktop.Services.ThumbnailStore.TrySave("123-456-789", [1, 2, 3])); // not a JPEG
            Assert.Null(MyRemote.Desktop.Services.ThumbnailStore.PathFor(@"C:\Windows\x"));
        }
        finally
        {
            MyRemote.Desktop.Services.ThumbnailStore.Directory = old;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>Renders the viewer toolbar to PNG when MYREMOTE_RENDER_DIR is set (visual check during development).</summary>
    [Fact]
    public void SessionViewerWindow_RendersToolbar()
    {
        var dir = Environment.GetEnvironmentVariable("MYREMOTE_RENDER_DIR");
        using var node = new TestNode("Viewer");
        using var transport = node.CreateLan();
        var error = RunSta(() =>
        {
            var w = new SessionViewerWindow(transport, node.Sessions, new FileTransferService(node.Sessions), "Design-Studio", "Local network · 192.168.1.42")
            {
                Width = 1280, Height = 300, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = -4000, ShowActivated = false
            };
            w.Show();
            w.UpdateLayout();
            if (!string.IsNullOrEmpty(dir))
            {
                var root = (FrameworkElement)w.Content;
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)root.ActualWidth, 80, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bmp.Render(root);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var fs = File.Create(Path.Combine(dir, "viewer-toolbar.png"));
                enc.Save(fs);
            }
            w.Close();
        });
        Assert.Null(error);
    }

    [Fact]
    public void RecentDevice_Subtitle_DescribesDirectionAndTime()
    {
        var r = new MyRemote.Desktop.ViewModels.RecentDevice("123-456-789", "Design-Studio", false, DateTimeOffset.UtcNow.AddMinutes(-5), 3);
        Assert.Equal("Design-Studio", r.Title);
        Assert.Equal("You connected · 5 min ago · 3 sessions", r.Subtitle);
        Assert.Equal("123-456-789", (r with { DisplayName = "123-456-789" }).Title);
    }

    [Fact]
    public void FirewallCheck_DoesNotThrow()
    {
        var fw = new MyRemote.Desktop.Services.FirewallService(Microsoft.Extensions.Logging.Abstractions.NullLogger<MyRemote.Desktop.Services.FirewallService>.Instance);
        _ = fw.IsInboundAllowed();
    }

    /// <summary>Real microphone + speakers on this PC (skipped when there is no microphone).</summary>
    [Fact]
    public async Task Voice_CapturesFromMicrophone_AndPlaysWithoutError()
    {
        using var voice = new MyRemote.Desktop.Services.VoiceAudioService();
        long captured = 0;
        voice.AudioCaptured += b => Interlocked.Add(ref captured, b.Length);
        var error = voice.StartCapture();
        if (error is not null) return; // no microphone on this machine
        voice.IsMuted = false;
        await Task.Delay(800);
        voice.StopCapture();
        Assert.True(Interlocked.Read(ref captured) >= 16000, $"only {captured} bytes in 800 ms (expected ~25600)");

        voice.StartPlayback();
        for (int i = 0; i < 30; i++) voice.PlayAudio(new byte[1280]); // silence; more packets than slots → some dropped, no crash
        await Task.Delay(200);
        voice.StopPlayback();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out WinRect rect);
    private struct WinRect { public int Left, Top, Right, Bottom; }

    /// <summary>On MyRemote's own windows only a left click on the title bar (move) or minimize button passes.</summary>
    [Fact]
    public void InputGuard_LetsHelperMoveOrMinimizeMyRemote_ButNothingElse()
    {
        bool caption = false, client = true, close = true, rightCaption = true, minimizeSomewhere = false;
        var error = RunSta(() =>
        {
            var w = new Window { Width = 420, Height = 260, Left = 200, Top = 200, ResizeMode = ResizeMode.CanMinimize,
                                 WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, Title = "guard test" };
            w.Show();
            w.UpdateLayout();
            var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            GetWindowRect(hwnd, out var r);
            var clientTop = (int)w.PointToScreen(new Point(0, 0)).Y;
            int captionY = (r.Top + clientTop) / 2;
            MyRemote.Input.RemoteInputEvent Down(MyRemote.Input.RemoteMouseButton b) =>
                new(MyRemote.Input.InputEventType.MouseDown, 0, 0, b);

            caption = MyRemote.Input.Win32InputInjector.IsMoveOrMinimizeClick(Down(MyRemote.Input.RemoteMouseButton.Left), hwnd, (r.Left + 80, captionY));
            rightCaption = MyRemote.Input.Win32InputInjector.IsMoveOrMinimizeClick(Down(MyRemote.Input.RemoteMouseButton.Right), hwnd, (r.Left + 80, captionY));
            client = MyRemote.Input.Win32InputInjector.IsMoveOrMinimizeClick(Down(MyRemote.Input.RemoteMouseButton.Left), hwnd, ((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2));
            close = MyRemote.Input.Win32InputInjector.IsMoveOrMinimizeClick(Down(MyRemote.Input.RemoteMouseButton.Left), hwnd, (r.Right - 15, captionY));
            // The minimize button sits left of maximize/close; at least one point there must pass as "minimize or caption".
            for (int x = r.Right - 200; x < r.Right - 100 && !minimizeSomewhere; x += 5)
                minimizeSomewhere = MyRemote.Input.Win32InputInjector.IsMoveOrMinimizeClick(Down(MyRemote.Input.RemoteMouseButton.Left), hwnd, (x, captionY));
            w.Close();
        });

        Assert.Null(error);
        Assert.True(caption, "title bar should allow moving");
        Assert.True(minimizeSomewhere, "minimize area should pass");
        Assert.False(rightCaption, "right click (system menu) must stay blocked");
        Assert.False(client, "inside the window must stay blocked");
        Assert.False(close, "close button must stay blocked");
    }

    /// <summary>A remote click aimed at a MyRemote window is dropped (nothing is actually clicked).</summary>
    [Fact]
    public void InputGuard_BlocksClicksOnMyRemoteWindows()
    {
        using var node = new TestNode("Host");
        node.Sessions.StartSession(new RemoteSession("s", "1", "2", "p", "ip", true, TransportMode.LanDirect,
            SessionPermissions.AllControl, DateTimeOffset.UtcNow, "tok"));
        var injector = new MyRemote.Input.Win32InputInjector(node.Sessions, node.Security);
        string? blocked = null;
        injector.InputBlocked += name => blocked = name;
        bool injected = true;

        var error = RunSta(() =>
        {
            var w = new Window { Width = 300, Height = 200, Left = 200, Top = 200, Topmost = true, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
            w.Show();
            w.UpdateLayout();
            var source = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(w)!;
            var center = w.PointToScreen(new Point(150, 100));
            injected = injector.TryInject(new MyRemote.Input.RemoteInputEvent(MyRemote.Input.InputEventType.MouseDown, 0, 0,
                MyRemote.Input.RemoteMouseButton.Left, MonitorLeft: (int)center.X, MonitorTop: (int)center.Y, MonitorWidth: 1, MonitorHeight: 1), "tok");
            w.Close();
        });

        Assert.Null(error);
        Assert.False(injected);
        Assert.Equal("MyRemote", blocked);
    }

    [Fact]
    public void HostSessionWindow_RequestThenSessionPhases_WorkWithoutError()
    {
        HostDecision? decision = null;
        var error = RunSta(() =>
        {
            var req = new SessionRequest("r", "123-456-789", "Tech", "Internet", SessionPermissions.AllControl,
                DateTimeOffset.UtcNow, "n", "AAAA-BBBB-CCCC-DDDD-EEEE", false);
            var w = new HostSessionWindow(req, new AppSettings(), TimeSpan.FromSeconds(60));
            w.ApplyPermissions(SessionPermissions.ViewScreen | SessionPermissions.ClipboardShare);
            w.ShowPermissionRequest(SessionPermissions.FileTransfer);
            w.AddRemoteChat("Tech", "hello");
            w.CloseAsExpired();
            decision = w.Decision.IsCompleted ? w.Decision.Result : null;
        });
        Assert.Null(error);
        Assert.NotNull(decision);
        Assert.False(decision!.Accepted);
        Assert.True(decision.Expired);
    }

    [Fact]
    public void HostSessionWindow_Describe_NamesPermissionsPlainly()
    {
        Assert.Equal("mouse & keyboard, clipboard", HostSessionWindow.Describe(SessionPermissions.MouseInput | SessionPermissions.KeyboardInput | SessionPermissions.ClipboardShare));
        Assert.Equal("nothing", HostSessionWindow.Describe(SessionPermissions.ViewScreen));
    }
}
