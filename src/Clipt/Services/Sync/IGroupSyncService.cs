namespace Clipt.Services.Sync;

public interface IGroupSyncService
{
    /// <summary>True once a server URL + token have been saved (persists across app restarts).</summary>
    bool IsConfigured { get; }

    /// <summary>True once the passphrase has been entered this session and the key derived. Required before any sync can run.</summary>
    bool IsUnlocked { get; }

    DateTime? LastSuccessfulSyncUtc { get; }
    string? LastError { get; }

    /// <summary>
    /// First-time setup: saves the server URL + token, derives the key from the passphrase, and runs an initial sync.
    /// Throws <see cref="GroupSyncWrongPassphraseException"/> (saving nothing) when the passphrase doesn't match the other devices.
    /// </summary>
    Task EnableAsync(Uri serverUrl, string token, string passphrase, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-derives the key from the passphrase using the already-saved server URL + token (e.g. after an app restart).
    /// Throws <see cref="GroupSyncWrongPassphraseException"/> when the passphrase doesn't match the other devices.
    /// </summary>
    Task UnlockAsync(string passphrase, CancellationToken cancellationToken = default);

    /// <summary>Clears the saved server URL/token/enabled flag and the in-memory key. Sync stops until EnableAsync is called again.</summary>
    void Disable();

    /// <summary>Pushes any locally dirty groups, then pulls remote changes. No-op if not unlocked.</summary>
    Task SyncNowAsync(CancellationToken cancellationToken = default);

    /// <summary>Every group the server has history for, deleted ones first. Requires unlock and an up to date server.</summary>
    Task<IReadOnlyList<GroupSyncRestorableGroup>> GetRestorableGroupsAsync(CancellationToken cancellationToken = default);

    /// <summary>Decrypts one stored version to show what it held, without changing anything.</summary>
    Task<GroupSyncVersionPreview> PreviewVersionAsync(string groupId, int version, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts an old version back as the group's newest version on the server and on this PC, so the
    /// other devices pick it up on their next sync. Also brings a deleted group back.
    /// </summary>
    Task RestoreVersionAsync(string groupId, int version, CancellationToken cancellationToken = default);

    event EventHandler? StatusChanged;
}

public sealed record GroupSyncRestorableGroup(
    string Id,
    string Name,
    bool IsOnThisPc,
    IReadOnlyList<GroupSyncVersionInfo> VersionsNewestFirst);

public sealed record GroupSyncVersionPreview(string Name, IReadOnlyList<string> ClipNames);
