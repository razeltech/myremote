using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MyRemote.Core.Interfaces;
using MyRemote.Core.Models;

namespace MyRemote.Storage;

public sealed class SqliteSettingsRepository(SqliteDatabase database) : ISettingsRepository
{
    private const string SettingsKey = "app_settings_v1";
    private const string ProtectedPrefix = "dpapi:";
    private static readonly byte[] DpapiEntropy = "MyRemote/settings-secret/v1"u8.ToArray();

    /// <summary>Encrypts a secret for the current Windows user (DPAPI) so it is not readable from the database file.</summary>
    internal static string Protect(string secret) =>
        string.IsNullOrEmpty(secret)
            ? string.Empty
            : ProtectedPrefix + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), DpapiEntropy, DataProtectionScope.CurrentUser));

    internal static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
        {
            return stored; // legacy plain value (re-encrypted on next save)
        }

        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(stored[ProtectedPrefix.Length..]), DpapiEntropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return string.Empty;
        }
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $key;";
        cmd.Parameters.AddWithValue("$key", SettingsKey);

        var raw = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new AppSettings();
        }

        var settings = JsonSerializer.Deserialize<AppSettings>(raw) ?? new AppSettings();
        settings.TurnPassword = Unprotect(settings.TurnPassword);
        return settings;
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var json = JsonSerializer.Serialize(settings);
        // Store secrets encrypted; the in-memory AppSettings keeps the plain value.
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        dict[nameof(AppSettings.TurnPassword)] = JsonSerializer.SerializeToElement(Protect(settings.TurnPassword));
        json = JsonSerializer.Serialize(dict);
        await using var conn = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_settings (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$key", SettingsKey);
        cmd.Parameters.AddWithValue("$value", json);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
