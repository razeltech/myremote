using System.Security.Cryptography;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;
using MyRemote.Security;

namespace MyRemote.Storage;

/// <summary>
/// Owns the local device identity: a persistent ECDSA P-256 key (private part encrypted with Windows DPAPI for the
/// current user) and the 9-digit Device ID derived from its public key.
/// </summary>
/// <remarks>
/// If the key cannot be decrypted (database copied to another PC or user), a new key and therefore a new Device ID
/// are created. That is intentional: a copied database must not clone a trusted identity.
/// </remarks>
public sealed class SqliteDeviceIdentityProvider(SqliteDatabase database) : IDeviceIdentityProvider, IDeviceSigner, IDisposable
{
    private static readonly byte[] DpapiEntropy = "MyRemote/device-key/v1"u8.ToArray();

    private readonly SemaphoreSlim _lock = new(1, 1);
    private DeviceIdentity? _cached;
    private ECDsa? _key;
    private byte[] _spki = [];

    public byte[] PublicKeySpki
    {
        get
        {
            EnsureLoaded();
            return _spki;
        }
    }

    public byte[] Sign(ReadOnlySpan<byte> data)
    {
        EnsureLoaded();
        return DeviceKeyCrypto.Sign(_key!, data);
    }

    private void EnsureLoaded()
    {
        if (_key is null)
        {
            GetOrCreateIdentityAsync().GetAwaiter().GetResult();
        }
    }

    public async Task<DeviceIdentity> GetOrCreateIdentityAsync(CancellationToken cancellationToken = default)
    {
        if (_cached is not null) return _cached;

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cached is not null) return _cached;

            await using var conn = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            string? displayName = null;
            DateTimeOffset? createdAt = null;
            await using (var select = conn.CreateCommand())
            {
                select.CommandText = "SELECT display_name, created_at_utc FROM device_identity WHERE id = 1;";
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    displayName = reader.GetString(0);
                    createdAt = DateTimeOffset.Parse(reader.GetString(1));
                }
            }

            ECDsa? key = null;
            await using (var selectKey = conn.CreateCommand())
            {
                selectKey.CommandText = "SELECT protected_pkcs8 FROM device_key WHERE id = 1;";
                if (await selectKey.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is byte[] protectedKey)
                {
                    key = TryUnprotectKey(protectedKey);
                }
            }

            bool newKey = key is null;
            if (key is null)
            {
                key = DeviceKeyCrypto.CreateKey();
                var protectedPkcs8 = ProtectedData.Protect(key.ExportPkcs8PrivateKey(), DpapiEntropy, DataProtectionScope.CurrentUser);
                await using var insertKey = conn.CreateCommand();
                insertKey.CommandText = """
                    INSERT INTO device_key (id, protected_pkcs8, created_at_utc) VALUES (1, $k, $c)
                    ON CONFLICT(id) DO UPDATE SET protected_pkcs8 = excluded.protected_pkcs8, created_at_utc = excluded.created_at_utc;
                    """;
                insertKey.Parameters.AddWithValue("$k", protectedPkcs8);
                insertKey.Parameters.AddWithValue("$c", DateTimeOffset.UtcNow.ToString("O"));
                await insertKey.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var spki = key.ExportSubjectPublicKeyInfo();
            var identity = new DeviceIdentity(
                DeviceId: DeviceKeyCrypto.DeriveDeviceId(spki),
                DisplayName: displayName ?? Environment.MachineName,
                MachineName: Environment.MachineName,
                OperatingSystem: Environment.OSVersion.VersionString,
                PublicKeyFingerprint: DeviceKeyCrypto.SecurityCode(spki),
                CreatedAtUtc: newKey || createdAt is null ? DateTimeOffset.UtcNow : createdAt.Value);

            await using (var upsert = conn.CreateCommand())
            {
                upsert.CommandText = """
                    INSERT INTO device_identity (id, device_id, display_name, machine_name, operating_system, public_key_fingerprint, created_at_utc)
                    VALUES (1, $deviceId, $displayName, $machineName, $os, $fingerprint, $created)
                    ON CONFLICT(id) DO UPDATE SET
                        device_id = excluded.device_id,
                        machine_name = excluded.machine_name,
                        operating_system = excluded.operating_system,
                        public_key_fingerprint = excluded.public_key_fingerprint,
                        created_at_utc = excluded.created_at_utc;
                    """;
                upsert.Parameters.AddWithValue("$deviceId", identity.DeviceId);
                upsert.Parameters.AddWithValue("$displayName", identity.DisplayName);
                upsert.Parameters.AddWithValue("$machineName", identity.MachineName);
                upsert.Parameters.AddWithValue("$os", identity.OperatingSystem);
                upsert.Parameters.AddWithValue("$fingerprint", identity.PublicKeyFingerprint);
                upsert.Parameters.AddWithValue("$created", identity.CreatedAtUtc.ToString("O"));
                await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            _key = key;
            _spki = spki;
            _cached = identity;
            return identity;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static ECDsa? TryUnprotectKey(byte[] protectedKey)
    {
        try
        {
            var pkcs8 = ProtectedData.Unprotect(protectedKey, DpapiEntropy, DataProtectionScope.CurrentUser);
            var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(pkcs8, out _);
            CryptographicOperations.ZeroMemory(pkcs8);
            return key.KeySize == 256 ? key : null;
        }
        catch (CryptographicException)
        {
            return null; // different user/PC, or corrupted: a fresh identity will be created
        }
    }

    public void Dispose()
    {
        _key?.Dispose();
        _lock.Dispose();
    }
}
