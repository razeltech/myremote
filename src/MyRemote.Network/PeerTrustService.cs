using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.Network.Protocol;

namespace MyRemote.Network;

public enum PeerTrust
{
    /// <summary>Never seen before: identity verified cryptographically, but confirm the security code on first contact.</summary>
    New,
    /// <summary>Seen before with exactly this key.</summary>
    Known,
    /// <summary>Same Device ID, different key: impersonation attempt (or a forged ID). Always blocked.</summary>
    KeyMismatch
}

/// <summary>Trust-on-first-use pinning of verified device keys.</summary>
public sealed class PeerTrustService(IKnownPeersRepository repository)
{
    public async Task<PeerTrust> CheckAsync(VerifiedPeer peer, CancellationToken ct = default)
    {
        var known = await repository.GetAsync(peer.DeviceId, ct).ConfigureAwait(false);
        if (known is null) return PeerTrust.New;
        return string.Equals(known.PublicKeySpkiBase64, Convert.ToBase64String(peer.Spki), StringComparison.Ordinal)
            ? PeerTrust.Known
            : PeerTrust.KeyMismatch;
    }

    /// <summary>Pins the key (first contact) or refreshes last-seen. Call only after a session was accepted.</summary>
    public Task PinAsync(VerifiedPeer peer, string displayName, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        return repository.UpsertAsync(new KnownPeer(
            peer.DeviceId,
            Convert.ToBase64String(peer.Spki),
            peer.SecurityCode,
            displayName,
            now,
            now), ct);
    }

    public static string MismatchMessage(string deviceId) =>
        $"SECURITY WARNING: {deviceId} presented a different security key than before. This can mean someone is " +
        "impersonating that PC. The connection was blocked. If you are sure the device was legitimately reset, " +
        "remove it under Settings → Known devices and connect again.";
}
