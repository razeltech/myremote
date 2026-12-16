using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyRemote.Core.Models;
using MyRemote.Desktop;
using MyRemote.Desktop.Services;
using MyRemote.FileTransfer;
using MyRemote.Network;
using MyRemote.Network.Protocol;
using MyRemote.ScreenCapture;
using Xunit.Abstractions;

namespace MyRemote.Tests;

/// <summary>A lost connection continues by itself; an ended session never does.</summary>
public class ReconnectTests(ITestOutputHelper output)
{
    private static readonly DateTime Now = new(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);
    private const SessionPermissions Accepted = SessionPermissions.ViewScreen | SessionPermissions.SessionChat;

    private static RemoteSession Lost(string device = "A") => new("s", "H", device, device, "ip", true, TransportMode.LanDirect, Accepted, Now, "t");

    private static SessionRequest Request(string device = "A", bool resume = true, SessionPermissions wanted = SessionPermissions.AllControl) =>
        new("r", device, device, "ip", wanted, Now, "n", IsResume: resume);

    // ───────────── Who may continue without a click ─────────────

    [Fact]
    public void NothingLost_NobodyContinues()
    {
        var r = new SessionResume();
        Assert.Equal(ResumeAnswer.RefuseResume, r.Decide(Request(), Now).Answer);
        Assert.Equal(ResumeAnswer.Ask, r.Decide(Request(resume: false), Now).Answer);
    }

    [Fact]
    public void SameDevice_Continues_WithAtMostTheOldPermissions()
    {
        var r = new SessionResume();
        r.Open(Lost(), Now);
        Assert.Equal((ResumeAnswer.Continue, Accepted), r.Decide(Request(), Now.AddSeconds(90)));
        Assert.Equal((ResumeAnswer.Continue, SessionPermissions.ViewScreen), r.Decide(Request(wanted: SessionPermissions.ViewScreen), Now.AddSeconds(91)));
        Assert.True(r.OnSessionStarted("A"));
        Assert.Equal(ResumeAnswer.RefuseResume, r.Decide(Request(), Now.AddSeconds(92)).Answer); // used up
    }

    [Fact]
    public void OtherDevice_IsRefused_AndDoesNotStopTheWaiting()
    {
        var r = new SessionResume();
        r.Open(Lost(), Now);
        Assert.Equal(ResumeAnswer.RefuseResume, r.Decide(Request("B"), Now).Answer);
        Assert.Equal(ResumeAnswer.RefuseBusy, r.Decide(Request("B", resume: false), Now).Answer);
        Assert.Equal(ResumeAnswer.Continue, r.Decide(Request(), Now).Answer);
    }

    [Fact]
    public void AfterTwoMinutes_OrWhenTheUserEndsIt_ItIsOver()
    {
        var r = new SessionResume();
        r.Open(Lost(), Now);
        Assert.Equal(ResumeAnswer.RefuseResume, r.Decide(Request(), Now + SessionResume.Window).Answer);
        r.Open(Lost(), Now);
        Assert.True(r.Close());
        Assert.Equal(ResumeAnswer.RefuseResume, r.Decide(Request(), Now).Answer);
    }

    [Fact]
    public void EndedWhileComingBack_TheSessionDoesNotStart()
    {
        var r = new SessionResume();
        r.Open(Lost(), Now);
        Assert.Equal(ResumeAnswer.Continue, r.Decide(Request(), Now).Answer);
        r.Close();
        Assert.False(r.OnSessionStarted("A"));

        // …and a request that the user accepts afterwards is not affected by it.
        r.Open(Lost(), Now);
        r.Decide(Request(), Now);
        r.Close();
        Assert.Equal(ResumeAnswer.Ask, r.Decide(Request("B", resume: false), Now).Answer);
        Assert.True(r.OnSessionStarted("B"));
    }

    [Fact]
    public void ManualRequest_OfTheSameDevice_AsksAgain()
    {
        var r = new SessionResume();
        r.Open(Lost(), Now);
        Assert.Equal(ResumeAnswer.Ask, r.Decide(Request(resume: false), Now).Answer);
        Assert.Equal(ResumeAnswer.RefuseResume, r.Decide(Request(), Now).Answer);
    }

