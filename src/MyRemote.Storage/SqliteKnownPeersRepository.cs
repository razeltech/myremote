using Microsoft.Data.Sqlite;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;

namespace MyRemote.Storage;

public sealed class SqliteKnownPeersRepository(SqliteDatabase database) : IKnownPeersRepository
{
    public async Task<KnownPeer?> GetAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT device_id, public_key_spki, security_code, display_name, first_seen_utc, last_seen_utc FROM known_peers WHERE device_id = $id;";
        cmd.Parameters.AddWithValue("$id", deviceId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<KnownPeer>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT device_id, public_key_spki, security_code, display_name, first_seen_utc, last_seen_utc FROM known_peers ORDER BY last_seen_utc DESC;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<KnownPeer>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) list.Add(Read(reader));
        return list;
    }

    public async Task UpsertAsync(KnownPeer peer, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        // The pinned key is never overwritten here: a different key for the same ID must be rejected by the caller.
        cmd.CommandText = """
            INSERT INTO known_peers (device_id, public_key_spki, security_code, display_name, first_seen_utc, last_seen_utc)
            VALUES ($id, $key, $code, $name, $first, $last)
            ON CONFLICT(device_id) DO UPDATE SET display_name = excluded.display_name, last_seen_utc = excluded.last_seen_utc
            WHERE known_peers.public_key_spki = excluded.public_key_spki;
            """;
        cmd.Parameters.AddWithValue("$id", peer.DeviceId);
        cmd.Parameters.AddWithValue("$key", peer.PublicKeySpkiBase64);
        cmd.Parameters.AddWithValue("$code", peer.SecurityCode);
        cmd.Parameters.AddWithValue("$name", peer.DisplayName);
        cmd.Parameters.AddWithValue("$first", peer.FirstSeenUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$last", peer.LastSeenUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM known_peers WHERE device_id = $id;";
        cmd.Parameters.AddWithValue("$id", deviceId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static KnownPeer Read(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
        DateTimeOffset.Parse(r.GetString(4)), DateTimeOffset.Parse(r.GetString(5)));
}
