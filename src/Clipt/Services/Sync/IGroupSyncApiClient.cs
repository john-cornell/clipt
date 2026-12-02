namespace Clipt.Services.Sync;

public interface IGroupSyncApiClient
{
    void Configure(Uri baseAddress, string bearerToken);

    Task<GroupSyncKdfParams> GetKdfAsync(CancellationToken cancellationToken = default);

    Task<GroupSyncPullResult> PullGroupsAsync(long since, CancellationToken cancellationToken = default);

    /// <summary>Throws <see cref="GroupSyncConflictException"/> on a 409 (based_on_version stale).</summary>
    Task<int> PushGroupAsync(string groupId, byte[] ciphertext, int basedOnVersion, CancellationToken cancellationToken = default);

    /// <summary>Throws <see cref="GroupSyncConflictException"/> on a 409 (based_on_version stale).</summary>
    Task<int> DeleteGroupAsync(string groupId, int basedOnVersion, CancellationToken cancellationToken = default);

    /// <summary>Null until some device has set it. Throws <see cref="GroupSyncServerOutdatedException"/> on a server without it.</summary>
    Task<byte[]?> GetKeyCheckAsync(CancellationToken cancellationToken = default);

    /// <summary>Write once. Throws <see cref="GroupSyncConflictException"/> if another device set it first.</summary>
    Task SetKeyCheckAsync(byte[] ciphertext, CancellationToken cancellationToken = default);

    /// <summary>Every kept version of every group, newest first within a group. Throws <see cref="GroupSyncServerOutdatedException"/> on an old server.</summary>
    Task<IReadOnlyList<GroupSyncVersionInfo>> GetHistoryAsync(CancellationToken cancellationToken = default);

    Task<byte[]> GetHistoryVersionAsync(string groupId, int version, CancellationToken cancellationToken = default);
}

public sealed record GroupSyncKdfParams(byte[] Salt, int TimeCost, int MemoryCostKib, int Parallelism);

public sealed record GroupSyncPullResult(IReadOnlyList<GroupSyncPulledGroup> Groups, long LatestVersion);

public sealed record GroupSyncPulledGroup(string Id, byte[]? Ciphertext, int Version, bool Deleted);

public sealed class GroupSyncConflictException() : Exception("The server has a newer version of this group.");

public sealed record GroupSyncVersionInfo(string GroupId, int Version, DateTime UpdatedUtc, bool Deleted, long SizeBytes);

public sealed class GroupSyncServerOutdatedException()
    : Exception("The sync server needs updating to support this (restore and passphrase checks).");

public sealed class GroupSyncWrongPassphraseException()
    : Exception("That passphrase doesn't match the one your other devices use.");
