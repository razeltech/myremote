using MyRemote.Core.Models;

namespace MyRemote.Core.Interfaces;

public interface IDeviceIdentityProvider
{
    Task<DeviceIdentity> GetOrCreateIdentityAsync(CancellationToken cancellationToken = default);
}

/// <summary>The local device's long-term signing key (private key never leaves this interface).</summary>
public interface IDeviceSigner
{
    /// <summary>X.509 SubjectPublicKeyInfo (DER) of the device key.</summary>
    byte[] PublicKeySpki { get; }
    byte[] Sign(ReadOnlySpan<byte> data);
}

/// <summary>Pinned public keys of devices we have connected with (trust on first use).</summary>
public interface IKnownPeersRepository
{
    Task<KnownPeer?> GetAsync(string deviceId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KnownPeer>> GetAllAsync(CancellationToken cancellationToken = default);
    Task UpsertAsync(KnownPeer peer, CancellationToken cancellationToken = default);
    Task DeleteAsync(string deviceId, CancellationToken cancellationToken = default);
}

public interface ISettingsRepository
{
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}

public interface ISessionHistoryRepository
{
    Task<IReadOnlyList<SessionHistoryEntry>> GetRecentAsync(int limit = 20, CancellationToken cancellationToken = default);
    Task<long> RecordStartAsync(SessionHistoryEntry entry, CancellationToken cancellationToken = default);
    Task RecordEndAsync(long id, DateTimeOffset endedAtUtc, string outcome, CancellationToken cancellationToken = default);
    Task DeleteDeviceAsync(string remoteDeviceId, CancellationToken cancellationToken = default);
}

public interface ISecurityService
{
    string GenerateSessionToken();
    bool ValidateSessionToken(string? expectedToken, string? providedToken);
    bool IsValidDeviceId(string? deviceId);
    string FormatDeviceId(string raw);
    bool CheckRateLimit(string sourceKey, int maxRequestsPerWindow = 5, int windowSeconds = 30);
    string ComputeSha256Hex(ReadOnlySpan<byte> data);
}

public interface ISessionManager
{
    ConnectionState State { get; }
    RemoteSession? CurrentSession { get; }
    event EventHandler<ConnectionState>? StateChanged;
    event EventHandler<RemoteSession?>? SessionChanged;

    bool TryTransitionTo(ConnectionState nextState);

    /// <summary>Atomically moves from <paramref name="expected"/> to <paramref name="next"/>; false if the current state differs.</summary>
    bool TryTransition(ConnectionState expected, ConnectionState next);
    void StartSession(RemoteSession session);
    void UpdatePermissions(SessionPermissions updatedPermissions);
    bool HasPermission(SessionPermissions permission);
    void EndSession(string reason = "Disconnected");
}