    [Fact]
    public void HostPanel_ShowsTheWaiting_AndCanEndIt()
    {
        var problem = UiSmokeTests.RunStaPublic(() =>
        {
            var w = new HostSessionWindow(Request("482-910-334", false) with { RequesterDisplayName = "Front-Desk" }, new AppSettings(), TimeSpan.FromSeconds(60))
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000, ShowActivated = false
            };
            int ended = 0;
            w.EndRequested += () => ended++;
            w.Show();
            var session = Lost("482-910-334");
            w.SetConnected(session);
            var status = (TextBlock)w.FindName("StatusText");
            var detail = (TextBlock)w.FindName("CountdownText");
            var tile = (UIElement)w.FindName("ControlTile");

            w.SetWaiting(DateTime.UtcNow.AddMinutes(2));
            w.EndIfNeverConnected("must not end a session that had started");
            Assert.Equal("Connection lost", status.Text);
            Assert.Contains("can continue for", detail.Text);
            Assert.False(tile.IsEnabled);
            var end = ((Panel)w.FindName("SessionButtons")).Children.OfType<Button>().Single(b => Grid.GetColumn(b) == 2);
            Assert.True(end.IsVisible && end.IsEnabled);
            end.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(1, ended);
            LiveSessionTests.PumpUntil(() => false, 1);
            LiveSessionTests.Render(w, "host-waiting.png");

            w.SetConnected(session);
            Assert.StartsWith("Connected", status.Text);
            Assert.Equal("", detail.Text);
            Assert.True(tile.IsEnabled);

            w.SetWaiting(DateTime.UtcNow);
            w.EndWaiting("The other PC did not come back.");
            Assert.Equal("Session ended", status.Text);
            w.Close();
        });
        Assert.Null(problem);
    }

    // ───────────── Two complete PCs ─────────────

    /// <summary>A network cable between the two PCs that can be pulled and plugged in again.</summary>
    private sealed class Cable : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _open = [];
        private readonly int _target;
        private bool _pulled;

        public Cable(int target)
        {
            _target = target;
            _listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var a = await _listener.AcceptTcpClientAsync();
                    var b = new TcpClient();
                    lock (_open)
                    {
                        if (_pulled) { a.Dispose(); continue; }
                        _open.Add(a);
                        _open.Add(b);
                    }
                    await b.ConnectAsync(IPAddress.Loopback, _target);
                    _ = CopyAsync(a, b);
                    _ = CopyAsync(b, a);
                }
            }
            catch (Exception) { /* test is over */ }
        }

        private static async Task CopyAsync(TcpClient from, TcpClient to)
        {
            try { await from.GetStream().CopyToAsync(to.GetStream()); } catch (Exception) { /* pulled */ }
            from.Dispose();
            to.Dispose();
        }

        public void Pull()
        {
            lock (_open)
            {
                _pulled = true;
                foreach (var c in _open) c.Dispose();
                _open.Clear();
            }
        }

        public void PlugIn() { lock (_open) _pulled = false; }
        public void Dispose() { Pull(); _listener.Stop(); }
    }

    private sealed class Pc : IDisposable
    {
        public readonly TestNode Node;
        public readonly RemotePeerTransport Lan;
        public readonly WebRtcPeerTransport Internet;
        public readonly RemoteSessionCoordinator Coordinator;
        public readonly FileTransferService Files;
        /// <summary>The second half: sessions this PC starts itself.</summary>
        public readonly Pc? Out;
        public readonly Func<SessionRequest, CancellationToken, Task<SessionApprovalResult>> RealApproval;
        /// <summary>How often the user was asked.</summary>
        public int Asked;

        public Pc(string name, bool bothDirections = false, TestNode? sameIdentityAs = null)
        {
            Node = sameIdentityAs is null ? new TestNode(name) : new TestNode(name, sameIdentityAs);
            Lan = Node.CreateLan();
            Internet = Node.CreateInternet();
            Files = new FileTransferService(Node.Sessions);
            Coordinator = new RemoteSessionCoordinator(new LanDiscoveryService(NullLogger<LanDiscoveryService>.Instance), Lan, Internet,
                new Win32ScreenCaptureService(), new LiveSessionTests.InputRecorder(), Files, Node.Security, Node.Sessions,
                new LiveSessionTests.NoHistory(), NullLogger<RemoteSessionCoordinator>.Instance) { TestWithoutPanel = true };
            var real = RealApproval = Lan.IncomingApprovalHandler!;
            Lan.IncomingApprovalHandler = Internet.IncomingApprovalHandler = (request, ct) =>
            {
                if (request.IsResume) return real(request, ct);
                Interlocked.Increment(ref Asked); // stands in for the user's click on Accept
                return Task.FromResult(new SessionApprovalResult(true, SessionPermissions.AllControl & ~SessionPermissions.FileTransfer,
                    Node.Security.GenerateSessionToken(), null));
            };
            if (bothDirections)
            {
                Out = new Pc(name, sameIdentityAs: Node);
                Coordinator.UseForOutgoing(Out.Coordinator);
            }
        }

        public RemoteSession? OutSession => Out!.Session;
        public RemoteSession? Session => Node.Sessions.CurrentSession;

        public void Dispose()
        {
            Out?.Dispose();
            Coordinator.Dispose();
            Lan.Dispose();
            Internet.Dispose();
            Node.Dispose();
        }
    }

    private static async Task<bool> Until(Func<bool> done, double seconds = 10)
    {
        for (int i = 0; i < seconds * 20 && !done(); i++) await Task.Delay(50);
        return done();
    }

    private static Task AnnounceResume(IPeerTransport t) =>
        t.SendTokenJsonAsync(WireMessageType.QualitySettings, new QualityPayload(10, 40, 0.5, PeerFeature.All));

    private static async Task ConnectLanAsync(Pc host, Pc ctrl, Cable cable)
    {
        ctrl.Coordinator.TestPrepare(ctrl.Node.Identity, (host.Node.Identity.DeviceId, "127.0.0.1", cable.Port));
        var r = await ctrl.Lan.ConnectAsync(ctrl.Node.Identity, "C", "127.0.0.1", cable.Port, SessionPermissions.AllControl);
        Assert.True(r.Approved, r.Reason);
    }

    private static async Task AnnounceAndWaitAsync(IPeerTransport ctrl)
    {
        var answered = new TaskCompletionSource();
        ctrl.PeerFeaturesReceived += (_, f) => { if (f.HasFlag(PeerFeature.Resume)) answered.TrySetResult(); };
        await AnnounceResume(ctrl);
        await answered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Lan_EndedOnTheHostWhileWaiting_IsNotContinued()
    {
        using var host = new Pc("H");
        using var ctrl = new Pc("C");
        int port = TestNode.FreeTcpPort();
        host.Lan.StartListening(host.Node.Identity, port);
        using var cable = new Cable(port);
        await ConnectLanAsync(host, ctrl, cable);
        await AnnounceAndWaitAsync(ctrl.Lan);

        cable.Pull();
        Assert.True(await Until(() => host.Session is null && ctrl.Session is null));
        Assert.True(host.Lan.ConnectionLost && ctrl.Lan.ConnectionLost);
        await host.Coordinator.DisconnectAsync("Ended by the user of the remote PC");
        cable.PlugIn();

        var result = await ctrl.Coordinator.ReconnectAsync(host.Node.Identity.DeviceId, CancellationToken.None);
        Assert.Null(result.Transport);
        Assert.Equal("The session was ended on the remote PC.", result.Error);
        Assert.Null(host.Session);
        Assert.Equal(1, host.Asked);
    }

    [Fact]
    public async Task Lan_HostThatEndsTheSession_IsNotALoss()
    {
        using var host = new Pc("H");
        using var ctrl = new Pc("C");
        int port = TestNode.FreeTcpPort();
        host.Lan.StartListening(host.Node.Identity, port);
        using var cable = new Cable(port);
        await ConnectLanAsync(host, ctrl, cable);
        string? reason = null;
        ctrl.Lan.SessionDisconnected += (_, r) => reason = r;

        await host.Coordinator.DisconnectAsync("Ended by the user of the remote PC");
        Assert.True(await Until(() => reason is not null));
        Assert.False(ctrl.Lan.ConnectionLost);
        Assert.Equal("Ended by the user of the remote PC", reason);
    }

    [Fact]
    public async Task Lan_OldConnection_CannotEndTheNextSession()
    {
        using var host = new Pc("H");
        using var ctrl = new Pc("C");
        int port = TestNode.FreeTcpPort();
        host.Lan.StartListening(host.Node.Identity, port);
        using var cable = new Cable(port);
        for (int i = 0; i < 3; i++)
        {
            await ConnectLanAsync(host, ctrl, cable);
            var id = host.Session!.SessionId;
            await Task.Delay(400);
            Assert.Equal(id, host.Session?.SessionId);
            Assert.NotNull(ctrl.Session);
            await ctrl.Lan.DisconnectAsync();
            Assert.True(await Until(() => host.Session is null));
        }
    }

    [Fact]
    public void Viewer_StaysOpen_AndContinues_WithThePermissionsFromBefore()
    {
        using var host = new Pc("H");
        using var ctrl = new Pc("C");
        int port = TestNode.FreeTcpPort();
        host.Lan.StartListening(host.Node.Identity, port);
        using var cable = new Cable(port);
        bool hasScreen = new Win32ScreenCaptureService().GetMonitors().FirstOrDefault() is { } m && new ScreenGrabber().Grab(m, 1, new RawFrame());

        var problem = UiSmokeTests.RunStaPublic(() =>
        {
            Assert.True(Task.Run(() => ConnectLanAsync(host, ctrl, cable)).Wait(15_000));
            var w = new SessionViewerWindow(ctrl.Lan, ctrl.Node.Sessions, ctrl.Files, "Design-Studio", "Local network",
                new AppSettings { DefaultViewQuality = 0 }, null, ctrl.Coordinator)
            {
                Width = 1000, Height = 640, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = -4000, ShowActivated = false
            };
            w.Show();
            var bar = (FrameworkElement)w.FindName("ReconnectBar");
            var image = (Image)w.FindName("RemoteScreenImage");
            var screens = (FrameworkElement)w.FindName("MonitorBtn");
            if (hasScreen)
            {
                Assert.True(LiveSessionTests.PumpUntil(() => image.Source is WriteableBitmap));
                Assert.Contains("screen", screens.ToolTip?.ToString());
            }
            LiveSessionTests.PumpUntil(() => false, 1); // features are exchanged
            Task.Run(() => host.Coordinator.RevokeInputAsync()).Wait(5000);
            Assert.True(LiveSessionTests.PumpUntil(() => !ctrl.Node.Sessions.HasPermission(SessionPermissions.MouseInput)));
            var before = host.Session!;

            cable.Pull();
            Assert.True(LiveSessionTests.PumpUntil(() => bar.Visibility == Visibility.Visible), "no reconnect notice");
            LiveSessionTests.Render(w, "viewer-reconnecting.png");
            LiveSessionTests.PumpUntil(() => false, 2); // the first attempts fail
            Assert.True(w.IsVisible);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            cable.PlugIn();
            Assert.True(LiveSessionTests.PumpUntil(() => bar.Visibility == Visibility.Collapsed, 25), "did not reconnect");
            output.WriteLine($"Connected again {watch.Elapsed.TotalSeconds:0.0} s after the network came back");

            Assert.True(w.IsVisible);
            Assert.Equal(1, host.Asked);
            Assert.NotEqual(before.SessionId, host.Session!.SessionId);
            Assert.NotEqual(before.SessionToken, host.Session.SessionToken);
            Assert.Equal(before.GrantedPermissions, host.Session.GrantedPermissions); // control stays taken away
            Assert.Equal(Visibility.Visible, ((FrameworkElement)w.FindName("ControlPausedBar")).Visibility);
            if (hasScreen)
            {
                int tiles = 0;
                ctrl.Lan.ScreenTilesReceived += (_, _) => Interlocked.Increment(ref tiles);
                Task.Run(() => AnnounceResume(ctrl.Lan)).Wait(5000);
                Assert.True(LiveSessionTests.PumpUntil(() => tiles > 0), "no picture after reconnecting");
            }
            w.Close();
            Assert.True(LiveSessionTests.PumpUntil(() => host.Session is null, 5));
            Assert.False(host.Lan.ConnectionLost); // closing the window is an end, not a loss
        });
        Assert.Null(problem);
    }

    private static async Task ConnectInternetAsync(PathOrderingTests.SimulatedInternet net, Pc host, Pc ctrl)
    {
        var settings = new AppSettings { EnableReverseConnections = false, CustomSignalingUrl = net.SignalingUrl };
        foreach (var pc in new[] { host, ctrl })
        {
            pc.Internet.TestStunOnly = net.StunServer;
            pc.Internet.OpenerTargetAllowed = IPAddress.IsLoopback;
            pc.Internet.StartSignaling(pc.Node.Identity, settings);
            pc.Coordinator.TestPrepare(pc.Node.Identity, null);
        }
        Assert.True(await Until(() => host.Internet.IsSignalingConnected && ctrl.Internet.IsSignalingConnected), "signaling not connected");
        var r = await ctrl.Internet.ConnectAsync(ctrl.Node.Identity, "C", host.Node.Identity.DeviceId, SessionPermissions.AllControl);
        Assert.True(r.Approved, r.Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Internet_EndOnPurpose_ArrivesWithItsReason(bool hostEnds)
    {
        using var net = new PathOrderingTests.SimulatedInternet();
        using var host = new Pc("H");
        using var ctrl = new Pc("C");
        await ConnectInternetAsync(net, host, ctrl);
        var (ending, other) = hostEnds ? (host, ctrl) : (ctrl, host);
        string? reason = null;
        other.Internet.SessionDisconnected += (_, r) => reason = r;

        await ending.Internet.DisconnectAsync("Ended on purpose");
        Assert.True(await Until(() => reason is not null));
        Assert.Equal("Ended on purpose", reason);
        Assert.False(other.Internet.ConnectionLost);
    }

    // ───────────── Helping one PC while being helped ─────────────

    private static void JoinInternet(PathOrderingTests.SimulatedInternet net, params Pc[] pcs)
    {
        foreach (var pc in pcs)
        {
            foreach (var t in new[] { pc.Internet, pc.Out?.Internet })
            {
                if (t is null) continue;
                t.TestStunOnly = net.StunServer;
                t.OpenerTargetAllowed = IPAddress.IsLoopback;
            }
            pc.Internet.StartSignaling(pc.Node.Identity, new AppSettings { EnableReverseConnections = false, CustomSignalingUrl = net.SignalingUrl });
        }
    }

    [Fact]
    public async Task Internet_HelpingOnePc_WhileAnotherConnectsHere()
    {
        using var net = new PathOrderingTests.SimulatedInternet();
        using var me = new Pc("Me", bothDirections: true);
        using var client = new Pc("Client", bothDirections: true);
        using var friend = new Pc("Friend", bothDirections: true);
        JoinInternet(net, me, client, friend);
        Assert.True(await Until(() => me.Internet.IsSignalingConnected && client.Internet.IsSignalingConnected && friend.Internet.IsSignalingConnected));
        Assert.True(me.Out!.Internet.IsSignalingConnected);

        var toClient = await me.Out.Internet.ConnectAsync(me.Node.Identity, "Me", client.Node.Identity.DeviceId, SessionPermissions.AllControl);
        Assert.True(toClient.Approved, toClient.Reason);
        var toMe = await friend.Out!.Internet.ConnectAsync(friend.Node.Identity, "Friend", me.Node.Identity.DeviceId, SessionPermissions.AllControl);
        Assert.True(toMe.Approved, toMe.Reason);

        Assert.Equal(client.Node.Identity.DeviceId, me.OutSession!.RemoteDeviceId);
        Assert.Equal(friend.Node.Identity.DeviceId, me.Session!.RemoteDeviceId);
        Assert.NotEqual(me.Session.SessionToken, me.OutSession.SessionToken);

        // Taking control away from the friend changes nothing for the client's session.
        await me.Coordinator.RevokeInputAsync();
        Assert.False(me.Node.Sessions.HasPermission(SessionPermissions.MouseInput));
        Assert.True(me.Out.Node.Sessions.HasPermission(SessionPermissions.MouseInput));

        // Ctrl+Alt+F12: first whoever is on this PC, and only then the own session.
        await me.Coordinator.DisconnectAsync();
        Assert.True(await Until(() => me.Session is null && friend.OutSession is null));
        await Task.Delay(500);
        Assert.NotNull(me.OutSession);
        Assert.NotNull(client.Session);
        await me.Coordinator.DisconnectAsync();
        Assert.True(await Until(() => me.OutSession is null && client.Session is null));
    }

    [Fact]
    public async Task ThePcBeingHelpedFromHere_CannotConnectBackMeanwhile()
    {
        using var me = new Pc("Me", bothDirections: true);
        using var client = new Pc("Client", bothDirections: true);
        int myPort = TestNode.FreeTcpPort(), clientPort = TestNode.FreeTcpPort();
        var clientId = client.Node.Identity.DeviceId;
        me.Lan.IncomingApprovalHandler = me.RealApproval;
        me.Lan.StartListening(me.Node.Identity, myPort);
        client.Lan.StartListening(client.Node.Identity, clientPort);
        Assert.True((await me.Out!.Lan.ConnectAsync(me.Node.Identity, "Me", "127.0.0.1", clientPort, SessionPermissions.AllControl)).Approved);

        var back = await client.Out!.Lan.ConnectAsync(client.Node.Identity, "Client", "127.0.0.1", myPort, SessionPermissions.AllControl);
        Assert.False(back.Approved);
        Assert.Equal("The remote PC is connected to this PC right now.", back.Reason);
        // The client's own program does not even try.
        back = await client.Coordinator.ConnectToPeerAsync(client.Node.Identity, "Client", "127.0.0.1", myPort, "Me", me.Node.Identity.DeviceId);
        Assert.False(back.Approved);
        Assert.Contains("End that session first", back.Reason);
        Assert.Equal(clientId, me.OutSession?.RemoteDeviceId);
    }

    [Fact]
    public void WindowOfAnotherPc_IsLeftOutOfThePicture_WhileSomebodyIsConnected()
    {
        using var host = new TestNode("H");
        using var ctrl = new TestNode("C");
        using var hostLan = host.CreateLan();
        using var ctrlLan = ctrl.CreateLan();
        var problem = UiSmokeTests.RunStaPublic(() =>
        {
            var w = new SessionViewerWindow(ctrlLan, ctrl.Sessions, new FileTransferService(ctrl.Sessions), "X")
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = -4000, ShowActivated = false
            };
            w.Show();
            var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            uint Affinity() { Assert.True(GetWindowDisplayAffinity(hwnd, out var a)); return a; }
            Assert.Equal(0u, Affinity());
            SessionViewerWindow.HideFromCapture(true);
            Assert.NotEqual(0u, Affinity());
            if (Environment.GetEnvironmentVariable("MYREMOTE_CAPTURE_CHECK") == "1") // shows a window for a moment
            {
                using var grabber = new ScreenGrabber();
                var frame = new RawFrame();
                var monitor = new Win32ScreenCaptureService().GetMonitors()[0];
                w.Content = new Border { Background = System.Windows.Media.Brushes.Magenta };
                (w.Left, w.Top, w.Topmost) = (200, 200, true);
                double Magenta()
                {
                    LiveSessionTests.PumpUntil(() => false, 1);
                    Assert.True(grabber.Grab(monitor, 1, frame));
                    int n = 0;
                    for (int i = 0; i < frame.Pixels.Length; i += 4) if (frame.Pixels[i] == 255 && frame.Pixels[i + 1] == 0 && frame.Pixels[i + 2] == 255) n++;
                    return n * 4.0 / frame.Pixels.Length;
                }
                double hidden = Magenta();
                SessionViewerWindow.HideFromCapture(false);
                double shown = Magenta();
                output.WriteLine($"window visible in the picture: while hidden {hidden:P2}, otherwise {shown:P2}");
                Assert.True(hidden < 0.0001 && shown > 0.05);
            }
            SessionViewerWindow.HideFromCapture(false);
            Assert.True(LiveSessionTests.PumpUntil(() => Affinity() == 0));
            w.Close();
        });
        Assert.Null(problem);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

    /// <summary>Like changing from Wi-Fi to a hotspot: the old path goes silent without any message.</summary>
    [Fact]
    public async Task Internet_SilentPath_IsNoticed_AndTheSessionContinues()
    {
        using var net = new PathOrderingTests.SimulatedInternet();
        using var host = new Pc("H");
        using var ctrl = new Pc("C");
        await ConnectInternetAsync(net, host, ctrl);
        await AnnounceAndWaitAsync(ctrl.Internet);
        var before = host.Session!;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        net.CutExistingPaths();
        Assert.True(await Until(() => ctrl.Session is null, 40), "loss not noticed");
        Assert.True(ctrl.Internet.ConnectionLost);
        output.WriteLine($"Loss noticed after {watch.Elapsed.TotalSeconds:0.0} s");

        ctrl.Internet.ReconnectSignalingNow(); // what the app does when Windows reports another network
        var result = await ctrl.Coordinator.ReconnectAsync(host.Node.Identity.DeviceId, CancellationToken.None);
        output.WriteLine($"Connected again after {watch.Elapsed.TotalSeconds:0.0} s; {result.Error}");
        Assert.NotNull(result.Transport);
        Assert.Equal(1, host.Asked);
        Assert.Equal(before.GrantedPermissions, host.Session!.GrantedPermissions);
        Assert.NotEqual(before.SessionToken, host.Session.SessionToken);
    }
}
