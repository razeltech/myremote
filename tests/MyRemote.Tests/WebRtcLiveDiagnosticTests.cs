using Microsoft.Extensions.Logging;
using MyRemote.Core.Models;
using MyRemote.Core.Services;
using MyRemote.Network;
using MyRemote.Network.Protocol;
using MyRemote.Security;
using Xunit.Abstractions;

namespace MyRemote.Tests;

public class WebRtcLiveDiagnosticTests(ITestOutputHelper output)
{
    private sealed class OutputLoggerFactory(ITestOutputHelper output, string prefix) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => new OutputLogger(output, $"{prefix}:{categoryName}");
        public void Dispose() { }
    }

    private sealed class OutputLogger(ITestOutputHelper output, string cat) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            output.WriteLine($"[{logLevel}] [{cat}] {formatter(state, exception)} {exception}");
        }
    }

    [Fact]
    public async Task WebRtc_TwoPeers_OverPeerJs_EstablishesDataChannelAndApproval()
    {
        var hostFactory = new OutputLoggerFactory(output, "HOST");
        var clientFactory = new OutputLoggerFactory(output, "CLIENT");

        using var hostNode = new TestNode("Host", hostFactory);
        using var clientNode = new TestNode("Client", clientFactory);
        using var host = hostNode.CreateInternet();
        using var client = clientNode.CreateInternet();
        var hostSec = hostNode.Security;
        var hostId = hostNode.Identity;
        var clientId = clientNode.Identity;

        bool approvalTriggered = false;
        host.IncomingApprovalHandler = (req, _) =>
        {
            approvalTriggered = true;
            output.WriteLine($"Approval triggered for {req.RequesterDeviceId}");
            return Task.FromResult(new SessionApprovalResult(true, SessionPermissions.AllControl, hostSec.GenerateSessionToken(), null));
        };

        var settings = new AppSettings { EnableReverseConnections = false };
        host.StartSignaling(hostId, settings);
        client.StartSignaling(clientId, settings);

        for (int i = 0; i < 30 && (!host.IsSignalingConnected || !client.IsSignalingConnected); i++)
        {
            await Task.Delay(250);
        }
        output.WriteLine($"HostSig={host.IsSignalingConnected}, ClientSig={client.IsSignalingConnected}");
        Assert.True(host.IsSignalingConnected);
        Assert.True(client.IsSignalingConnected);

        var res = await client.ConnectAsync(clientId, "Client", hostId.DeviceId, SessionPermissions.AllControl);
        output.WriteLine($"ConnectResult: Approved={res.Approved}, Reason={res.Reason}");
        Assert.True(approvalTriggered, $"Approval handler was not triggered. Reason={res.Reason}");
        Assert.True(res.Approved, res.Reason);
    }

    /// <summary>
    /// Full internet session over real PeerJS signaling where the host IGNORES the direct WebRTC channel, so the
    /// session must come up over the reverse (dial-back) TLS path. UPnP is disabled; the same-LAN address is used.
    /// </summary>
    [Fact]
    public async Task Internet_ReversePath_EstablishesVerifiedSession_WhenDirectP2PUnavailable()
    {
        using var hostNode = new TestNode("Host", new OutputLoggerFactory(output, "HOST"));
        using var clientNode = new TestNode("Client", new OutputLoggerFactory(output, "CLIENT"));
        using var host = hostNode.CreateInternet();
        using var client = clientNode.CreateInternet();
        host.TestDisableDirectPath = true;

        SessionRequest? seen = null;
        host.IncomingApprovalHandler = (req, _) =>
        {
            seen = req;
            return Task.FromResult(new SessionApprovalResult(true, SessionPermissions.AllControl, hostNode.Security.GenerateSessionToken(), null));
        };

        var settings = new AppSettings { EnableReverseConnections = true };
        host.StartSignaling(hostNode.Identity, settings);
        client.StartSignaling(clientNode.Identity, settings);
        for (int i = 0; i < 40 && (!host.IsSignalingConnected || !client.IsSignalingConnected); i++) await Task.Delay(250);
        Assert.True(host.IsSignalingConnected && client.IsSignalingConnected, "signaling not connected");

        var res = await client.ConnectAsync(clientNode.Identity, "Client", hostNode.Identity.DeviceId, SessionPermissions.AllControl);
        output.WriteLine($"Result: {res.Approved} {res.Reason}; path={client.ActivePath}");
        Assert.True(res.Approved, res.Reason);
        Assert.Equal(TransportMode.InternetReverse, clientNode.Sessions.CurrentSession!.Transport);
        Assert.Equal(clientNode.Identity.DeviceId, seen!.RequesterDeviceId);
        Assert.Equal(clientNode.Identity.PublicKeyFingerprint, seen.SecurityCode);

        // Data flows host → controller over the reverse channel.
        var frame = new TaskCompletionSource<byte[]>();
        client.ScreenFrameReceived += (_, b) => frame.TrySetResult(b);
        for (int i = 0; i < 40 && hostNode.Sessions.State != ConnectionState.Connected; i++) await Task.Delay(25);
        await host.SendRawAsync(WireMessageType.ScreenFrame, new byte[] { 0xFF, 0xD8, 9 });
        Assert.Equal(new byte[] { 0xFF, 0xD8, 9 }, await frame.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        await client.DisconnectAsync("done");
    }

    /// <summary>
    /// Field bug 2026-11-30 (different Wi-Fis): ICE succeeded when the laptop offered, failed when this PC offered.
    /// The host now also offers its own WebRTC leg; here the controller's leg is ignored, so only that leg can work.
    /// </summary>
    [Fact]
    public async Task Internet_HostOfferedLeg_ConnectsWhenControllersLegFails()
    {
        using var hostNode = new TestNode("Host", new OutputLoggerFactory(output, "HOST"));
        using var clientNode = new TestNode("Client", new OutputLoggerFactory(output, "CLIENT"));
        using var host = hostNode.CreateInternet();
        using var client = clientNode.CreateInternet();
        host.TestIgnoreControllerOfferedLeg = true;
        host.IncomingApprovalHandler = (_, _) =>
            Task.FromResult(new SessionApprovalResult(true, SessionPermissions.ViewScreen, hostNode.Security.GenerateSessionToken(), null));

        var settings = new AppSettings { EnableReverseConnections = false };
        host.StartSignaling(hostNode.Identity, settings);
        client.StartSignaling(clientNode.Identity, settings);
        for (int i = 0; i < 40 && (!host.IsSignalingConnected || !client.IsSignalingConnected); i++) await Task.Delay(250);
        Assert.True(host.IsSignalingConnected && client.IsSignalingConnected, "signaling not connected");

        var res = await client.ConnectAsync(clientNode.Identity, "Client", hostNode.Identity.DeviceId, SessionPermissions.ViewScreen);
        output.WriteLine($"Result: {res.Approved} {res.Reason}; path={client.ActivePath}");
        Assert.True(res.Approved, res.Reason);
        Assert.Equal(TransportMode.InternetDirect, clientNode.Sessions.CurrentSession!.Transport);

        var frame = new TaskCompletionSource<byte[]>();
        client.ScreenFrameReceived += (_, b) => frame.TrySetResult(b);
        for (int i = 0; i < 40 && hostNode.Sessions.State != ConnectionState.Connected; i++) await Task.Delay(25);
        await host.SendRawAsync(WireMessageType.ScreenFrame, new byte[] { 0xFF, 0xD8, 7 });
        Assert.Equal(new byte[] { 0xFF, 0xD8, 7 }, await frame.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await client.DisconnectAsync("done");
    }

    /// <summary>"Is that PC online?" over the free signaling server: answered only for known contacts.</summary>
    [Fact]
    public async Task Internet_Presence_OnlineForContacts_SilentForStrangers_OfflineWhenNotRunning()
    {
        using var aNode = new TestNode("A", new OutputLoggerFactory(output, "A"));
        using var bNode = new TestNode("B", new OutputLoggerFactory(output, "B"));
        using var nobody = new TestNode("Nobody");
        using var a = aNode.CreateInternet();
        using var b = bNode.CreateInternet();
        var settings = new AppSettings { EnableReverseConnections = false };
        a.StartSignaling(aNode.Identity, settings);
        b.StartSignaling(bNode.Identity, settings);
        for (int i = 0; i < 40 && (!a.IsSignalingConnected || !b.IsSignalingConnected); i++) await Task.Delay(250);
        Assert.True(a.IsSignalingConnected && b.IsSignalingConnected, "signaling not connected");
        await Task.Delay(500);

        Assert.Null(await a.ProbeOnlineAsync(bNode.Identity.DeviceId, TimeSpan.FromSeconds(4)));   // B doesn't know A: no answer

        b.PresenceContacts = id => { output.WriteLine($"B asked about {id} (A is {aNode.Identity.DeviceId})"); return id == aNode.Identity.DeviceId; };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var online = await a.ProbeOnlineAsync(bNode.Identity.DeviceId, TimeSpan.FromSeconds(8));
        output.WriteLine($"Contact probe: {online?.ToString() ?? "null"} after {sw.ElapsedMilliseconds} ms");
        Assert.True(online);

        var offline = await a.ProbeOnlineAsync(nobody.Identity.DeviceId, TimeSpan.FromSeconds(10));
        output.WriteLine($"Unregistered ID probe: {offline?.ToString() ?? "null"}");
        Assert.False(offline);
    }

    /// <summary>Mirror path: the controller dials the HOST's own one-time listener (client PC is the reachable one).</summary>
    [Fact]
    public async Task Internet_ControllerDialsHostListener_WhenOnlyHostIsReachable()
    {
        using var hostNode = new TestNode("Host", new OutputLoggerFactory(output, "HOST"));
        using var clientNode = new TestNode("Client", new OutputLoggerFactory(output, "CLIENT"));
        using var host = hostNode.CreateInternet();
        using var client = clientNode.CreateInternet();
        host.TestDisableDirectPath = true;
        host.IncomingApprovalHandler = (_, _) =>
            Task.FromResult(new SessionApprovalResult(true, SessionPermissions.ViewScreen, hostNode.Security.GenerateSessionToken(), null));

        host.StartSignaling(hostNode.Identity, new AppSettings { EnableReverseConnections = true });
        // The technician's side does not accept inbound connections, so the host cannot dial back.
        client.StartSignaling(clientNode.Identity, new AppSettings { EnableReverseConnections = false });
        for (int i = 0; i < 40 && (!host.IsSignalingConnected || !client.IsSignalingConnected); i++) await Task.Delay(250);
        Assert.True(host.IsSignalingConnected && client.IsSignalingConnected, "signaling not connected");

        var res = await client.ConnectAsync(clientNode.Identity, "Client", hostNode.Identity.DeviceId, SessionPermissions.ViewScreen);
        output.WriteLine($"Result: {res.Approved} {res.Reason}; path={client.ActivePath}");
        Assert.True(res.Approved, res.Reason);
        Assert.Equal(TransportMode.InternetReverse, clientNode.Sessions.CurrentSession!.Transport);
        // On one machine both peers share a LAN, so the label is "Local network (TLS)"; across networks it is "you dialed the client".
        Assert.True(client.ActivePath is "Local network (TLS)" or "Reverse connection (you dialed the client)", client.ActivePath);
        await client.DisconnectAsync("done");
    }

    /// <summary>
    /// Field bug 2026-11-30: after switching Wi-Fi → hotspot the laptop got "ID taken" for minutes because every
    /// reconnect used a new token. With a stable token the same PC takes its ID back at once; a stranger can't.
    /// </summary>
    [Fact]
    public async Task Signaling_SameTokenReclaimsId_DifferentTokenIsRefused()
    {
        using var node = new TestNode("Laptop", new OutputLoggerFactory(output, "N"));
        var token = Guid.NewGuid().ToString("N")[..16];
        using var first = node.CreateInternet();
        first.StartSignaling(node.Identity, new AppSettings { SignalingToken = token, EnableReverseConnections = false });
        for (int i = 0; i < 40 && !first.IsSignalingConnected; i++) await Task.Delay(250);
        Assert.True(first.IsSignalingConnected, "first registration failed");

        // Stranger with the same ID but another token: refused while the ID is held.
        using var stranger = node.CreateInternet();
        stranger.StartSignaling(node.Identity, new AppSettings { SignalingToken = Guid.NewGuid().ToString("N")[..16], EnableReverseConnections = false });
        await Task.Delay(4000);
        Assert.False(stranger.IsSignalingConnected);
        stranger.StopSignaling();

        // Same PC reconnecting (e.g. new network) with the same token: accepted immediately.
        using var again = node.CreateInternet();
        again.StartSignaling(node.Identity, new AppSettings { SignalingToken = token, EnableReverseConnections = false });
        for (int i = 0; i < 40 && !again.IsSignalingConnected; i++) await Task.Delay(250);
        Assert.True(again.IsSignalingConnected, "reconnect with the same token was refused");
    }

    [Fact]
    public async Task SIPSorcery_Gathers_Stun_Reflexive_Candidate()
    {
        var candidates = await GatherAsync([new SIPSorcery.Net.RTCIceServer { urls = "stun:stun.l.google.com:19302" }], TimeSpan.FromSeconds(3.5));
        Assert.Contains(candidates, c => c.Contains("typ srflx"));
    }

    /// <summary>
    /// Verifies YOUR TURN relay. Set MYREMOTE_TURN_URL (e.g. turn:relay.example.com:3478),
    /// MYREMOTE_TURN_USER and MYREMOTE_TURN_PASS, then run:
    ///   dotnet test --filter Turn_Relay_Probe --logger "console;verbosity=detailed"
    /// Without the variables the test only prints instructions.
    /// </summary>
    [Fact]
    public async Task Turn_Relay_Probe()
    {
        var url = Environment.GetEnvironmentVariable("MYREMOTE_TURN_URL");
        if (string.IsNullOrWhiteSpace(url))
        {
            output.WriteLine("MYREMOTE_TURN_URL not set; skipping TURN probe.");
            return;
        }

        var candidates = await GatherAsync(
        [
            new SIPSorcery.Net.RTCIceServer
            {
                urls = url,
                username = Environment.GetEnvironmentVariable("MYREMOTE_TURN_USER") ?? "",
                credential = Environment.GetEnvironmentVariable("MYREMOTE_TURN_PASS") ?? ""
            }
        ], TimeSpan.FromSeconds(8));

        Assert.True(candidates.Any(c => c.Contains("typ relay")),
            "TURN server gave no relay candidate: check URL, port/firewall (UDP+TCP 3478 and relay range), username and password.");
    }

    private async Task<List<string>> GatherAsync(List<SIPSorcery.Net.RTCIceServer> servers, TimeSpan wait)
    {
        var pc = new SIPSorcery.Net.RTCPeerConnection(new SIPSorcery.Net.RTCConfiguration { iceServers = servers });
        var candidates = new List<string>();
        pc.onicecandidate += c =>
        {
            if (c is null) return;
            lock (candidates) candidates.Add(c.ToString());
            output.WriteLine($"ICE: {c}");
        };

        await pc.createDataChannel("probe");
        await pc.setLocalDescription(pc.createOffer());
        await Task.Delay(wait);
        pc.close();
        lock (candidates) return [.. candidates];
    }
}
