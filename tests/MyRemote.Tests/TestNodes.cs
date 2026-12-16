using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.Core.Services;
using MyRemote.Network;
using MyRemote.Network.Reverse;
using MyRemote.Security;

namespace MyRemote.Tests;

internal sealed class TestSigner : IDeviceSigner, IDisposable
{
    private readonly ECDsa _key = DeviceKeyCrypto.CreateKey();
    public TestSigner() => PublicKeySpki = _key.ExportSubjectPublicKeyInfo();
    public byte[] PublicKeySpki { get; }
    public byte[] Sign(ReadOnlySpan<byte> data) => DeviceKeyCrypto.Sign(_key, data);
    public void Dispose() => _key.Dispose();
}

internal sealed class InMemoryKnownPeers : IKnownPeersRepository
{
    public ConcurrentDictionary<string, KnownPeer> Items { get; } = new();

    public Task<KnownPeer?> GetAsync(string deviceId, CancellationToken ct = default) =>
        Task.FromResult(Items.TryGetValue(deviceId, out var p) ? p : null);

    public Task<IReadOnlyList<KnownPeer>> GetAllAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<KnownPeer>>(Items.Values.ToList());

    public Task UpsertAsync(KnownPeer peer, CancellationToken ct = default)
    {
        Items.AddOrUpdate(peer.DeviceId, peer, (_, old) => old.PublicKeySpkiBase64 == peer.PublicKeySpkiBase64 ? peer : old);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string deviceId, CancellationToken ct = default)
    {
        Items.TryRemove(deviceId, out _);
        return Task.CompletedTask;
    }
}

/// <summary>One simulated MyRemote installation (own key, own derived Device ID, own state).</summary>
internal sealed class TestNode : IDisposable
{
    public TestNode(string name, ILoggerFactory? loggers = null) : this(name, loggers, new TestSigner()) { }

    /// <summary>Same PC and key as <paramref name="other"/>, with separate session state.</summary>
    public TestNode(string name, TestNode other) : this(name, other.Loggers, other.Signer) { }

    private TestNode(string name, ILoggerFactory? loggers, TestSigner signer)
    {
        Loggers = loggers ?? NullLoggerFactory.Instance;
        Signer = signer;
        Sessions = new SessionManager(Loggers.CreateLogger<SessionManager>());
        Identity = new DeviceIdentity(
            DeviceKeyCrypto.DeriveDeviceId(Signer.PublicKeySpki), name, name, "Windows",
            DeviceKeyCrypto.SecurityCode(Signer.PublicKeySpki), DateTimeOffset.UtcNow);
        Trust = new PeerTrustService(Known);
    }

    public ILoggerFactory Loggers { get; }
    public TestSigner Signer { get; }
    public SessionManager Sessions { get; }
    public SecurityService Security { get; } = new();
    public InMemoryKnownPeers Known { get; } = new();
    public PeerTrustService Trust { get; }
    public DeviceIdentity Identity { get; }

    public RemotePeerTransport CreateLan() =>
        new(Sessions, Security, Signer, Trust, Loggers.CreateLogger<RemotePeerTransport>());

    /// <summary>Internet transport with UPnP disabled: tests never touch the real router.</summary>
    public WebRtcPeerTransport CreateInternet() =>
        new(Sessions, Security, Signer, Trust, new UpnpPortMapper(Loggers.CreateLogger<UpnpPortMapper>()) { Enabled = false },
            Loggers.CreateLogger<WebRtcPeerTransport>());

    public static int FreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public void Dispose() => Signer.Dispose();
}
