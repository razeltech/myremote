using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace MyRemote.Security;

/// <summary>
/// Device-key primitives: self-certifying Device IDs, human-comparable security codes, and signature checks.
/// </summary>
/// <remarks>
/// The 9-digit Device ID is derived from the device's public key with a deliberately slow hash
/// (PBKDF2-SHA256, <see cref="IdIterations"/> rounds). Anyone can verify that a key "owns" an ID, but finding a key
/// for a chosen ID needs ~10^9 slow hashes plus key generations, which costs days of GPU time per target. So an
/// attacker cannot simply register your client's ID on the public signaling server and impersonate it.
/// </remarks>
public static class DeviceKeyCrypto
{
    public const int IdIterations = 600_000;
    public const int MaxSpkiBytes = 200;
    public const int MaxSignatureBytes = 132;

    private static readonly byte[] IdSalt = Encoding.ASCII.GetBytes("MyRemote/DeviceId/v1");
    private static readonly ConcurrentDictionary<string, string> IdCache = new();

    public static ECDsa CreateKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>Derives the "XXX-XXX-XXX" Device ID owned by this public key (cached; first call ~0.2–0.5 s).</summary>
    public static string DeriveDeviceId(ReadOnlySpan<byte> spki)
    {
        var cacheKey = Convert.ToHexString(SHA256.HashData(spki));
        if (IdCache.TryGetValue(cacheKey, out var cached)) return cached;

        Span<byte> derived = stackalloc byte[8];
        Rfc2898DeriveBytes.Pbkdf2(spki, IdSalt, derived, IdIterations, HashAlgorithmName.SHA256);
        ulong value = BinaryPrimitives.ReadUInt64BigEndian(derived) % 1_000_000_000UL;
        var digits = value.ToString("D9");
        var id = $"{digits[..3]}-{digits[3..6]}-{digits[6..]}";

        if (IdCache.Count > 1024) IdCache.Clear();
        IdCache[cacheKey] = id;
        return id;
    }

    /// <summary>Short code people can read to each other to confirm they talk to the right PC, e.g. "8F3A-11C2-9D0E-4B77-A215".</summary>
    public static string SecurityCode(ReadOnlySpan<byte> spki)
    {
        var hex = Convert.ToHexString(SHA256.HashData(spki).AsSpan(0, 10));
        return string.Join('-', Enumerable.Range(0, 5).Select(i => hex.Substring(i * 4, 4)));
    }

    /// <summary>Verifies an ECDSA P-256 / SHA-256 signature (IEEE P1363 format). Never throws.</summary>
    public static bool Verify(ReadOnlySpan<byte> spki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (spki.Length == 0 || spki.Length > MaxSpkiBytes || signature.Length == 0 || signature.Length > MaxSignatureBytes)
        {
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out int read);
            if (read != spki.Length || ecdsa.KeySize != 256) return false;
            return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static byte[] Sign(ECDsa key, ReadOnlySpan<byte> data) =>
        key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
}
