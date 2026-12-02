using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Clipt.Services.Sync;

using Clipt.Models;

public sealed class GroupSyncService : IGroupSyncService, IDisposable
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PullInterval = TimeSpan.FromSeconds(60);

    // Encrypted with the sync key and parked on the server, so a wrong passphrase shows up at unlock
    // instead of as groups the other devices can't read
    private static readonly byte[] KeyCheckPlaintext = Encoding.UTF8.GetBytes("clipt-group-sync-key-check-v1");

    private readonly IClipboardGroupService _groupService;
    private readonly IGroupSyncApiClient _apiClient;
    private readonly IGroupSyncCrypto _crypto;
    private readonly IGroupSyncStateStore _stateStore;
    private readonly IGroupEntryBlobReader _blobReader;
    private readonly ISettingsService _settingsService;
    private readonly IAppLogger? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private GroupSyncState _state = new();
    private byte[]? _key;
    private Timer? _debounceTimer;
    private Timer? _pullTimer;
    private bool _subscribedToGroupsChanged;

    public GroupSyncService(
        IClipboardGroupService groupService,
        IGroupSyncApiClient apiClient,
        IGroupSyncCrypto crypto,
        IGroupSyncStateStore stateStore,
        IGroupEntryBlobReader blobReader,
        ISettingsService settingsService,
        IAppLogger? logger = null)
    {
        _groupService = groupService ?? throw new ArgumentNullException(nameof(groupService));
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _blobReader = blobReader ?? throw new ArgumentNullException(nameof(blobReader));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger;

        IsConfigured = !string.IsNullOrEmpty(_settingsService.LoadGroupSyncServerUrl())
            && !string.IsNullOrEmpty(_settingsService.LoadGroupSyncToken())
            && _settingsService.LoadGroupSyncEnabled();
    }

    public bool IsConfigured { get; private set; }
    public bool IsUnlocked => _key is not null;
    public DateTime? LastSuccessfulSyncUtc { get; private set; }
    public string? LastError { get; private set; }

    public event EventHandler? StatusChanged;

    public async Task EnableAsync(Uri serverUrl, string token, string passphrase, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        ArgumentException.ThrowIfNullOrEmpty(token);
        ArgumentException.ThrowIfNullOrEmpty(passphrase);

        _key = await DeriveAndVerifyKeyAsync(serverUrl, token, passphrase, cancellationToken).ConfigureAwait(false);

        _settingsService.SaveGroupSyncServerUrl(serverUrl.ToString());
        _settingsService.SaveGroupSyncToken(token);
        _settingsService.SaveGroupSyncEnabled(true);
        IsConfigured = true;

        _state = await _stateStore.LoadAsync().ConfigureAwait(false);
        EnsureSubscribedAndTimersRunning();

        await SyncNowAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UnlockAsync(string passphrase, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);

        string? url = _settingsService.LoadGroupSyncServerUrl();
        string? token = _settingsService.LoadGroupSyncToken();
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token))
            throw new InvalidOperationException("Sync has not been set up yet — call EnableAsync first.");

        _key = await DeriveAndVerifyKeyAsync(new Uri(url), token, passphrase, cancellationToken).ConfigureAwait(false);

        _state = await _stateStore.LoadAsync().ConfigureAwait(false);
        EnsureSubscribedAndTimersRunning();
    }

    public void Disable()
    {
        _settingsService.SaveGroupSyncEnabled(false);
        IsConfigured = false;
        _key = null;

        if (_subscribedToGroupsChanged)
        {
            _groupService.GroupsChanged -= OnGroupsChanged;
            _subscribedToGroupsChanged = false;
        }

        _debounceTimer?.Dispose();
        _debounceTimer = null;
        _pullTimer?.Dispose();
        _pullTimer = null;
    }

    public async Task SyncNowAsync(CancellationToken cancellationToken = default)
    {
        if (!IsUnlocked)
            return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // One bad group (missing file, can't decrypt) is reported and skipped, it doesn't stop the rest
            var problems = new List<string>();
            await PushDirtyGroupsAsync(problems, cancellationToken).ConfigureAwait(false);
            await PullRemoteChangesAsync(problems, cancellationToken).ConfigureAwait(false);
            LastSuccessfulSyncUtc = DateTime.UtcNow;
            LastError = problems.Count == 0 ? null : string.Join(Environment.NewLine, problems.Distinct());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = DescribeFailure(ex);
            throw;
        }
        finally
        {
            _gate.Release();
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task<IReadOnlyList<GroupSyncRestorableGroup>> GetRestorableGroupsAsync(CancellationToken cancellationToken = default)
    {
        byte[] key = _key ?? throw new InvalidOperationException("Unlock sync first.");

        IReadOnlyList<GroupSyncVersionInfo> history = await _apiClient.GetHistoryAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<GroupSyncRestorableGroup>();

        foreach (IGrouping<string, GroupSyncVersionInfo> versions in history.GroupBy(static v => v.GroupId))
        {
            List<GroupSyncVersionInfo> newestFirst = versions.OrderByDescending(static v => v.Version).ToList();
            ClipboardGroup? local = _groupService.Groups.FirstOrDefault(g => g.Id == versions.Key);

            // Deleted groups aren't on this PC any more, so their name has to come out of the server copy
            string name = local?.Name ?? "(unknown)";
            if (local is null)
            {
                try
                {
                    byte[] ciphertext = await _apiClient.GetHistoryVersionAsync(versions.Key, newestFirst[0].Version, cancellationToken).ConfigureAwait(false);
                    name = GroupSyncEnvelopeConverter.DeserializeFromBytes(_crypto.Decrypt(key, ciphertext)).Name;
                }
                catch (Exception ex) when (ex is CryptographicException or JsonException or HttpRequestException)
                {
                    name = "(can't be read with this passphrase)";
                }
            }

            result.Add(new GroupSyncRestorableGroup(versions.Key, name, local is not null, newestFirst));
        }

        return result
            .OrderBy(static g => g.IsOnThisPc)
            .ThenBy(static g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<GroupSyncVersionPreview> PreviewVersionAsync(string groupId, int version, CancellationToken cancellationToken = default)
    {
        byte[] key = _key ?? throw new InvalidOperationException("Unlock sync first.");

        byte[] ciphertext = await _apiClient.GetHistoryVersionAsync(groupId, version, cancellationToken).ConfigureAwait(false);
        GroupSyncEnvelope envelope = GroupSyncEnvelopeConverter.DeserializeFromBytes(_crypto.Decrypt(key, ciphertext));
        return new GroupSyncVersionPreview(envelope.Name, envelope.Entries.Select(static e => e.Name).ToList());
    }

    public async Task RestoreVersionAsync(string groupId, int version, CancellationToken cancellationToken = default)
    {
        byte[] key = _key ?? throw new InvalidOperationException("Unlock sync first.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<GroupSyncVersionInfo> history = await _apiClient.GetHistoryAsync(cancellationToken).ConfigureAwait(false);
            int current = history.Where(v => v.GroupId == groupId).Select(static v => v.Version).DefaultIfEmpty(0).Max();

            // Decrypt before pushing, so a copy this key can't open never goes back up as the live one
            byte[] ciphertext = await _apiClient.GetHistoryVersionAsync(groupId, version, cancellationToken).ConfigureAwait(false);
            GroupSyncEnvelope envelope = GroupSyncEnvelopeConverter.DeserializeFromBytes(_crypto.Decrypt(key, ciphertext));

            // The old copy goes back up as a brand new version, so every device picks it up
            int newVersion = await _apiClient.PushGroupAsync(groupId, ciphertext, current, cancellationToken).ConfigureAwait(false);

            (List<ArchivedGroupEntryInfo> entries, Dictionary<string, byte[]> blobs) = GroupSyncEnvelopeConverter.FromEnvelope(envelope);
            await _groupService.ApplyRemoteGroupAsync(
                groupId, envelope.Name, envelope.FolderId, envelope.CreatedUtc, entries, blobs).ConfigureAwait(false);

            _state.Groups[groupId] = new GroupSyncStateEntry
            {
                SyncedVersion = newVersion,
                ContentHash = GroupSyncEnvelopeConverter.ComputeContentHash(envelope),
            };
            await _stateStore.SaveAsync(_state).ConfigureAwait(false);
            _logger?.Info($"[GroupSync] restored group '{groupId}' from version {version} as version {newVersion}");
        }
        finally
        {
            _gate.Release();
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<byte[]> DeriveAndVerifyKeyAsync(Uri serverUrl, string token, string passphrase, CancellationToken cancellationToken)
    {
        _apiClient.Configure(serverUrl, token);
        GroupSyncKdfParams kdf = await _apiClient.GetKdfAsync(cancellationToken).ConfigureAwait(false);
        byte[] key = _crypto.DeriveKey(passphrase, kdf.Salt, kdf.TimeCost, kdf.MemoryCostKib, kdf.Parallelism);
        await VerifyKeyAsync(key, cancellationToken).ConfigureAwait(false);
        return key;
    }

    /// <summary>Throws <see cref="GroupSyncWrongPassphraseException"/> when the key doesn't match the one the other devices use.</summary>
    private async Task VerifyKeyAsync(byte[] key, CancellationToken cancellationToken)
    {
        byte[]? check;
        try
        {
            check = await _apiClient.GetKeyCheckAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (GroupSyncServerOutdatedException)
        {
            _logger?.Warn("[GroupSync] server has no key check, the passphrase can't be verified until it's updated");
            return;
        }

        if (check is null)
        {
            // Fresh server, or one from before key checks. Anything already up there was encrypted
            // with the real key, so the passphrase has to open it before it gets to set the check
            if (!await KeyOpensAnyExistingGroupAsync(key, cancellationToken).ConfigureAwait(false))
                throw new GroupSyncWrongPassphraseException();

            try
            {
                await _apiClient.SetKeyCheckAsync(_crypto.Encrypt(key, KeyCheckPlaintext), cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (GroupSyncConflictException)
            {
                // Another device set it in the meantime, check against theirs
                check = await _apiClient.GetKeyCheckAsync(cancellationToken).ConfigureAwait(false);
                if (check is null)
                    return;
            }
        }

        if (!KeyOpensCheck(key, check))
            throw new GroupSyncWrongPassphraseException();
    }

    private bool KeyOpensCheck(byte[] key, byte[] check)
    {
        try
        {
            byte[]? plain = _crypto.Decrypt(key, check);
            return plain is not null && plain.AsSpan().SequenceEqual(KeyCheckPlaintext);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private async Task<bool> KeyOpensAnyExistingGroupAsync(byte[] key, CancellationToken cancellationToken)
    {
        GroupSyncPullResult existing = await _apiClient.PullGroupsAsync(0, cancellationToken).ConfigureAwait(false);
        List<byte[]> samples = existing.Groups
            .Where(static g => !g.Deleted && g.Ciphertext is not null)
            .Select(static g => g.Ciphertext!)
            .ToList();

        if (samples.Count == 0)
            return true;

        foreach (byte[] sample in samples)
        {
            try
            {
                _crypto.Decrypt(key, sample);
                return true;
            }
            catch (CryptographicException)
            {
            }
        }

        return false;
    }

    private static string DescribeFailure(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized } => "The sync server rejected the token.",
        HttpRequestException or TaskCanceledException => $"Couldn't reach the sync server ({ex.Message}).",
        _ => $"Sync failed: {ex.Message}",
    };

    private void EnsureSubscribedAndTimersRunning()
    {
        if (!_subscribedToGroupsChanged)
        {
            _groupService.GroupsChanged += OnGroupsChanged;
            _subscribedToGroupsChanged = true;
        }

        _pullTimer ??= new Timer(_ => RunBackgroundSync(), null, PullInterval, PullInterval);
    }

    private void OnGroupsChanged(object? sender, EventArgs e)
    {
        _debounceTimer?.Dispose();
        _debounceTimer = new Timer(_ => RunBackgroundSync(), null, DebounceDelay, Timeout.InfiniteTimeSpan);
    }

    private void RunBackgroundSync() => _ = RunBackgroundSyncAsync();

    private async Task RunBackgroundSyncAsync()
    {
        try
        {
            await SyncNowAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Nobody awaits a timer tick, anything not caught here would vanish. SyncNowAsync has
            // already put it in LastError for the popup to show
            _logger?.Warn($"[GroupSync] background sync failed — {ex.Message}");
        }
    }

    private async Task PushDirtyGroupsAsync(List<string> problems, CancellationToken cancellationToken)
    {
        foreach (ClipboardGroup group in _groupService.Groups.ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var blobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            try
            {
                foreach (ArchivedGroupEntryInfo entry in group.Entries)
                    blobs[entry.Id] = await _blobReader.ReadEntryBlobAsync(group.Id, entry.Id).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Never upload a group with clips missing, the server copy is better than a broken one
                problems.Add($"Group \"{group.Name}\" wasn't uploaded, one of its saved clips can't be read ({ex.Message}).");
                continue;
            }

            GroupSyncEnvelope envelope = GroupSyncEnvelopeConverter.ToEnvelope(group, blobs);
            string hash = GroupSyncEnvelopeConverter.ComputeContentHash(envelope);

            if (_state.Groups.TryGetValue(group.Id, out GroupSyncStateEntry? existing) && existing.ContentHash == hash)
                continue;

            int basedOn = existing?.SyncedVersion ?? 0;
            byte[] ciphertext = _crypto.Encrypt(_key!, GroupSyncEnvelopeConverter.SerializeToBytes(envelope));

            int newVersion;
            try
            {
                newVersion = await _apiClient.PushGroupAsync(group.Id, ciphertext, basedOn, cancellationToken).ConfigureAwait(false);
            }
            catch (GroupSyncConflictException)
            {
                await PullRemoteChangesAsync(problems, cancellationToken).ConfigureAwait(false);
                basedOn = _state.Groups.TryGetValue(group.Id, out GroupSyncStateEntry? refreshed) ? refreshed.SyncedVersion : 0;

                try
                {
                    newVersion = await _apiClient.PushGroupAsync(group.Id, ciphertext, basedOn, cancellationToken).ConfigureAwait(false);
                }
                catch (GroupSyncConflictException)
                {
                    _logger?.Warn($"[GroupSync] push conflict persisted for group '{group.Id}' after one retry — will try again next cycle");
                    continue;
                }
            }

            _state.Groups[group.Id] = new GroupSyncStateEntry { SyncedVersion = newVersion, ContentHash = hash };
        }

        var localIds = new HashSet<string>(_groupService.Groups.Select(static g => g.Id), StringComparer.Ordinal);
        foreach (string staleId in _state.Groups.Keys.Where(id => !localIds.Contains(id)).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            int basedOn = _state.Groups[staleId].SyncedVersion;

            try
            {
                await _apiClient.DeleteGroupAsync(staleId, basedOn, cancellationToken).ConfigureAwait(false);
            }
            catch (GroupSyncConflictException)
            {
                _logger?.Warn($"[GroupSync] delete conflict for group '{staleId}' — will try again next cycle");
                continue;
            }

            _state.Groups.Remove(staleId);
        }

        await _stateStore.SaveAsync(_state).ConfigureAwait(false);
    }

    private async Task PullRemoteChangesAsync(List<string> problems, CancellationToken cancellationToken)
    {
        GroupSyncPullResult result = await _apiClient.PullGroupsAsync(_state.GlobalLastPulledVersion, cancellationToken).ConfigureAwait(false);
        int? firstFailedVersion = null;

        foreach (GroupSyncPulledGroup pulled in result.Groups)
        {
            if (await IsLocallyDirtyAsync(pulled.Id).ConfigureAwait(false))
                continue;

            if (pulled.Deleted)
            {
                if (_groupService.Groups.Any(g => g.Id == pulled.Id))
                    await _groupService.DeleteGroupAsync(pulled.Id).ConfigureAwait(false);

                _state.Groups.Remove(pulled.Id);
                continue;
            }

            GroupSyncEnvelope envelope;
            try
            {
                byte[] plaintext = _crypto.Decrypt(_key!, pulled.Ciphertext!);
                envelope = GroupSyncEnvelopeConverter.DeserializeFromBytes(plaintext);
                (List<ArchivedGroupEntryInfo> entries, Dictionary<string, byte[]> blobs) = GroupSyncEnvelopeConverter.FromEnvelope(envelope);

                await _groupService.ApplyRemoteGroupAsync(
                    pulled.Id, envelope.Name, envelope.FolderId, envelope.CreatedUtc, entries, blobs).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException
                or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                // Left as it is on this PC. The pull position stays before it so it's retried next time
                problems.Add(ex is CryptographicException
                    ? "A group on the server can't be decrypted with this passphrase, it was left alone. Restore an older version from Sync history if it's broken."
                    : $"A group from the server couldn't be applied, it was left alone ({ex.Message}).");
                _logger?.Warn($"[GroupSync] skipped pulled group '{pulled.Id}' v{pulled.Version} — {ex.Message}");
                firstFailedVersion = firstFailedVersion is null ? pulled.Version : Math.Min(firstFailedVersion.Value, pulled.Version);
                continue;
            }

            _state.Groups[pulled.Id] = new GroupSyncStateEntry
            {
                SyncedVersion = pulled.Version,
                ContentHash = GroupSyncEnvelopeConverter.ComputeContentHash(envelope),
            };
        }

        long pulledUpTo = firstFailedVersion is null ? result.LatestVersion : Math.Min(result.LatestVersion, firstFailedVersion.Value - 1);
        _state.GlobalLastPulledVersion = Math.Max(_state.GlobalLastPulledVersion, pulledUpTo);
        await _stateStore.SaveAsync(_state).ConfigureAwait(false);
    }

    private async Task<bool> IsLocallyDirtyAsync(string groupId)
    {
        ClipboardGroup? local = _groupService.Groups.FirstOrDefault(g => g.Id == groupId);
        if (local is null)
            return false;

        if (!_state.Groups.TryGetValue(groupId, out GroupSyncStateEntry? tracked))
            return true;

        var blobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (ArchivedGroupEntryInfo entry in local.Entries)
            blobs[entry.Id] = await _blobReader.ReadEntryBlobAsync(local.Id, entry.Id).ConfigureAwait(false);

        string currentHash = GroupSyncEnvelopeConverter.ComputeContentHash(GroupSyncEnvelopeConverter.ToEnvelope(local, blobs));
        return currentHash != tracked.ContentHash;
    }

    public void Dispose()
    {
        _debounceTimer?.Dispose();
        _pullTimer?.Dispose();
        _gate.Dispose();
    }
}
