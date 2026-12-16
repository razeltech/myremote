using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.Desktop;
using MyRemote.Desktop.Services;
using MyRemote.FileTransfer;
using MyRemote.Input;
using MyRemote.Network;
using MyRemote.Network.Protocol;
using MyRemote.ScreenCapture;

namespace MyRemote.Tests;

/// <summary>
/// The real host side (screen capture, streaming, permissions) connected to the real viewer window.
/// Remote input goes to a recorder, so the tests never move the mouse of the PC they run on.
/// </summary>
public class LiveSessionTests(Xunit.Abstractions.ITestOutputHelper output)
{
    internal sealed class InputRecorder : IInputInjector
    {
        public ConcurrentQueue<RemoteInputEvent> Events { get; } = new();
        public int Released;
        public bool TryInject(RemoteInputEvent e, string? token) { Events.Enqueue(e); return true; }
        public void ReleaseAll() => Interlocked.Increment(ref Released);
        public (int X, int Y)? LastInjectedPosition => null;
        public bool ProtectSystemTools { get; set; }
        public event Action<string>? InputBlocked { add { } remove { } }
    }

    internal sealed class NoHistory : ISessionHistoryRepository
    {
        public Task<IReadOnlyList<SessionHistoryEntry>> GetRecentAsync(int limit, CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionHistoryEntry>>([]);
        public Task<long> RecordStartAsync(SessionHistoryEntry entry, CancellationToken ct) => Task.FromResult(1L);
        public Task RecordEndAsync(long id, DateTimeOffset endedAtUtc, string outcome, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteDeviceAsync(string remoteDeviceId, CancellationToken ct) => Task.CompletedTask;
    }

    internal static bool PumpUntil(Func<bool> done, int seconds = 10)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            if (DateTime.UtcNow > end) return false;
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
        return true;
    }

    [Fact]
    public void RealScreen_ReachesTheViewer_AndInputArrives()
    {
        var monitor = new Win32ScreenCaptureService().GetMonitors().FirstOrDefault();
        using var grabber = new ScreenGrabber();
        var real = new RawFrame();
        if (monitor is null || !grabber.Grab(monitor, 1, real)) { output.WriteLine("Skipped: no desktop (locked or build server)"); return; }

        using var hostNode = new TestNode("H");
        using var ctrlNode = new TestNode("C");
        var input = new InputRecorder();
        var hostLan = hostNode.CreateLan();
        using var host = new RemoteSessionCoordinator(new LanDiscoveryService(NullLogger<LanDiscoveryService>.Instance), hostLan, hostNode.CreateInternet(),
            new Win32ScreenCaptureService(), input, new FileTransferService(hostNode.Sessions), hostNode.Security, hostNode.Sessions, new NoHistory(),
            NullLogger<RemoteSessionCoordinator>.Instance);
        hostLan.IncomingApprovalHandler = (_, _) => Task.FromResult(new SessionApprovalResult(true,
            SessionPermissions.AllControl & ~SessionPermissions.FileTransfer, hostNode.Security.GenerateSessionToken(), null));
        int port = TestNode.FreeTcpPort();
        hostLan.StartListening(hostNode.Identity, port);
        using var ctrl = ctrlNode.CreateLan();

        var problem = UiSmokeTests.RunStaPublic(() =>
        {
            var connect = Task.Run(() => ctrl.ConnectAsync(ctrlNode.Identity, "C", "127.0.0.1", port, SessionPermissions.AllControl));
            Assert.True(connect.Wait(15_000) && connect.Result.Approved);
            var paste = new FilePasteService(new FileTransferService(ctrlNode.Sessions), ctrlNode.Sessions, ctrlNode.Security, NullLogger.Instance);
            paste.Attach(ctrl);
            int tiles = 0;
            ctrl.ScreenTilesReceived += (_, _) => Interlocked.Increment(ref tiles);
            var w = new SessionViewerWindow(ctrl, ctrlNode.Sessions, new FileTransferService(ctrlNode.Sessions), "Design-Studio", "Local network",
                new AppSettings { DefaultViewQuality = 0 }, paste)
            {
                Width = 1280, Height = 800, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = -4000, ShowActivated = false
            };
            try
            {
                w.Show();
                var image = (Image)w.FindName("RemoteScreenImage");
                Assert.True(PumpUntil(() => image.Source is WriteableBitmap), "no changed-parts picture arrived");
                var shown = (WriteableBitmap)image.Source;
                Assert.Equal((monitor.Width, monitor.Height), (shown.PixelWidth, shown.PixelHeight));

                // The picture in the viewer is the screen (something may be moving on it, hence the tolerance and retries).
                var pixels = new byte[real.Pixels.Length];
                double difference = 255, unavoidable = 0;
                Assert.True(PumpUntil(() =>
                {
                    if (!grabber.Grab(monitor, 1, real)) return false;
                    shown.CopyPixels(pixels, monitor.Width * 4, 0);
                    difference = Difference(pixels, real.Pixels);
                    unavoidable = Difference(AsJpeg(real.Pixels, monitor.Width, monitor.Height, 85), real.Pixels); // depends on what is on the screen
                    return difference < unavoidable + 1;
                }, 15), $"picture differs from the screen by {difference:0.00}, JPEG alone by {unavoidable:0.00}");

                output.WriteLine($"Compared {monitor.Width}x{monitor.Height}: average difference {difference:0.00} of 255 (JPEG alone {unavoidable:0.00}), {tiles} updates");
                // Pointer moves, a press and the release all arrive.
                foreach (var type in new[] { InputEventType.MouseMove, InputEventType.MouseDown, InputEventType.MouseUp })
                    _ = ctrl.SendTokenJsonAsync(WireMessageType.InputCommand, new RemoteInputEvent(type, 0.5, 0.5, RemoteMouseButton.Left));
                Assert.True(PumpUntil(() => input.Events.Count == 3));

                // Taking control away lets go of everything that is still held.
                Task.Run(() => host.RevokeInputAsync()).Wait(5000);
                Assert.True(input.Released > 0);
            }
            finally
            {
                w.Close();
                PumpUntil(() => !ctrl.IsSessionActive, 5);
            }
        });
        Assert.Null(problem);
    }

