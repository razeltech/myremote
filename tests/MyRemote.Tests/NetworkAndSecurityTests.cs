using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MyRemote.Core.Models;
using MyRemote.Core.Services;
using MyRemote.Network;
using MyRemote.Network.Protocol;
using MyRemote.Security;

namespace MyRemote.Tests;

public class NetworkAndSecurityTests
{
    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public async Task LoopbackSession_RejectedRequest_DoesNotStartSession()
    {
        int port = TestNode.FreeTcpPort();
        using var hostNode = new TestNode("HostPC");
        using var clientNode = new TestNode("ClientPC");
        using var host = hostNode.CreateLan();
        host.IncomingApprovalHandler = (_, _) => Task.FromResult(
            new SessionApprovalResult(false, SessionPermissions.None, null, "User declined"));
        host.StartListening(hostNode.Identity, port);

        using var client = clientNode.CreateLan();
        var result = await client.ConnectAsync(clientNode.Identity, "ClientPC", "127.0.0.1", port, SessionPermissions.AllControl);

        Assert.False(result.Approved);
        Assert.Equal("User declined", result.Reason);
        Assert.Equal(ConnectionState.Idle, clientNode.Sessions.State);
        for (int i = 0; i < 40 && hostNode.Sessions.State != ConnectionState.Idle; i++) await Task.Delay(25);
        Assert.Equal(ConnectionState.Idle, hostNode.Sessions.State);
        Assert.Empty(hostNode.Known.Items); // nothing is pinned for a rejected request
    }

    [Fact]
    public async Task LoopbackSession_Approved_StreamsFramesAndEnforcesDisconnect()
    {
        int port = TestNode.FreeTcpPort();
        using var hostNode = new TestNode("HostPC");
        using var clientNode = new TestNode("ClientPC");
        using var host = hostNode.CreateLan();

        SessionRequest? seen = null;
        host.IncomingApprovalHandler = (req, _) =>
        {
            seen = req;
            return Task.FromResult(new SessionApprovalResult(true, SessionPermissions.AllControl, hostNode.Security.GenerateSessionToken(), null));
        };
        host.StartListening(hostNode.Identity, port);

        using var client = clientNode.CreateLan();
        var frameTcs = new TaskCompletionSource<byte[]>();
        client.ScreenFrameReceived += (_, bytes) => frameTcs.TrySetResult(bytes);

        var requested = SessionPermissions.ViewScreen | SessionPermissions.MouseInput;
        var result = await client.ConnectAsync(clientNode.Identity, "ClientPC", "127.0.0.1", port, requested, expectedDeviceId: hostNode.Identity.DeviceId);
        Assert.True(result.Approved, result.Reason);
        Assert.Equal(ConnectionState.Connected, clientNode.Sessions.State);

        // Identity was verified and pinned on both sides; the host never grants more than requested.
        Assert.Equal(clientNode.Identity.DeviceId, seen!.RequesterDeviceId);
        Assert.Equal(clientNode.Identity.PublicKeyFingerprint, seen.SecurityCode);
        Assert.False(seen.IsKnownDevice);
        Assert.Equal(requested, result.GrantedPermissions);
        Assert.True(clientNode.Known.Items.ContainsKey(hostNode.Identity.DeviceId));
        for (int i = 0; i < 40 && !hostNode.Known.Items.ContainsKey(clientNode.Identity.DeviceId); i++) await Task.Delay(25);
        Assert.True(hostNode.Known.Items.ContainsKey(clientNode.Identity.DeviceId));
        Assert.Equal(requested, hostNode.Sessions.CurrentSession!.GrantedPermissions);

        var sampleFrame = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4 };
        await host.SendRawAsync(WireMessageType.ScreenFrame, sampleFrame);

        var received = await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(sampleFrame, received);

        await client.DisconnectAsync("Test done");
        await Task.Delay(150);
        Assert.Equal(ConnectionState.Idle, clientNode.Sessions.State);
    }

    [Fact]
    public async Task WireFraming_RejectsOversizedAndMalformedFrames()
    {
        using var ms = new MemoryStream();
        byte[] badHeader = new byte[5];
        badHeader[0] = (byte)WireMessageType.ScreenFrame;
        BinaryPrimitives.WriteInt32BigEndian(badHeader.AsSpan(1, 4), WireFraming.MaxPayloadBytes + 100);
        ms.Write(badHeader);
        ms.Position = 0;

        await Assert.ThrowsAsync<InvalidDataException>(() => WireFraming.ReadFrameAsync(ms));

        using var ms2 = new MemoryStream([250, 0, 0, 0, 0]); // Unknown type 250
        await Assert.ThrowsAsync<InvalidDataException>(() => WireFraming.ReadFrameAsync(ms2));
    }

    [Fact]
    public void StunParser_ParsesXorMappedAddress()
    {
        // RFC 5389 Binding Success Response with XOR-MAPPED-ADDRESS for 203.0.113.45:54321
        byte[] packet = new byte[32];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 12);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), 0x2112A442);

        // Attribute header: type 0x0020, len 8
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(20, 2), 0x0020);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(22, 2), 8);
        packet[24] = 0;
        packet[25] = 0x01; // IPv4
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26, 2), (ushort)(54321 ^ (0x2112A442 >> 16)));
        uint ipInt = BinaryPrimitives.ReadUInt32BigEndian([203, 0, 113, 45]) ^ 0x2112A442;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(28, 4), ipInt);

        var parsed = InternetDiagnosticsService.ParseStunMappedAddress(packet);
        Assert.Equal("203.0.113.45:54321", parsed);
    }

    [Fact]
    public void WebRtcPeerId_RoundTripsDeviceId()
    {
        var peerId = WebRtcPeerTransport.ToPeerId("482-910-334");
        Assert.Equal("myremote-482910334", peerId);
        Assert.Equal("482-910-334", WebRtcPeerTransport.FromPeerId(peerId));
    }
}
