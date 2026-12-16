using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using MyRemote.Core.Models;
using MyRemote.Network;
using SIPSorcery.Net;
using Xunit;
using Xunit.Abstractions;

namespace MyRemote.Tests;

/// <summary>
/// Field bug (2026-11-30): provider NATs move a PC to another public port when the peer's packet arrives
/// before our own first packet. These tests run two complete transports through two such simulated NATs, offline.
/// </summary>
public class PathOrderingTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, false, true)]  // both new
    [InlineData(false, true, true)]   // only the connecting PC is new
    [InlineData(true, false, true)]   // only the accepting PC is new
    [InlineData(true, true, false)]   // both 1.0.0: the bug
    public Task TwoPortChangingNats(bool oldController, bool oldHost, bool shouldConnect) =>
        ConnectAsync(oldController, oldHost, shouldConnect, deadLegs: 0);

    /// <summary>The first two attempts find no path at all; the third one, on new ports, gets through.</summary>
    [Fact]
    public Task LaterAttempt_OnNewPorts_StillConnects() => ConnectAsync(false, false, true, deadLegs: 2);

    /// <summary>
    /// Field case (2026-12-16): one PC on a mobile hotspot that uses another port for every connection, the other one on
    /// normal Wi-Fi. Without opening the ports around the announced one there is no connection.
    /// </summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public Task StrictMobileNetwork_WithFriendlyWifi(bool controllerIsStrict, bool networkKindKnown, bool shouldConnect) =>
        ConnectAsync(false, false, shouldConnect, 0, controllerIsStrict ? 1 : 2, networkKindKnown);

    [Theory]
    [InlineData(53110)]
    [InlineData(1030)]
    [InlineData(65530)]
    public void PortsNear_AreTheOwnBlockFirst_AndValid(int port)
    {
        var ports = PathOpener.PortsNear(port);
        Assert.InRange(ports.Count, 60, PathOpener.NearbyPorts + 2);
        Assert.Equal(ports.Count, ports.Distinct().Count());
        Assert.All(ports, p => Assert.InRange(p, 1024, 65535));
        Assert.DoesNotContain(port, ports);
        if (port == 53110) Assert.Superset(new HashSet<int> { 53119, 53100, 53059 }, ports.Take(63).ToHashSet()); // the ports seen that day
    }

    /// <summary>Field bug (2026-12-16): after changing the network the PC stayed offline until MyRemote was restarted.</summary>
    [Fact]
    public async Task NetworkChange_GoesOnlineAgain_EveryTime()
    {
        using var net = new SimulatedInternet();
        using var node = new TestNode("A");
        using var pc = node.CreateInternet();
        pc.StartSignaling(node.Identity, new AppSettings { EnableReverseConnections = false, CustomSignalingUrl = net.SignalingUrl });
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 100 && !pc.IsSignalingConnected; i++) await Task.Delay(100);
            Assert.True(pc.IsSignalingConnected, $"offline in round {round}");
            pc.ReconnectSignalingNow();
            for (int i = 0; i < 50 && pc.IsSignalingConnected; i++) await Task.Delay(20);
            Assert.False(pc.IsSignalingConnected);
        }
    }

    private async Task ConnectAsync(bool oldController, bool oldHost, bool shouldConnect, int deadLegs, int strictSide = 0, bool networkKindKnown = true)
    {
        using var net = new SimulatedInternet { DeadLegs = deadLegs };
        using var hostNode = new TestNode("Host");
        using var clientNode = new TestNode("Client");
        using var host = hostNode.CreateInternet();
        using var client = clientNode.CreateInternet();
        foreach (var t in new[] { host, client })
        {
            t.TestStunOnly = net.StunServer;
            t.OpenerTargetAllowed = IPAddress.IsLoopback;
        }
        if (strictSide != 0)
        {
            net.StrictPeers.Add(WebRtcPeerTransport.ToPeerId((strictSide == 1 ? clientNode : hostNode).Identity.DeviceId));
            client.TestNat = networkKindKnown && strictSide == 1 ? NatKind.Strict : NatKind.Friendly;
            host.TestNat = networkKindKnown && strictSide == 2 ? NatKind.Strict : NatKind.Friendly;
        }
        host.TestLegacyPath = oldHost;
        client.TestLegacyPath = oldController;
        host.IncomingApprovalHandler = (_, _) =>
            Task.FromResult(new SessionApprovalResult(true, SessionPermissions.ViewScreen, hostNode.Security.GenerateSessionToken(), null));

        var settings = new AppSettings { EnableReverseConnections = false, CustomSignalingUrl = net.SignalingUrl };
        host.StartSignaling(hostNode.Identity, settings);
        client.StartSignaling(clientNode.Identity, settings);
        for (int i = 0; i < 40 && (!host.IsSignalingConnected || !client.IsSignalingConnected); i++) await Task.Delay(100);
        Assert.True(host.IsSignalingConnected && client.IsSignalingConnected, "signaling not connected");

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(shouldConnect ? 25 : 12));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var res = await client.ConnectAsync(clientNode.Identity, "Client", hostNode.Identity.DeviceId, SessionPermissions.ViewScreen, limit.Token);
        output.WriteLine($"approved={res.Approved} after {watch.ElapsedMilliseconds} ms; ports changed={net.PortsChanged}; {res.Reason}");

        Assert.Equal(shouldConnect, res.Approved);
        if (shouldConnect) Assert.Equal(TransportMode.InternetDirect, clientNode.Sessions.CurrentSession!.Transport);
        else if (strictSide == 0) Assert.True(net.PortsChanged > 0, "the failure must come from the simulated port change");
    }

    /// <summary>The real thing: does the opener keep this PC's public port at the real provider? Needs internet.</summary>
    [Fact]
    public async Task Opener_KeepsThePublicPort_OnThisNetwork()
    {
        // A STUN server with two addresses plays "the other PC": it can be told to send from its second address.
        if (await NatProbe.RunAsync("", default) != NatKind.Friendly) { output.WriteLine("Skipped: needs a network with a stable public port"); return; }
        var server = new IPEndPoint(IPAddress.Parse("185.125.180.70"), 3478);
        var second = new IPEndPoint(IPAddress.Parse("185.125.180.71"), 3479);
        foreach (var open in new[] { false, true })
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Bind(new IPEndPoint(IPAddress.Any, 0));
            var before = Ask(s, server);
            if (before is null) { output.WriteLine("Skipped: test server not reachable"); return; }
            if (open) PathOpener.SendWithTtl(s, second, 5);
            Ask(s, server, changeAddress: true); // the "other PC" sends first
            var after = Ask(s, second);
            output.WriteLine($"opener={open}: public port {before.Port} -> {after?.Port.ToString() ?? "no answer"}");
            if (open && after is not null) Assert.Equal(before.Port, after.Port);
            Assert.Equal(64 * 2, (int)s.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.IpTimeToLive)!); // Windows default restored
        }
    }

    [Fact]
    public void Offer_HidesPublicAddress_UntilOurSideIsOpen()
    {
        using var pc = new RTCPeerConnection(null);
        var opener = new PathOpener(pc, "t", isOfferer: true, peerOpensFirst: true, enabled: true, _ => false, NullLogger.Instance, default);
        const string sdp = "v=0\r\na=candidate:1 1 udp 2 192.168.1.5 4000 typ host generation 0\r\n" +
                           "a=candidate:2 1 udp 1 8.8.8.8 4000 typ srflx raddr 0.0.0.0 rport 0\r\na=end-of-candidates\r\na=mid:0\r\n";
        Assert.Equal("v=0\r\na=candidate:1 1 udp 2 192.168.1.5 4000 typ host generation 0\r\na=mid:0\r\n", opener.PrepareOffer(sdp));

        var sent = new List<string>();
        opener.OnLocalCandidate("1 1 udp 2 192.168.1.5 4000 typ host", () => sent.Add("host"));
        opener.OnLocalCandidate("2 1 udp 1 8.8.8.8 4000 typ srflx raddr 0.0.0.0 rport 0", () => sent.Add("public"));
        Assert.Equal(["host"], sent);
        opener.OnRemoteCandidate(new RTCIceCandidateInit { candidate = "3 1 udp 1 9.9.9.9 5000 typ srflx raddr 0.0.0.0 rport 0", sdpMid = "0" });
        Assert.Equal(["host", "public"], sent);
    }

    [Theory]
    [InlineData("2 1 udp 1677730047 8.8.8.8 4000 typ srflx raddr 0.0.0.0 rport 0", "8.8.8.8:4000")]
    [InlineData("2 1 udp 1 evil.example.com 4000 typ srflx raddr 0.0.0.0 rport 0", null)] // never looked up
    [InlineData("2 1 udp 1 8.8.8.8 99999 typ srflx raddr 0.0.0.0 rport 0", null)]
    [InlineData("junk", null)]
    public void CandidateParsing(string text, string? expected) => Assert.Equal(expected, PathOpener.ParseEndPoint(text)?.ToString());

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("192.168.1.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    public void Openers_OnlyGoToInternetAddresses(string ip, bool allowed) => Assert.Equal(allowed, PathOpener.IsInternetAddress(IPAddress.Parse(ip)));

    [Fact]
    public void FailureMessage_NamesTheSideInTheWay()
    {
        Assert.Contains("The other PC's network changed", WebRtcPeerTransport.DescribeNoPath(NatKind.Friendly, NatKind.Strict));
        Assert.Contains("This PC's network changed", WebRtcPeerTransport.DescribeNoPath(NatKind.Strict, NatKind.Friendly));
        Assert.Contains("Both networks changed", WebRtcPeerTransport.DescribeNoPath(NatKind.Strict, NatKind.Strict));
        Assert.Contains("blocked direct connections", WebRtcPeerTransport.DescribeNoPath(NatKind.Friendly, NatKind.Blocked));
        Assert.Contains("latest MyRemote", WebRtcPeerTransport.DescribeNoPath(NatKind.Friendly, NatKind.Unknown));

        var a = new IPEndPoint(IPAddress.Parse("8.8.8.8"), 1);
        Assert.Equal(NatKind.Friendly, NatProbe.Classify([a, a], true));
        Assert.Equal(NatKind.Strict, NatProbe.Classify([a, new IPEndPoint(a.Address, 2)], true));
        Assert.Equal(NatKind.Blocked, NatProbe.Classify([], true));
        Assert.Equal(NatKind.Unknown, NatProbe.Classify([], false)); // no DNS: simply offline
    }

    private static IPEndPoint? Ask(Socket s, IPEndPoint to, bool changeAddress = false)
    {
        var id = Guid.NewGuid().ToByteArray()[..12];
        byte[] msg = [0, 1, 0, (byte)(changeAddress ? 8 : 0), 0x21, 0x12, 0xA4, 0x42, .. id];
        if (changeAddress) msg = [.. msg, 0, 3, 0, 4, 0, 0, 0, 6];
        var buf = new byte[1500];
        s.ReceiveTimeout = 500;
        for (int i = 0; i < 3; i++)
        {
            s.SendTo(msg, to);
            try
            {
                while (true)
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = s.ReceiveFrom(buf, ref from);
                    if (n < 20 || !buf.AsSpan(8, 12).SequenceEqual(id)) continue;
                    return STUNMessage.ParseSTUNMessage(buf[..n], n).Attributes.OfType<STUNXORAddressAttribute>().FirstOrDefault()?.GetIPEndPoint();
                }
            }
            catch (SocketException) { /* timeout: try again */ }
        }
        return null;
    }

    /// <summary>A local signaling server, a local STUN server and one pair of port-changing NATs per WebRTC leg.</summary>
    internal sealed class SimulatedInternet : IDisposable
    {
        private readonly HttpListener _http = new();
        private readonly UdpClient _stun = NewUdp();
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<string, (WebSocket Ws, SemaphoreSlim Lock)> _peers = new();
        private readonly ConcurrentDictionary<string, NatPair> _legs = new();

        public int DeadLegs { get; init; }

        /// <summary>PCs behind a mobile-style NAT: another public port for the peer than for everybody else.</summary>
        public ConcurrentBag<string> StrictPeers { get; } = [];

        /// <summary>Every existing path goes silent, like a PC that changed networks. New paths work.</summary>
        public void CutExistingPaths() { foreach (var l in _legs.Values) l.Dead = true; }

        public SimulatedInternet()
        {
            int port = TestNode.FreeTcpPort();
            SignalingUrl = $"ws://localhost:{port}/peerjs";
            _http.Prefixes.Add($"http://localhost:{port}/");
            _http.Start();
            StunServer = $"127.0.0.1:{((IPEndPoint)_stun.Client.LocalEndPoint!).Port}";
            _ = Task.Run(AcceptAsync);
            _ = Task.Run(StunAsync);
        }

        public string SignalingUrl { get; }
        public string StunServer { get; }
        public int PortsChanged => _legs.Values.Sum(l => l.PortsChanged);

        public static UdpClient NewUdp()
        {
            var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            u.Client.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null); // ignore "port unreachable"
            return u;
        }

        private async Task StunAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var r = await _stun.ReceiveAsync(_cts.Token);
                    var b = r.Buffer;
                    if (b.Length < 20) continue;
                    var ip = r.RemoteEndPoint.Address.GetAddressBytes();
                    byte[] magic = [0x21, 0x12, 0xA4, 0x42];
                    int p = r.RemoteEndPoint.Port ^ 0x2112;
                    byte[] reply = [1, 1, 0, 12, .. b[4..20], 0, 0x20, 0, 8, 0, 1, (byte)(p >> 8), (byte)p, .. ip.Select((x, i) => (byte)(x ^ magic[i]))];
                    await _stun.SendAsync(reply, r.RemoteEndPoint, _cts.Token);
                }
                catch (Exception) when (_cts.IsCancellationRequested) { }
                catch (SocketException) { }
            }
        }

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var ctx = await _http.GetContextAsync();
                    _ = Task.Run(() => ServeAsync(ctx));
                }
                catch (Exception) { return; }
            }
        }

        private async Task ServeAsync(HttpListenerContext ctx)
        {
            try
            {
                var id = ctx.Request.QueryString["id"]!;
                var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                _peers[id] = (ws, new SemaphoreSlim(1));
                await SendAsync(id, "{\"type\":\"OPEN\"}");
                var buf = new byte[64 * 1024];
                while (ws.State == WebSocketState.Open)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult r;
                    do { r = await ws.ReceiveAsync(buf, _cts.Token); ms.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    var msg = JsonNode.Parse(ms.ToArray())!;
                    if ((string?)msg["dst"] is not { } dst) continue;
                    msg["src"] = id;
                    if (!Rewrite(msg, id, dst)) continue;
                    await Task.Delay(60); // internet latency
                    await SendAsync(dst, msg.ToJsonString());
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested) { }
            catch (WebSocketException) { }
        }

        private async Task SendAsync(string id, string json)
        {
            if (!_peers.TryGetValue(id, out var p)) return;
            await p.Lock.WaitAsync();
            try { await p.Ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, _cts.Token); }
            finally { p.Lock.Release(); }
        }

        /// <summary>Different networks: only public addresses work, and they belong to the NAT.</summary>
        private bool Rewrite(JsonNode msg, string from, string to)
        {
            var payload = msg["payload"];
            var conn = (string?)payload?["connectionId"] ?? "";
            string? Map(string line)
            {
                var m = Regex.Match(line, @"^(.*udp \d+ )(\S+) (\d+)( typ srflx.*)$", RegexOptions.Singleline);
                if (!m.Success) return null;
                var leg = _legs.GetOrAdd(conn, _ => new NatPair(_cts.Token) { Dead = _legs.Count < DeadLegs, IsStrict = StrictPeers.Contains });
                return $"{m.Groups[1].Value}127.0.0.1 {leg.PublicPortOf(from, to, int.Parse(m.Groups[3].Value))}{m.Groups[4].Value}";
            }

            if (payload?["candidate"]?["candidate"] is { } c)
            {
                if (Map((string)c!) is not { } mapped) return false;
                payload["candidate"]!["candidate"] = mapped;
            }
            if (payload?["sdp"]?["sdp"] is { } s)
            {
                payload["sdp"]!["sdp"] = string.Join('\n', ((string)s!).Split('\n')
                    .Select(l => l.StartsWith("a=candidate") ? Map(l) : l).Where(l => l is not null));
            }
            return true;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _http.Close();
            _stun.Dispose();
            foreach (var l in _legs.Values) l.Dispose();
        }
    }

    /// <summary>
    /// Two NATs facing each other, like Linux connection tracking: an unexpected incoming packet occupies the slot, so
    /// our later packet to the same address leaves from another port, which the other NAT does not know and drops.
    /// </summary>
    private sealed class NatPair(CancellationToken ct) : IDisposable
    {
        private sealed class Side
        {
            public readonly UdpClient Public = SimulatedInternet.NewUdp();
            public IPEndPoint? Inner;
            public bool Open, PortChanged;
            /// <summary>Strict NAT: what the peer really sees, instead of the announced port.</summary>
            public UdpClient? RealPort;
            public bool PeerOpenedRealPort;
        }

        private readonly object _lock = new();
        private readonly Dictionary<string, Side> _sides = [];

        public volatile bool Dead;
        public Func<string, bool> IsStrict { get; init; } = _ => false;
        public int PortsChanged { get { lock (_lock) return _sides.Values.Count(s => s.PortChanged); } }

        public int PublicPortOf(string peer, string other, int innerPort)
        {
            lock (_lock)
            {
                if (_sides.Count == 0)
                {
                    _sides[peer] = new Side();
                    _sides[other] = new Side();
                    foreach (var (id, side) in _sides)
                    {
                        if (!IsStrict(id)) continue;
                        side.RealPort = NearbySocket(((IPEndPoint)side.Public.Client.LocalEndPoint!).Port);
                        var peerSide = _sides[id == peer ? other : peer];
                        _ = Task.Run(() => ToRealPortAsync(peerSide, side));
                    }
                    _ = Task.Run(() => ForwardAsync(_sides[other], _sides[peer]));
                    _ = Task.Run(() => ForwardAsync(_sides[peer], _sides[other]));
                }
                _sides[peer].Inner = new IPEndPoint(IPAddress.Loopback, innerPort);
                return ((IPEndPoint)_sides[peer].Public.Client.LocalEndPoint!).Port;
            }
        }

        /// <summary>Packets from <paramref name="sender"/> arrive at the receiver's public address.</summary>
        private async Task ForwardAsync(Side sender, Side receiver)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var r = await receiver.Public.ReceiveAsync(ct);
                    lock (_lock)
                    {
                        if (Dead || sender.PortChanged) continue;                                  // leaves from a port nobody expects
                        if (receiver.RealPort is not null) continue;                             // the announced port is not for this peer
                        if (sender.RealPort is { } real)
                        {
                            sender.Open = true;
                            if (sender.PeerOpenedRealPort && receiver.Inner is { } to && !r.Buffer.AsSpan().SequenceEqual(PathOpener.OpenerPayload)) real.Send(r.Buffer, to);
                            continue;
                        }
                        sender.Open = true;
                        if (r.Buffer.AsSpan().SequenceEqual(PathOpener.OpenerPayload)) continue; // expires on the way
                        if (!receiver.Open) { receiver.PortChanged = true; continue; }
                        if (receiver.Inner is { } inner) sender.Public.Send(r.Buffer, inner);
                    }
                }
                catch (Exception) when (ct.IsCancellationRequested) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { return; }
            }
        }

        private static UdpClient NearbySocket(int port)
        {
            for (int d = 1; ; d++)
            {
                try { return new UdpClient(new IPEndPoint(IPAddress.Loopback, d % 2 == 0 ? port - d * 3 : port + d * 3)); }
                catch (SocketException) when (d < 20) { /* taken */ }
            }
        }

        /// <summary>Packets from the friendly PC to the port the strict NAT really uses. The first one opens the friendly side.</summary>
        private async Task ToRealPortAsync(Side sender, Side strict)
        {
            strict.RealPort!.Client.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var r = await strict.RealPort.ReceiveAsync(ct);
                    lock (_lock)
                    {
                        if (Dead) continue;
                        strict.PeerOpenedRealPort = true;
                        if (r.Buffer.AsSpan().SequenceEqual(PathOpener.OpenerPayload)) continue;
                        if (strict.Open && strict.Inner is { } inner) sender.Public.Send(r.Buffer, inner);
                    }
                }
                catch (Exception) when (ct.IsCancellationRequested) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { return; }
            }
        }

        public void Dispose() { foreach (var s in _sides.Values) { s.Public.Dispose(); s.RealPort?.Dispose(); } }
    }
}
