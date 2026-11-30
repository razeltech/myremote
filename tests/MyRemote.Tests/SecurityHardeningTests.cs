using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MyRemote.Core.Models;
using MyRemote.FileTransfer;
using MyRemote.Network;
using MyRemote.Network.Protocol;
using MyRemote.Network.Reverse;
using MyRemote.ScreenCapture;
using MyRemote.Security;
using MyRemote.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace MyRemote.Tests;

/// <summary>Attack-oriented tests: each one tries to break a security property.</summary>
public class SecurityHardeningTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"myremote-sec-{Guid.NewGuid():N}");

    // ───────────── Identity ─────────────

    [Fact]
    public void DeviceId_IsDerivedFromKey_DeterministicAndFormatted()
    {
        using var a = new TestSigner();
        using var b = new TestSigner();
        var sw = Stopwatch.StartNew();
        var idA = DeviceKeyCrypto.DeriveDeviceId(a.PublicKeySpki);
        sw.Stop();

        Assert.Matches(@"^\d{3}-\d{3}-\d{3}$", idA);
        Assert.Equal(idA, DeviceKeyCrypto.DeriveDeviceId(a.PublicKeySpki));
        Assert.NotEqual(idA, DeviceKeyCrypto.DeriveDeviceId(b.PublicKeySpki));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"ID derivation too slow: {sw.Elapsed}");
        Assert.Matches(@"^[0-9A-F]{4}(-[0-9A-F]{4}){4}$", DeviceKeyCrypto.SecurityCode(a.PublicKeySpki));
    }

    [Fact]
    public void Verify_RejectsTamperedDataAndGarbageKeys()
    {
        using var s = new TestSigner();
        var data = "hello"u8.ToArray();
        var sig = s.Sign(data);
        Assert.True(DeviceKeyCrypto.Verify(s.PublicKeySpki, data, sig));
        Assert.False(DeviceKeyCrypto.Verify(s.PublicKeySpki, "hellp"u8, sig));
        Assert.False(DeviceKeyCrypto.Verify(new byte[91], data, sig));
        Assert.False(DeviceKeyCrypto.Verify(s.PublicKeySpki, data, new byte[64]));
        Assert.False(DeviceKeyCrypto.Verify([], data, sig));
    }

    private const string BindingA = "tls:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string BindingB = "tls:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    [Fact]
    public void HostHello_Valid_Verifies()
    {
        using var host = new TestNode("H");
        var hh = SessionHandshake.CreateHostHello(host.Signer, host.Identity.DeviceId, BindingA);
        var (peer, error) = SessionHandshake.VerifyHostHello(hh, BindingA, host.Identity.DeviceId);
        Assert.Null(error);
        Assert.Equal(host.Identity.DeviceId, peer!.DeviceId);
    }

    [Fact]
    public void HostHello_ClaimingSomeoneElsesId_IsRejected()
    {
        using var attacker = new TestNode("Attacker");
        using var victim = new TestNode("Victim");
        // Attacker signs correctly with its own key but claims the victim's Device ID.
        var hh = SessionHandshake.CreateHostHello(attacker.Signer, victim.Identity.DeviceId, BindingA);
        var (peer, error) = SessionHandshake.VerifyHostHello(hh, BindingA, victim.Identity.DeviceId);
        Assert.Null(peer);
        Assert.Contains("forged", error);
    }

    [Fact]
    public void HostHello_FromDifferentDeviceThanDialed_IsRejected()
    {
        using var other = new TestNode("Other");
        using var dialed = new TestNode("Dialed");
        var hh = SessionHandshake.CreateHostHello(other.Signer, other.Identity.DeviceId, BindingA);
        var (peer, error) = SessionHandshake.VerifyHostHello(hh, BindingA, dialed.Identity.DeviceId);
        Assert.Null(peer);
        Assert.Contains("different device", error);
    }

    [Fact]
    public void HostHello_RelayedThroughManInTheMiddle_IsRejected()
    {
        using var host = new TestNode("H");
        // Real host signed its channel (A); the MITM forwards it onto its own channel to the victim (B).
        var hh = SessionHandshake.CreateHostHello(host.Signer, host.Identity.DeviceId, BindingA);
        var (peer, error) = SessionHandshake.VerifyHostHello(hh, BindingB, host.Identity.DeviceId);
        Assert.Null(peer);
        Assert.Contains("man-in-the-middle", error);
    }

    [Fact]
    public void Hello_TamperedPermissionsNameNonceOrChannel_AreRejected()
    {
        using var host = new TestNode("H");
        using var ctrl = new TestNode("C");
        var hh = SessionHandshake.CreateHostHello(host.Signer, host.Identity.DeviceId, BindingA);
        var hello = SessionHandshake.CreateHello(ctrl.Signer, ctrl.Identity.DeviceId, "Tech", SessionPermissions.ViewScreen, BindingA, hh);

        Assert.NotNull(SessionHandshake.VerifyHello(hello, BindingA, hh.HostNonce, host.Identity.DeviceId).Peer);

        // MITM tries to escalate permissions, rename the requester, replay to another nonce, or relay to another channel.
        Assert.Null(SessionHandshake.VerifyHello(hello with { RequestedPermissions = SessionPermissions.AllControl }, BindingA, hh.HostNonce, host.Identity.DeviceId).Peer);
        Assert.Null(SessionHandshake.VerifyHello(hello with { DisplayName = "Microsoft Support" }, BindingA, hh.HostNonce, host.Identity.DeviceId).Peer);
        Assert.Null(SessionHandshake.VerifyHello(hello, BindingA, "other-nonce", host.Identity.DeviceId).Peer);
        Assert.Null(SessionHandshake.VerifyHello(hello, BindingB, hh.HostNonce, host.Identity.DeviceId).Peer);
        Assert.Null(SessionHandshake.VerifyHello(hello with { Signature = null }, BindingA, hh.HostNonce, host.Identity.DeviceId).Peer);
    }

    [Fact]
    public void EmptyChannelBinding_IsNeverAccepted()
    {
        using var host = new TestNode("H");
        Assert.False(SessionHandshake.IsUsableBinding(""));
        Assert.False(SessionHandshake.IsUsableBinding("dtls:"));
        Assert.Throws<InvalidOperationException>(() => SessionHandshake.CreateHostHello(host.Signer, host.Identity.DeviceId, ""));
        var hh = SessionHandshake.CreateHostHello(host.Signer, host.Identity.DeviceId, BindingA);
        Assert.Null(SessionHandshake.VerifyHostHello(hh, "", null).Peer);
    }

    [Fact]
    public void DtlsBinding_IsOrderIndependent_AndRequiresBothFingerprints()
    {
        const string offer = "v=0\r\na=fingerprint:sha-256 AA:BB:CC\r\n";
        const string answer = "v=0\r\na=fingerprint:sha-256 11:22:33\r\n";
        var b1 = SessionHandshake.DtlsBinding(offer, answer);
        Assert.Equal(b1, SessionHandshake.DtlsBinding(answer, offer));
        Assert.StartsWith("dtls:", b1);
        Assert.Null(SessionHandshake.DtlsBinding(offer, "v=0\r\n"));
        Assert.NotEqual(b1, SessionHandshake.DtlsBinding(offer, "a=fingerprint:sha-256 99:99:99"));
    }

    // ───────────── LAN end-to-end attacks ─────────────

    [Fact]
    public async Task Lan_HostWithChangedKey_IsBlockedByPin()
    {
        int port = TestNode.FreeTcpPort();
        using var host = new TestNode("H");
        using var ctrl = new TestNode("C");
        using var hostT = host.CreateLan();
        bool dialog = false;
        hostT.IncomingApprovalHandler = (_, _) => { dialog = true; return Task.FromResult(new SessionApprovalResult(true, SessionPermissions.AllControl, "t", null)); };
        hostT.StartListening(host.Identity, port);

        // Controller previously pinned a DIFFERENT key for this Device ID.
        ctrl.Known.Items[host.Identity.DeviceId] = new KnownPeer(host.Identity.DeviceId, Convert.ToBase64String(new byte[91]), "X", "H", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        using var ctrlT = ctrl.CreateLan();
        string? alert = null;
        ctrlT.SecurityAlert += (_, m) => alert = m;

        var res = await ctrlT.ConnectAsync(ctrl.Identity, "C", "127.0.0.1", port, SessionPermissions.AllControl);
        Assert.False(res.Approved);
        Assert.Contains("SECURITY WARNING", res.Reason);
        Assert.NotNull(alert);
        Assert.False(dialog);
    }

    [Fact]
    public async Task Lan_ControllerWithChangedKey_IsRejectedByHostWithoutDialog()
    {
        int port = TestNode.FreeTcpPort();
        using var host = new TestNode("H");
        using var ctrl = new TestNode("C");
        host.Known.Items[ctrl.Identity.DeviceId] = new KnownPeer(ctrl.Identity.DeviceId, Convert.ToBase64String(new byte[91]), "X", "C", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        using var hostT = host.CreateLan();
        bool dialog = false;
        hostT.IncomingApprovalHandler = (_, _) => { dialog = true; return Task.FromResult(new SessionApprovalResult(true, SessionPermissions.AllControl, "t", null)); };
        hostT.StartListening(host.Identity, port);

        using var ctrlT = ctrl.CreateLan();
        var res = await ctrlT.ConnectAsync(ctrl.Identity, "C", "127.0.0.1", port, SessionPermissions.AllControl);
        Assert.False(res.Approved);
        Assert.Contains("SECURITY WARNING", res.Reason);
        Assert.False(dialog);
    }

    [Fact]
    public async Task Lan_DialingExpectedIdButReachingAnotherPc_IsBlocked()
    {
        int port = TestNode.FreeTcpPort();
        using var impostor = new TestNode("Impostor");
        using var real = new TestNode("Real");
        using var ctrl = new TestNode("C");
        using var hostT = impostor.CreateLan();
        hostT.IncomingApprovalHandler = (_, _) => Task.FromResult(new SessionApprovalResult(true, SessionPermissions.AllControl, "t", null));
        hostT.StartListening(impostor.Identity, port);

        using var ctrlT = ctrl.CreateLan();
        var res = await ctrlT.ConnectAsync(ctrl.Identity, "C", "127.0.0.1", port, SessionPermissions.AllControl, expectedDeviceId: real.Identity.DeviceId);
        Assert.False(res.Approved);
        Assert.Contains("different device", res.Reason);
    }

    [Fact]
    public async Task Lan_OversizedPreAuthFrame_IsDroppedWithoutDialog()
    {
        int port = TestNode.FreeTcpPort();
        using var host = new TestNode("H");
        using var hostT = host.CreateLan();
        bool dialog = false;
        hostT.IncomingApprovalHandler = (_, _) => { dialog = true; return Task.FromResult(new SessionApprovalResult(false, SessionPermissions.None, null, "no")); };
        hostT.StartListening(host.Identity, port);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        await using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync("x");
        _ = await WireFraming.ReadFrameAsync(ssl); // HostHello

        // Header announcing a 1 MB "Hello": must be refused before reading it.
        var header = new byte[5];
        header[0] = (byte)WireMessageType.HelloRequest;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), 1024 * 1024);
        await ssl.WriteAsync(header);
        await ssl.FlushAsync();

        var next = await ReadOrNullAsync(ssl);
        Assert.Null(next); // connection closed by host
        Assert.False(dialog);
        for (int i = 0; i < 40 && host.Sessions.State != ConnectionState.Idle; i++) await Task.Delay(25);
        Assert.Equal(ConnectionState.Idle, host.Sessions.State);
    }

    private static async Task<WireFrame?> ReadOrNullAsync(Stream s)
    {
        try { return await WireFraming.ReadFrameAsync(s).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException) { return null; }
    }

    [Fact]
    public async Task Lan_MessagesInWrongDirection_AreIgnored_AndPermissionUpdateNeedsToken()
    {
        int port = TestNode.FreeTcpPort();
        using var host = new TestNode("H");
        using var ctrl = new TestNode("C");
        using var hostT = host.CreateLan();
        hostT.IncomingApprovalHandler = (_, _) => Task.FromResult(new SessionApprovalResult(true, SessionPermissions.AllControl, host.Security.GenerateSessionToken(), null));
        hostT.StartListening(host.Identity, port);
        using var ctrlT = ctrl.CreateLan();

        int hostGotScreen = 0, ctrlGotOffer = 0, hostGotOffer = 0, permUpdates = 0, hostGotWallpaper = 0, ctrlGotWallpaper = 0;
        hostT.WallpaperReceived += (_, _) => Interlocked.Increment(ref hostGotWallpaper);
        ctrlT.WallpaperReceived += (_, _) => Interlocked.Increment(ref ctrlGotWallpaper);
        hostT.ScreenFrameReceived += (_, _) => Interlocked.Increment(ref hostGotScreen);
        hostT.FileOfferPayloadReceived += (_, _) => Interlocked.Increment(ref hostGotOffer);
        ctrlT.FileOfferPayloadReceived += (_, _) => Interlocked.Increment(ref ctrlGotOffer);
        ctrlT.PermissionsUpdated += (_, _) => Interlocked.Increment(ref permUpdates);

        var res = await ctrlT.ConnectAsync(ctrl.Identity, "C", "127.0.0.1", port, SessionPermissions.AllControl);
        Assert.True(res.Approved, res.Reason);
        for (int i = 0; i < 40 && host.Sessions.State != ConnectionState.Connected; i++) await Task.Delay(25);

        await ctrlT.SendRawAsync(WireMessageType.ScreenFrame, new byte[] { 0xFF, 0xD8 });              // controller → host: wrong way
        await hostT.SendTokenJsonAsync(WireMessageType.FileOffer, new FileOfferMetadata("x", "a.exe", 1, new string('0', 64))); // host → controller: wrong way
        await ctrlT.SendTokenJsonAsync(WireMessageType.FileOffer, new FileOfferMetadata("y", "b.txt", 1, new string('0', 64))); // right way
        await hostT.SendRawAsync(WireMessageType.PermissionUpdate, JsonSerializer.SerializeToUtf8Bytes(SessionPermissions.None)); // no token
        await ctrlT.SendRawAsync(WireMessageType.WallpaperThumbnail, new byte[] { 0xFF, 0xD8 });       // controller → host: wrong way
        await hostT.SendRawAsync(WireMessageType.WallpaperThumbnail, new byte[] { 0xFF, 0xD8 });       // host → controller: right way
        await Task.Delay(400);

        Assert.Equal(0, hostGotScreen);
        Assert.Equal(0, ctrlGotOffer);
        Assert.Equal(1, hostGotOffer);
        Assert.Equal(0, permUpdates);
        Assert.Equal(0, hostGotWallpaper);
        Assert.Equal(1, ctrlGotWallpaper);
        Assert.Equal(SessionPermissions.AllControl, ctrl.Sessions.CurrentSession!.GrantedPermissions);

        await hostT.SendTokenJsonAsync(WireMessageType.PermissionUpdate, SessionPermissions.ViewScreen);
        for (int i = 0; i < 40 && permUpdates == 0; i++) await Task.Delay(25);
        Assert.Equal(SessionPermissions.ViewScreen, ctrl.Sessions.CurrentSession!.GrantedPermissions);
        await ctrlT.DisconnectAsync("done");
    }

    [Fact]
    public async Task Lan_ControlRequest_ReachesHostOnlyWithToken_AndHeartbeatsKeepPeerAlive()
    {
        int port = TestNode.FreeTcpPort();
        using var host = new TestNode("H");
        using var ctrl = new TestNode("C");
        using var hostT = host.CreateLan();
        hostT.IncomingApprovalHandler = (_, _) => Task.FromResult(new SessionApprovalResult(true, SessionPermissions.AllControl, host.Security.GenerateSessionToken(), null));
        hostT.StartListening(host.Identity, port);
        using var ctrlT = ctrl.CreateLan();

        int hostRequests = 0, ctrlRequests = 0;
        hostT.ControlRequested += (_, _) => Interlocked.Increment(ref hostRequests);
        ctrlT.ControlRequested += (_, _) => Interlocked.Increment(ref ctrlRequests);

        Assert.True((await ctrlT.ConnectAsync(ctrl.Identity, "C", "127.0.0.1", port, SessionPermissions.AllControl)).Approved);
        for (int i = 0; i < 40 && host.Sessions.State != ConnectionState.Connected; i++) await Task.Delay(25);

        var before = hostT.LastReceivedUtc;
        await Task.Delay(50);
        await ctrlT.SendRawAsync(WireMessageType.Heartbeat, ReadOnlyMemory<byte>.Empty);
        await ctrlT.SendRawAsync(WireMessageType.ControlRequest, JsonSerializer.SerializeToUtf8Bytes(new TokenEnvelope<string>("forged", "input"))); // bad token
        await ctrlT.SendTokenJsonAsync(WireMessageType.ControlRequest, "input");   // real request
        await hostT.SendTokenJsonAsync(WireMessageType.ControlRequest, "input");   // wrong direction
        await Task.Delay(400);

        Assert.True(hostT.LastReceivedUtc > before);
        Assert.Equal(1, hostRequests);
        Assert.Equal(0, ctrlRequests);

        // Host gives control back after a revoke: the controller accepts the wider permissions again.
        await hostT.SendTokenJsonAsync(WireMessageType.PermissionUpdate, SessionPermissions.ViewScreen);
        await Task.Delay(200);
        Assert.Equal(SessionPermissions.ViewScreen, ctrl.Sessions.CurrentSession!.GrantedPermissions);
        await hostT.SendTokenJsonAsync(WireMessageType.PermissionUpdate, SessionPermissions.ViewScreen | SessionPermissions.MouseInput | SessionPermissions.KeyboardInput);
        await Task.Delay(200);
        Assert.True(ctrl.Sessions.HasPermission(SessionPermissions.MouseInput));
        await ctrlT.DisconnectAsync("done");
    }

    [Fact]
    public async Task Lan_PermissionRequest_OnlyFromControllerWithToken_AndOnlyMissingFlags()
    {
        int port = TestNode.FreeTcpPort();
        using var host = new TestNode("H");
        using var ctrl = new TestNode("C");
        using var hostT = host.CreateLan();
        var granted = SessionPermissions.ViewScreen | SessionPermissions.ClipboardShare;
        hostT.IncomingApprovalHandler = (_, _) => Task.FromResult(new SessionApprovalResult(true, granted, host.Security.GenerateSessionToken(), null));
        hostT.StartListening(host.Identity, port);
        using var ctrlT = ctrl.CreateLan();

        var hostSaw = new System.Collections.Concurrent.ConcurrentQueue<SessionPermissions>();
        int ctrlSaw = 0;
        hostT.PermissionsRequested += (_, p) => hostSaw.Enqueue(p);
        ctrlT.PermissionsRequested += (_, _) => Interlocked.Increment(ref ctrlSaw);

        Assert.True((await ctrlT.ConnectAsync(ctrl.Identity, "C", "127.0.0.1", port, SessionPermissions.AllControl)).Approved);
        for (int i = 0; i < 40 && host.Sessions.State != ConnectionState.Connected; i++) await Task.Delay(25);

        var forged = JsonSerializer.SerializeToUtf8Bytes(new TokenEnvelope<SessionPermissions>("forged", SessionPermissions.FileTransfer));
        await ctrlT.SendRawAsync(WireMessageType.PermissionRequest, forged);                                       // bad token
        await ctrlT.SendTokenJsonAsync(WireMessageType.PermissionRequest, SessionPermissions.ClipboardShare);     // already has it
        await ctrlT.SendTokenJsonAsync(WireMessageType.PermissionRequest, SessionPermissions.ClipboardShare | SessionPermissions.FileTransfer | (SessionPermissions)(1 << 20));
        await hostT.SendTokenJsonAsync(WireMessageType.PermissionRequest, SessionPermissions.AllControl);         // wrong direction
        await Task.Delay(400);

        Assert.Equal([SessionPermissions.FileTransfer], hostSaw.ToArray());   // only the missing, known flag
        Assert.Equal(0, ctrlSaw);
        Assert.Equal(granted, host.Sessions.CurrentSession!.GrantedPermissions); // asking never grants by itself
        await ctrlT.DisconnectAsync("done");
    }

    // ───────────── Reverse connection ─────────────

    private static readonly List<(IPAddress, int)> HomeLan = [(IPAddress.Parse("192.168.1.10"), 24)];

    [Theory]
    [InlineData("127.0.0.1:5000", false)]          // localhost services
    [InlineData("0.0.0.0:5000", false)]
    [InlineData("169.254.1.1:5000", false)]        // link-local
    [InlineData("100.64.1.1:5000", false)]         // CGNAT
    [InlineData("224.0.0.1:5000", false)]          // multicast
    [InlineData("10.0.0.5:5000", false)]           // private, not our subnet
    [InlineData("192.168.2.1:5000", false)]        // private, other subnet (e.g. router admin)
    [InlineData("192.168.1.20:5000", true)]        // same LAN
    [InlineData("203.0.113.7:5000", false)]        // documentation range
    [InlineData("8.8.8.8:5000", true)]             // public
    [InlineData("8.8.8.8:80", false)]              // privileged port
    [InlineData("[::1]:5000", false)]
    [InlineData("[fe80::1]:5000", false)]
    [InlineData("[2001:4860::8888]:5000", true)]   // global IPv6
    [InlineData("[::ffff:127.0.0.1]:5000", false)] // mapped loopback
    [InlineData("not-an-endpoint", false)]
    public void ReversePolicy_OnlyPublicOrSameLan(string endpoint, bool allowed)
    {
        var result = ReverseEndpointPolicy.FilterAllowed([endpoint], HomeLan);
        Assert.Equal(allowed, result.Count == 1);
    }

    [Fact]
    public void ReversePolicy_CapsNumberOfTargets()
    {
        var many = Enumerable.Range(1, 20).Select(i => $"8.8.8.{i}:5000");
        Assert.Equal(ReverseEndpointPolicy.MaxEndpoints, ReverseEndpointPolicy.FilterAllowed(many, HomeLan).Count);
    }

    [Fact]
    public async Task Reverse_ListenerAndDialer_OnlyWorkWithTicketAndPinnedCert()
    {
        var upnp = new UpnpPortMapper(NullLogger<UpnpPortMapper>.Instance) { Enabled = false };
        await using var listener = await ReverseListener.StartAsync(upnp, NullLogger.Instance, CancellationToken.None);
        if (listener?.Offer is null) return; // machine without a usable LAN address (CI): nothing to test

        int opened = 0;
        TlsFrameChannel? serverSide = null;
        listener.ChannelOpened += ch => { Interlocked.Increment(ref opened); serverSide = ch; };

        // Wrong ticket: TLS works but the listener drops it.
        var badTicket = listener.Offer with { Ticket = Convert.ToBase64String(new byte[32]) };
        using (var ch = await ReverseDialer.DialAsync(badTicket, NullLogger.Instance, CancellationToken.None)) { }
        await Task.Delay(300);
        Assert.Equal(0, opened);

        // Wrong certificate pin: the dialer refuses the server.
        var badCert = listener.Offer with { CertSha256 = new string('0', 64) };
        Assert.Null(await ReverseDialer.DialAsync(badCert, NullLogger.Instance, CancellationToken.None));

        // Correct ticket + cert: channel opens, frames flow, binding identical on both ends.
        using var good = await ReverseDialer.DialAsync(listener.Offer, NullLogger.Instance, CancellationToken.None);
        Assert.NotNull(good);
        for (int i = 0; i < 40 && serverSide is null; i++) await Task.Delay(25);
        Assert.Equal(1, opened);
        Assert.Equal(good!.Binding, serverSide!.Binding);

        var got = new TaskCompletionSource<byte[]>();
        serverSide.FrameReceived += (_, _, p) => got.TrySetResult(p);
        await good.SendAsync(WireMessageType.HostHello, new byte[] { 1, 2, 3 }, CancellationToken.None);
        Assert.Equal(new byte[] { 1, 2, 3 }, await got.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Reverse_DialerRefusesDisallowedTargets()
    {
        var offer = new ReverseOfferInfo(["127.0.0.1:5000", "10.255.255.1:5000"], new string('A', 64), Convert.ToBase64String(new byte[32]));
        Assert.Null(await ReverseDialer.DialAsync(offer, NullLogger.Instance, CancellationToken.None));
    }

    /// <summary>
    /// Read-only router check (never opens a port): set MYREMOTE_UPNP_PROBE=1 and run with detailed logger to see
    /// whether this network supports the free reverse connection, and whether the ISP uses CGNAT.
    /// </summary>
    [Fact]
    public async Task Upnp_ReadOnlyProbe()
    {
        if (Environment.GetEnvironmentVariable("MYREMOTE_UPNP_PROBE") != "1") return;
        var upnp = new UpnpPortMapper(NullLogger<UpnpPortMapper>.Instance);
        var found = await upnp.DiscoverAsync();
        var external = found ? await upnp.GetExternalAddressAsync() : null;
        var usable = external is not null && ReverseEndpointPolicy.IsAllowedTarget(external, []);
        Console.WriteLine($"UPNP_PROBE found={found} local={upnp.LocalAddress} external={external} publicUsable={usable}");
        Assert.True(found, "No UPnP router found on this network.");
    }

    // ───────────── UPnP parsing ─────────────

    [Fact]
    public void Upnp_ParsesLocationAndControlUrl_AndRejectsForeignHostsAndDtd()
    {
        var loc = UpnpPortMapper.ParseLocation("HTTP/1.1 200 OK\r\nLOCATION: http://192.168.1.1:5000/rootDesc.xml\r\nST: x\r\n\r\n");
        Assert.Equal(new Uri("http://192.168.1.1:5000/rootDesc.xml"), loc);
        Assert.Null(UpnpPortMapper.ParseLocation("HTTP/1.1 200 OK\r\nLOCATION: file:///c:/x\r\n"));

        const string desc = """
            <root xmlns="urn:schemas-upnp-org:device-1-0"><device><serviceList><service>
            <serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType>
            <controlURL>/ctl/IPConn</controlURL></service></serviceList></device></root>
            """;
        var parsed = UpnpPortMapper.ParseDescription(desc, loc!);
        Assert.Equal(new Uri("http://192.168.1.1:5000/ctl/IPConn"), parsed!.Value.ControlUrl);

        var foreign = desc.Replace("/ctl/IPConn", "http://evil.example/ctl");
        Assert.Null(UpnpPortMapper.ParseDescription(foreign, loc!));

        const string xxe = """<?xml version="1.0"?><!DOCTYPE r [<!ENTITY x SYSTEM "file:///c:/windows/win.ini">]><root>&x;</root>""";
        Assert.Null(UpnpPortMapper.ParseDescription(xxe, loc!));
    }

    // ───────────── UI-facing input ─────────────

    [Fact]
    public void Sanitizer_StripsSpoofingCharactersAndLimitsLength()
    {
        // "Support" + RIGHT-TO-LEFT OVERRIDE trick + zero-width space + control char
        var nasty = "Micro\u200Bsoft\u202E troppuS\u0007";
        var clean = InputSanitizer.DisplayName(nasty, "fallback");
        Assert.DoesNotContain('\u202E', clean);
        Assert.DoesNotContain('\u200B', clean);
        Assert.DoesNotContain('\u0007', clean);
        Assert.True(InputSanitizer.DisplayName(new string('A', 500), "f").Length <= InputSanitizer.MaxDisplayNameChars);
        Assert.Equal("fallback", InputSanitizer.DisplayName("\u202E\u200B", "fallback"));
        Assert.Equal("line1\nline2", InputSanitizer.ChatText("line1\nline2\u202E"));
    }

    [Fact]
    public void JpegGuard_RejectsBombsAndNonJpeg()
    {
        static byte[] Jpeg(int w, int h)
        {
            var b = new byte[] { 0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0, 0, 0, 0, 0x03, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1, 0xFF, 0xD9 };
            b[7] = (byte)(h >> 8); b[8] = (byte)h; b[9] = (byte)(w >> 8); b[10] = (byte)w;
            return b;
        }

        Assert.True(JpegInfo.TryGetSize(Jpeg(1920, 1080), out var w, out var h));
        Assert.Equal((1920, 1080), (w, h));
        Assert.True(JpegInfo.IsAcceptableFrame(Jpeg(1920, 1080)));
        Assert.False(JpegInfo.IsAcceptableFrame(Jpeg(65000, 65000)));
        Assert.False(JpegInfo.IsAcceptableFrame([0x89, 0x50, 0x4E, 0x47]));
        Assert.False(JpegInfo.IsAcceptableFrame([0xFF, 0xD8, 0xFF]));
    }

    [Fact]
    public void FileNames_ReservedDeviceNamesAreNeutralized()
    {
        Assert.Equal("_CON.txt", FileTransferService.SanitizeFileName("CON.txt"));
        Assert.Equal("_nul", FileTransferService.SanitizeFileName("nul"));
        Assert.Equal("_COM1.log", FileTransferService.SanitizeFileName("COM1.log"));
        Assert.Equal("report.pdf", FileTransferService.SanitizeFileName("..\\..\\report.pdf. . "));
    }

    [Fact]
    public void ReceivedFiles_GetMarkOfTheWeb()
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, "tool.exe");
        File.WriteAllBytes(path, [1, 2, 3]);
        FileTransferService.ApplyMarkOfTheWeb(path);
        Assert.Contains("ZoneId=3", File.ReadAllText(path + ":Zone.Identifier"));
    }

    // ───────────── Storage secrets ─────────────

    [Fact]
    public async Task TurnPassword_IsEncryptedAtRest()
    {
        Directory.CreateDirectory(_tempDir);
        var db = new SqliteDatabase(Path.Combine(_tempDir, "s.db"));
        var repo = new SqliteSettingsRepository(db);
        await repo.SaveAsync(new AppSettings { TurnPassword = "SuperSecret-123" });

        await using (var conn = await db.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT value FROM app_settings;";
            var raw = (string)(await cmd.ExecuteScalarAsync())!;
            Assert.DoesNotContain("SuperSecret-123", raw);
            Assert.Contains("dpapi:", raw);
        }

        Assert.Equal("SuperSecret-123", (await repo.LoadAsync()).TurnPassword);
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task DeviceIdentity_IsStable_AndUnreadableKeyYieldsNewIdentity()
    {
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "id.db");

        string firstId;
        using (var p1 = new SqliteDeviceIdentityProvider(new SqliteDatabase(dbPath)))
        {
            var id = await p1.GetOrCreateIdentityAsync();
            firstId = id.DeviceId;
            Assert.Equal(DeviceKeyCrypto.DeriveDeviceId(p1.PublicKeySpki), firstId);
            Assert.True(DeviceKeyCrypto.Verify(p1.PublicKeySpki, "x"u8, p1.Sign("x"u8)));
        }

        using (var p2 = new SqliteDeviceIdentityProvider(new SqliteDatabase(dbPath)))
        {
            Assert.Equal(firstId, (await p2.GetOrCreateIdentityAsync()).DeviceId);
        }

        // Simulate a database copied to another PC/user: the DPAPI blob cannot be decrypted.
        var db = new SqliteDatabase(dbPath);
        await using (var conn = await db.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE device_key SET protected_pkcs8 = x'00010203';";
            await cmd.ExecuteNonQueryAsync();
        }

        using (var p3 = new SqliteDeviceIdentityProvider(new SqliteDatabase(dbPath)))
        {
            Assert.NotEqual(firstId, (await p3.GetOrCreateIdentityAsync()).DeviceId);
        }
        SqliteConnection.ClearAllPools();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { /* ignore */ }
    }
}
