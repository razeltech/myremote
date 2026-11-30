using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.Security;

namespace MyRemote.Network.Protocol;

/// <summary>Host → controller, first message on every channel: proves the host owns the key behind its Device ID.</summary>
public sealed record HostHelloPayload(
    string DeviceId,
    string PublicKey,
    string HostNonce,
    string Signature,
    int ProtocolVersion);

/// <summary>Host → controller, very first frame on a reverse (dial-back) TCP connection.</summary>
public sealed record ReverseHelloPayload(string Ticket);

/// <summary>A peer whose signature and self-certifying Device ID have been verified.</summary>
public sealed record VerifiedPeer(string DeviceId, byte[] Spki, string SecurityCode);

/// <summary>
/// Mutual, channel-bound device authentication.
/// <para>
/// Both sides sign a transcript that includes a <b>channel binding</b>: the TLS server certificate hash, or both
/// DTLS fingerprints from the WebRTC offer/answer. A man-in-the-middle (for example a malicious signaling server
/// swapping SDP) has to run two separate encrypted channels, so the bindings differ and verification fails.
/// </para>
/// Order: host sends HostHello → controller verifies, sends signed Hello (with the host's nonce) → host verifies.
/// </summary>
public static partial class SessionHandshake
{
    public const int MaxHandshakeFrameBytes = 8 * 1024;
    private const int NonceBytes = 32;

    /// <summary>A binding must name a real encrypted channel; an empty one would make the signature meaningless.</summary>
    public static bool IsUsableBinding(string? binding) =>
        binding is { Length: > 10 } && (binding.StartsWith("tls:", StringComparison.Ordinal) || binding.StartsWith("dtls:", StringComparison.Ordinal));