    private static double Difference(byte[] a, byte[] b)
    {
        double sum = 0;
        int n = 0;
        for (int i = 0; i < a.Length; i += 4 * 7) { sum += Math.Abs(a[i] - b[i]); n++; }
        return sum / n;
    }

    private static byte[] AsJpeg(byte[] bgra, int width, int height, int quality)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, bgra, width * 4)));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        ms.Position = 0;
        var decoded = new FormatConvertedBitmap(BitmapFrame.Create(ms), System.Windows.Media.PixelFormats.Bgr32, null, 0);
        var result = new byte[bgra.Length];
        decoded.CopyPixels(result, width * 4, 0);
        return result;
    }

    [Fact]
    public void ViewerBar_OffersFilesCopiedOnTheRemotePc()
    {
        using var hostNode = new TestNode("H");
        using var ctrlNode = new TestNode("C");
        using var host = hostNode.CreateLan();
        using var ctrl = ctrlNode.CreateLan();
        host.IncomingApprovalHandler = (_, _) => Task.FromResult(new SessionApprovalResult(true, SessionPermissions.AllControl, hostNode.Security.GenerateSessionToken(), null));
        int port = TestNode.FreeTcpPort();
        host.StartListening(hostNode.Identity, port);

        var problem = UiSmokeTests.RunStaPublic(() =>
        {
            var connect = Task.Run(() => ctrl.ConnectAsync(ctrlNode.Identity, "C", "127.0.0.1", port, SessionPermissions.AllControl));
            Assert.True(connect.Wait(15_000) && connect.Result.Approved);
            var files = new FileTransferService(ctrlNode.Sessions);
            var w = new SessionViewerWindow(ctrl, ctrlNode.Sessions, files, "Design-Studio", "Direct", null,
                new FilePasteService(files, ctrlNode.Sessions, ctrlNode.Security, NullLogger.Instance))
            {
                Width = 1000, Height = 600, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = -4000, ShowActivated = false
            };
            w.Show();
            var bar = (FrameworkElement)w.FindName("TransferBar");
            Assert.Equal(Visibility.Collapsed, bar.Visibility);
            Task.Run(() => host.SendTokenJsonAsync(WireMessageType.CopiedFiles, new CopiedFilesPayload(["invoice.xlsx", "src"], 5))).Wait(5000);
            Assert.True(PumpUntil(() => bar.Visibility == Visibility.Visible));
            Assert.Equal("Copied on the remote PC: invoice.xlsx, src and 3 more", ((TextBlock)w.FindName("TransferText")).Text);
            Render(w, "viewer-copied-files.png");
            Task.Run(() => host.SendTokenJsonAsync(WireMessageType.CopiedFiles, new CopiedFilesPayload([], 0))).Wait(5000); // something else was copied
            Assert.True(PumpUntil(() => bar.Visibility == Visibility.Collapsed));
            w.Close();
            PumpUntil(() => !ctrl.IsSessionActive, 5);
        });
        Assert.Null(problem);
    }

    internal static void Render(Window w, string name)
    {
        if (Environment.GetEnvironmentVariable("MYREMOTE_RENDER_DIR") is not { Length: > 0 } dir) return;
        w.UpdateLayout();
        var root = (FrameworkElement)w.Content;
        var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(Path.Combine(dir, name));
        enc.Save(fs);
    }
}