    public static HostHelloPayload CreateHostHello(IDeviceSigner signer, string hostDeviceId, string binding)
    {
        if (!IsUsableBinding(binding)) throw new InvalidOperationException("Refusing to sign without a channel binding.");
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(NonceBytes));
        var sig = signer.Sign(HostTranscript(binding, nonce, hostDeviceId));
        return new HostHelloPayload(hostDeviceId, Convert.ToBase64String(signer.PublicKeySpki), nonce, Convert.ToBase64String(sig), ProtocolInfo.CurrentVersion);
    }

    public static HelloPayload CreateHello(
        IDeviceSigner signer,
        string controllerDeviceId,
        string displayName,
        SessionPermissions requested,
        string binding,
        HostHelloPayload hostHello)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(NonceBytes));
        var transcript = ControllerTranscript(binding, hostHello.HostNonce, nonce, controllerDeviceId, hostHello.DeviceId, displayName, requested);
        return new HelloPayload(
            controllerDeviceId,
            displayName,
            requested,
            nonce,
            ProtocolInfo.CurrentVersion,
            Convert.ToBase64String(signer.PublicKeySpki),
            Convert.ToBase64String(signer.Sign(transcript)));
    }

    /// <summary>Controller side. <paramref name="expectedDeviceId"/> is the ID the user dialed (null for raw IP).</summary>
    public static (VerifiedPeer? Peer, string? Error) VerifyHostHello(HostHelloPayload? hh, string binding, string? expectedDeviceId)
    {
        if (hh is null) return (null, "Remote PC sent no identity.");
        if (!IsUsableBinding(binding)) return (null, "Encrypted channel could not be identified; connection blocked.");
        if (hh.ProtocolVersion != ProtocolInfo.CurrentVersion)
        {
            return (null, $"Version mismatch (remote protocol v{hh.ProtocolVersion}, yours v{ProtocolInfo.CurrentVersion}). Update MyRemote on both PCs.");
        }

        if (!TryDecode(hh.PublicKey, DeviceKeyCrypto.MaxSpkiBytes, out var spki) ||
            !TryDecode(hh.Signature, DeviceKeyCrypto.MaxSignatureBytes, out var sig) ||
            string.IsNullOrEmpty(hh.HostNonce) || hh.HostNonce.Length > 64)
        {
            return (null, "Remote PC sent a malformed identity.");
        }

        var derivedId = DeviceKeyCrypto.DeriveDeviceId(spki);
        if (!string.Equals(derivedId, hh.DeviceId, StringComparison.Ordinal))
        {
            return (null, "Remote PC's identity is forged (its key does not own the Device ID it claims). Connection blocked.");
        }

        if (expectedDeviceId is not null && !string.Equals(derivedId, expectedDeviceId, StringComparison.Ordinal))
        {
            return (null, $"Answered by a different device ({derivedId}) than the one you dialed ({expectedDeviceId}). Connection blocked.");
        }

        if (!DeviceKeyCrypto.Verify(spki, HostTranscript(binding, hh.HostNonce, hh.DeviceId), sig))
        {
            return (null, "Remote PC's signature is invalid: possible interception (man-in-the-middle). Connection blocked.");
        }

        return (new VerifiedPeer(derivedId, spki, DeviceKeyCrypto.SecurityCode(spki)), null);
    }

    /// <summary>Host side: verifies the controller's signed Hello against the nonce this host sent.</summary>
    public static (VerifiedPeer? Peer, string? Error) VerifyHello(HelloPayload? h, string binding, string hostNonce, string hostDeviceId)
    {
        if (h is null) return (null, "Requester sent no identity.");
        if (!IsUsableBinding(binding)) return (null, "Encrypted channel could not be identified; connection blocked.");
        if (h.ProtocolVersion != ProtocolInfo.CurrentVersion)
        {
            return (null, $"Version mismatch (host protocol v{ProtocolInfo.CurrentVersion}, yours v{h.ProtocolVersion}). Update MyRemote on both PCs.");
        }

        if (!TryDecode(h.PublicKey, DeviceKeyCrypto.MaxSpkiBytes, out var spki) ||
            !TryDecode(h.Signature, DeviceKeyCrypto.MaxSignatureBytes, out var sig) ||
            string.IsNullOrEmpty(h.Nonce) || h.Nonce.Length > 64 ||
            (h.DisplayName?.Length ?? 0) > 256)
        {
            return (null, "Requester sent a malformed identity.");
        }

        var derivedId = DeviceKeyCrypto.DeriveDeviceId(spki);
        if (!string.Equals(derivedId, h.DeviceId, StringComparison.Ordinal))
        {
            return (null, "Requester's identity is forged (key does not own the claimed Device ID).");
        }

        var transcript = ControllerTranscript(binding, hostNonce, h.Nonce, h.DeviceId, hostDeviceId, h.DisplayName ?? string.Empty, h.RequestedPermissions);
        if (!DeviceKeyCrypto.Verify(spki, transcript, sig))
        {
            return (null, "Requester's signature is invalid (possible interception).");
        }

        return (new VerifiedPeer(derivedId, spki, DeviceKeyCrypto.SecurityCode(spki)), null);
    }

    /// <summary>Binding for TLS channels: SHA-256 of the TLS server certificate.</summary>
    public static string TlsBinding(X509Certificate certificate) =>
        "tls:" + Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>
    /// Binding for WebRTC: both DTLS certificate fingerprints from the offer and answer SDP, sorted so both peers
    /// compute the same value. Returns null when an SDP carries no fingerprint (must be treated as failure).
    /// </summary>
    public static string? DtlsBinding(string? offerSdp, string? answerSdp)
    {
        var offerFp = ExtractFingerprints(offerSdp);
        var answerFp = ExtractFingerprints(answerSdp);
        if (offerFp.Count == 0 || answerFp.Count == 0) return null;
        var all = offerFp.Concat(answerFp).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal);
        return "dtls:" + string.Join('|', all);
    }

    internal static List<string> ExtractFingerprints(string? sdp)
    {
        if (string.IsNullOrEmpty(sdp)) return [];
        return FingerprintRegex().Matches(sdp)
            .Select(m => $"{m.Groups[1].Value.ToLowerInvariant()} {m.Groups[2].Value.ToUpperInvariant()}")
            .ToList();
    }

    private static byte[] HostTranscript(string binding, string hostNonce, string hostDeviceId) =>
        Encoding.UTF8.GetBytes($"MyRemote/handshake/v3/host\n{binding}\n{hostNonce}\n{hostDeviceId}");

    private static byte[] ControllerTranscript(
        string binding, string hostNonce, string controllerNonce, string controllerDeviceId, string hostDeviceId,
        string displayName, SessionPermissions requested) =>
        Encoding.UTF8.GetBytes(
            $"MyRemote/handshake/v3/controller\n{binding}\n{hostNonce}\n{controllerNonce}\n{controllerDeviceId}\n{hostDeviceId}\n{(int)requested}\n{displayName}");

    private static bool TryDecode(string? b64, int maxBytes, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(b64) || b64.Length > (maxBytes * 4 / 3) + 4) return false;
        try
        {
            bytes = Convert.FromBase64String(b64);
            return bytes.Length > 0 && bytes.Length <= maxBytes;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"a=fingerprint:(\S+)\s+([0-9A-Fa-f:]+)")]
    private static partial Regex FingerprintRegex();
}
