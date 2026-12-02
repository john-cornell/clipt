using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Clipt.Models;
using Clipt.Native;

namespace Clipt.Services;

public sealed class ClipboardHistoryService : IClipboardHistoryService
{
    internal const int ContentHashLookback = 5;
    private const string PngFormatName = "PNG";

    private readonly ISettingsService _settingsService;
    private readonly IAppLogger _logger;
    private readonly ICliptPluginHost _pluginHost;
    private readonly string _historyDir;
    private readonly string _blobsDir;
    private readonly string _indexPath;
    private readonly string _groupsPath;
    private readonly string _groupsArchiveRoot;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<ClipboardHistoryEntry> _entries = [];
    private string? _clipboardSourceHistoryEntryId;
    private bool _disposed;
    private readonly IHistorySizeOverflowPrompt _overflowPrompt;
    private bool _skipSizeEvictionOnce;

    private static JsonSerializerOptions JsonOptions => CliptJsonOptions.Shared;

    public event EventHandler? EntriesChanged;

    public IReadOnlyList<ClipboardHistoryEntry> Entries => _entries.AsReadOnly();

    private int _suppressed;

    public bool IsSuppressed
    {
        get => Interlocked.CompareExchange(ref _suppressed, 0, 0) != 0;
        set => Interlocked.Exchange(ref _suppressed, value ? 1 : 0);
    }

    private int _clipboardStateStale;

    public bool IsClipboardStateStale
    {
        get => Interlocked.CompareExchange(ref _clipboardStateStale, 0, 0) != 0;
        private set => Interlocked.Exchange(ref _clipboardStateStale, value ? 1 : 0);
    }

    /// <summary>
    /// Marks the clipboard state stale (an external change we didn't capture into history) and
    /// raises <see cref="EntriesChanged"/> so the UI re-evaluates "current" for the top entry.
    /// No-op if already stale, so repeated externally-empty/filtered notifications don't spam refreshes.
    /// </summary>
    private void MarkClipboardStateStale()
    {
        if (IsClipboardStateStale)
            return;

        IsClipboardStateStale = true;
        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    public ClipboardHistoryService(
        ISettingsService settingsService,
        IAppLogger logger,
        IHistorySizeOverflowPrompt overflowPrompt,
        ICliptPluginHost pluginHost)
        : this(settingsService, logger, GetDefaultHistoryDirectory(), overflowPrompt, pluginHost)
    {
    }

    internal ClipboardHistoryService(
        ISettingsService settingsService,
        IAppLogger logger,
        string historyDirectory,
        IHistorySizeOverflowPrompt overflowPrompt,
        ICliptPluginHost pluginHost)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _overflowPrompt = overflowPrompt ?? throw new ArgumentNullException(nameof(overflowPrompt));
        _pluginHost = pluginHost ?? throw new ArgumentNullException(nameof(pluginHost));
        _historyDir = historyDirectory ?? throw new ArgumentNullException(nameof(historyDirectory));
        _blobsDir = Path.Combine(_historyDir, "blobs");
        _indexPath = Path.Combine(_historyDir, "index.json");
        _groupsPath = Path.Combine(_historyDir, "groups.json");
        _groupsArchiveRoot = Path.Combine(_historyDir, "groups");
    }

    public async Task LoadAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _entries.Clear();
            EnsureDirectoriesExist();

            if (!File.Exists(_indexPath))
                return;

            byte[] json;
            try
            {
                json = await File.ReadAllBytesAsync(_indexPath).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return;
            }

            IndexFile? index;
            try
            {
                index = JsonSerializer.Deserialize<IndexFile>(json, JsonOptions);
            }
            catch (JsonException)
            {
                return;
            }

            if (index?.Entries is null)
                return;

            foreach (var ie in index.Entries)
            {
                if (string.IsNullOrEmpty(ie.Id))
                    continue;

                _entries.Add(new ClipboardHistoryEntry
                {
                    Id = ie.Id,
                    Name = ie.Name ?? BuildDefaultNameFromIndex(ie),
                    TimestampUtc = ie.TimestampUtc,
                    SequenceNumber = ie.SequenceNumber,
                    OwnerProcess = ie.OwnerProcess ?? "(unknown)",
                    OwnerPid = ie.OwnerPid,
                    Summary = ie.Summary ?? string.Empty,
                    ContentType = ie.ContentType,
                    DataSizeBytes = ie.DataSizeBytes,
                    ContentHash = ie.ContentHash ?? string.Empty,
                });
            }
        }
        finally
        {
            _gate.Release();
        }

        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetClipboardSourceHistoryEntryId(string? entryId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _gate.Wait();
        try
        {
            _clipboardSourceHistoryEntryId = string.IsNullOrEmpty(entryId) ? null : entryId;
        }
        finally
        {
            _gate.Release();
        }

        // A non-null id means Clipt itself just wrote this entry to the clipboard, re-establishing
        // ground truth (e.g. a Restore/Force). A null id here means "give up", not "clipboard changed",
        // so it doesn't affect staleness either way.
        if (!string.IsNullOrEmpty(entryId) && IsClipboardStateStale)
        {
            IsClipboardStateStale = false;
            EntriesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task<HistoryAddResult> AddAsync(ClipboardSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (IsSuppressed)
        {
            if (_logger.Level >= AppLogLevel.Debug)
                _logger.Debug("AddAsync exit: IsSuppressed=true");
            return HistoryAddResult.SkippedSuppressed;
        }

        if (snapshot.Formats.Length == 0)
        {
            if (_logger.Level >= AppLogLevel.Debug)
                _logger.Debug("AddAsync exit: empty formats");
            MarkClipboardStateStale();
            return HistoryAddResult.SkippedEmptyFormats;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_logger.Level >= AppLogLevel.Debug)
                _logger.Debug($"AddAsync enter: {DescribeSnapshotDebug(snapshot)}");

            CliptPluginFilterResult filterResult = _pluginHost.EvaluateFilters(snapshot);
            if (!filterResult.Allow)
            {
                if (_logger.Level >= AppLogLevel.Debug)
                {
                    _logger.Debug(
                        $"AddAsync exit: blocked by plugin filter pluginId={filterResult.PluginId} reason={filterResult.Reason}");
                }

                // Deliberately does not mark clipboard state stale: blocked-owner writes (e.g. a
                // dictation helper) are intentionally invisible to Clipt and can be high-frequency —
                // see AddAsync_BlockedProcessName_DoesNotRaiseEvent.
                return HistoryAddResult.SkippedByPluginFilter;
            }

            ContentHashDetails contentHashDetails = ComputeContentHashDetails(snapshot);
            string contentHash = contentHashDetails.Hash;

            if (_entries.Count > 0 && _entries[0].SequenceNumber == snapshot.SequenceNumber)
            {
                LogDuplicateSuppressed(
                    $"History duplicate suppressed: reason=sequenceMatch seq={snapshot.SequenceNumber} contentHash={contentHash} hashKind={contentHashDetails.Kind}{FormatHashSourceSuffix(contentHashDetails)}",
                    contentHashDetails);
                if (_logger.Level >= AppLogLevel.Debug)
                {
                    _logger.Debug(
                        $"AddAsync exit: head id={_entries[0].Id} headSeq={_entries[0].SequenceNumber} headHash={_entries[0].ContentHash}");
                }

                return HistoryAddResult.SkippedDuplicate;
            }

            int lookback = Math.Min(_entries.Count, ContentHashLookback);
            for (int i = 0; i < lookback; i++)
            {
                if (_entries[i].ContentHash.Length > 0
                    && _entries[i].ContentHash == contentHash)
                {
                    LogDuplicateSuppressed(
                        $"History duplicate suppressed: reason=contentHashMatch lookbackIndex={i} contentHash={contentHash} hashKind={contentHashDetails.Kind}{FormatHashSourceSuffix(contentHashDetails)}",
                        contentHashDetails);
                    if (_logger.Level >= AppLogLevel.Debug)
                    {
                        _logger.Debug(
                            $"AddAsync exit: matched entry id={_entries[i].Id} seq={_entries[i].SequenceNumber} name={_entries[i].Name}");
                    }

                    return HistoryAddResult.SkippedDuplicate;
                }
            }

            if (TrySuppressDuplicateByUnicodeText(snapshot, contentHashDetails))
                return HistoryAddResult.SkippedDuplicate;

            ContentType newContentType = DetermineContentType(snapshot);

            var disabledTypes = _settingsService.LoadDisabledHistoryTypes();
            if (disabledTypes.Contains(newContentType))
            {
                if (_logger.Level >= AppLogLevel.Debug)
                    _logger.Debug($"AddAsync exit: content type {newContentType} disabled in settings");
                // Deliberately does not mark clipboard state stale: a disabled content type is a
                // standing user preference, not a transient external event — see
                // AddAsync_DisabledContentType_DoesNotRaiseEvent.
                return HistoryAddResult.SkippedDisabledContentType;
            }

            EnsureDirectoriesExist();

            byte[] blobData = SerializeSnapshot(snapshot);

            long maxSizeBytes = _settingsService.LoadMaxHistorySizeBytes();
            if (maxSizeBytes > 0)
            {
                long currentTotal = ComputeTotalSize();
                long incomingLen = blobData.LongLength;
                if (currentTotal + incomingLen > maxSizeBytes)
                {
                    HistorySizeOverflowMode overflowMode = _settingsService.LoadHistorySizeOverflowMode();
                    switch (overflowMode)
                    {
                        case HistorySizeOverflowMode.AllowOverLimit:
                            break;
                        case HistorySizeOverflowMode.AskEachTime:
                            HistorySizeOverflowAnswer answer = await _overflowPrompt
                                .PromptAsync(maxSizeBytes, currentTotal, incomingLen)
                                .ConfigureAwait(false);
                            switch (answer)
                            {
                                case HistorySizeOverflowAnswer.SkipIncoming:
                                    if (_logger.Level >= AppLogLevel.Debug)
                                        _logger.Debug("AddAsync exit: user skipped add (history over size limit)");
                                    MarkClipboardStateStale();
                                    return HistoryAddResult.SkippedUserOverflowPrompt;
                                case HistorySizeOverflowAnswer.AllowOverLimitOnce:
                                    _skipSizeEvictionOnce = true;
                                    break;
                                case HistorySizeOverflowAnswer.TrimOldest:
                                default:
                                    break;
                            }

                            break;
                        case HistorySizeOverflowMode.TrimOldest:
                        default:
                            break;
                    }
                }
            }

            string id = Guid.NewGuid().ToString("N");

            string blobPath = GetBlobPath(id);
            await File.WriteAllBytesAsync(blobPath, blobData).ConfigureAwait(false);

            var entry = new ClipboardHistoryEntry
            {
                Id = id,
                Name = BuildDefaultName(snapshot, newContentType),
                TimestampUtc = snapshot.Timestamp,
                SequenceNumber = snapshot.SequenceNumber,
                OwnerProcess = snapshot.OwnerProcessName,
                OwnerPid = snapshot.OwnerProcessId,
                Summary = BuildSummary(snapshot),
                ContentType = newContentType,
                DataSizeBytes = blobData.LongLength,
                ContentHash = contentHash,
            };

            _entries.Insert(0, entry);
            _clipboardSourceHistoryEntryId = null;
            IsClipboardStateStale = false;
            EnforceCaps();
            await WriteIndexAsync().ConfigureAwait(false);

            if (_logger.Level >= AppLogLevel.Debug)
            {
                _logger.Debug(
                    $"AddAsync added: id={id} seq={snapshot.SequenceNumber} type={newContentType} contentHash={contentHash} hashKind={contentHashDetails.Kind}{FormatHashSourceSuffix(contentHashDetails)} blobBytes={blobData.LongLength}");
            }

            EntriesChanged?.Invoke(this, EventArgs.Empty);
            return HistoryAddResult.Added;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(string entryId)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            int idx = _entries.FindIndex(e => e.Id == entryId);
            if (idx < 0)
                return;

            if (string.Equals(_clipboardSourceHistoryEntryId, entryId, StringComparison.Ordinal))
                _clipboardSourceHistoryEntryId = null;

            DeleteBlobQuietly(_entries[idx].Id);
            _entries.RemoveAt(idx);
            await WriteIndexAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RemoveByOwnerProcessAsync(string ownerProcessName)
    {
        ArgumentException.ThrowIfNullOrEmpty(ownerProcessName);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync().ConfigureAwait(false);
        bool removedAny = false;
        try
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (!string.Equals(_entries[i].OwnerProcess, ownerProcessName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (string.Equals(_clipboardSourceHistoryEntryId, _entries[i].Id, StringComparison.Ordinal))
                    _clipboardSourceHistoryEntryId = null;

                DeleteBlobQuietly(_entries[i].Id);
                _entries.RemoveAt(i);
                removedAny = true;
            }

            if (removedAny)
                await WriteIndexAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (removedAny)
            EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RenameAsync(string entryId, string newName)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryId);
        ArgumentNullException.ThrowIfNull(newName);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var entry = _entries.FirstOrDefault(e => e.Id == entryId);
            if (entry is null)
                return;

            entry.Name = newName;
            await WriteIndexAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task PromoteAsync(string entryId)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            int idx = _entries.FindIndex(e => e.Id == entryId);
            if (idx <= 0)
                return;

            var entry = _entries[idx];
            _entries.RemoveAt(idx);
            _entries.Insert(0, entry);
            await WriteIndexAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task MoveAsync(string entryId, int direction)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            int idx = _entries.FindIndex(e => e.Id == entryId);
            if (idx < 0)
                return;

            int newIdx = Math.Clamp(idx + direction, 0, _entries.Count - 1);
            if (newIdx == idx)
                return;

            var entry = _entries[idx];
            _entries.RemoveAt(idx);
            _entries.Insert(newIdx, entry);
            await WriteIndexAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task ClearAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await ClearAllEntriesUnderLockAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task ClearExceptMatchingContentHashAsync(string? contentHashHex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (string.IsNullOrEmpty(contentHashHex))
            {
                await ClearAllEntriesUnderLockAsync().ConfigureAwait(false);
            }
            else
            {
                string? boundId = _clipboardSourceHistoryEntryId;
                var toRemove = _entries
                    .Where(e =>
                        e.ContentHash != contentHashHex
                        && !(boundId is { Length: > 0 }
                            && string.Equals(e.Id, boundId, StringComparison.Ordinal)))
                    .ToList();
                foreach (var entry in toRemove)
                {
                    DeleteBlobQuietly(entry.Id);
                    _entries.Remove(entry);
                }

                await WriteIndexAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }

        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ClearAllEntriesUnderLockAsync()
    {
        _clipboardSourceHistoryEntryId = null;
        IsClipboardStateStale = false;

        foreach (var entry in _entries)
            DeleteBlobQuietly(entry.Id);

        _entries.Clear();
        await WriteIndexAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Clears history except entries matching the current clipboard payload (by content hash).
    /// When the clipboard has no formats, clears all history.
    /// </summary>
    public static async Task ClearHistoryMatchingCurrentClipboardAsync(
        IClipboardHistoryService historyService,
        IClipboardService clipboardService,
        nint hwnd)
    {
        ArgumentNullException.ThrowIfNull(historyService);
        ArgumentNullException.ThrowIfNull(clipboardService);

        var snapshot = clipboardService.CaptureSnapshot(hwnd);
        if (snapshot.Formats.Length == 0)
        {
            await historyService.ClearAsync().ConfigureAwait(false);
            return;
        }

        string hash = ComputeContentHash(snapshot);
        await historyService.ClearExceptMatchingContentHashAsync(hash).ConfigureAwait(false);
    }

    public async Task<ClipboardSnapshot?> RestoreAsync(string entryId)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var entry = _entries.FirstOrDefault(e => e.Id == entryId);
            if (entry is null)
                return null;

            string blobPath = GetBlobPath(entry.Id);
            if (!File.Exists(blobPath))
                return null;

            byte[] blobData = await File.ReadAllBytesAsync(blobPath).ConfigureAwait(false);
            try
            {
                return DeserializeSnapshot(blobData, entry);
            }
            catch (Exception ex) when (
                ex is InvalidDataException or EndOfStreamException or IOException)
            {
                return null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ReplaceTextAsync(string entryId, string newText)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryId);
        ArgumentNullException.ThrowIfNull(newText);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            int idx = _entries.FindIndex(e => e.Id == entryId);
            if (idx < 0)
                return false;

            ClipboardHistoryEntry old = _entries[idx];
            if (old.ContentType != ContentType.Text)
                return false;

            // The old blob is only needed to tell whether the name was still the auto one
            string? oldDefaultName = null;
            string blobPath = GetBlobPath(old.Id);
            if (File.Exists(blobPath))
            {
                try
                {
                    byte[] oldBlob = await File.ReadAllBytesAsync(blobPath).ConfigureAwait(false);
                    oldDefaultName = BuildDefaultName(DeserializeSnapshot(oldBlob, old), ContentType.Text);
                }
                catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException)
                {
                }
            }

            var edited = new ClipboardSnapshot
            {
                Timestamp = old.TimestampUtc,
                SequenceNumber = old.SequenceNumber,
                OwnerProcessName = old.OwnerProcess,
                OwnerProcessId = old.OwnerPid,
                Formats = BuildUnicodeTextFormats(newText),
            };

            EnsureDirectoriesExist();
            byte[] blobData = SerializeSnapshot(edited);
            await File.WriteAllBytesAsync(blobPath, blobData).ConfigureAwait(false);

            _entries[idx] = new ClipboardHistoryEntry
            {
                Id = old.Id,
                Name = old.Name == oldDefaultName ? BuildDefaultName(edited, ContentType.Text) : old.Name,
                TimestampUtc = old.TimestampUtc,
                SequenceNumber = old.SequenceNumber,
                OwnerProcess = old.OwnerProcess,
                OwnerPid = old.OwnerPid,
                Summary = BuildSummary(edited),
                ContentType = ContentType.Text,
                DataSizeBytes = blobData.LongLength,
                ContentHash = ComputeContentHash(edited),
            };

            await WriteIndexAsync().ConfigureAwait(false);
            if (_logger.Level >= AppLogLevel.Debug)
                _logger.Debug($"ReplaceTextAsync: id={entryId} blobBytes={blobData.LongLength}");
        }
        finally
        {
            _gate.Release();
        }

        EntriesChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>A text-only clip: just CF_UNICODETEXT, null terminated. Windows makes CF_TEXT etc from it on paste.</summary>
    internal static ImmutableArray<ClipboardFormatInfo> BuildUnicodeTextFormats(string text)
    {
        byte[] raw = Encoding.Unicode.GetBytes(text + "\0");
        return
        [
            new ClipboardFormatInfo
            {
                FormatId = ClipboardConstants.CF_UNICODETEXT,
                FormatName = "CF_UNICODETEXT",
                IsStandard = true,
                DataSize = raw.Length,
                Memory = new MemoryInfo("0x0", "0x0", raw.Length, []),
                RawData = raw,
            },
        ];
    }

    /// <summary>
    /// Formats a text edit throws away (HTML, RTF and so on), so the edit dialog can say so up front.
    /// The plain text variants Windows makes from CF_UNICODETEXT don't count.
    /// </summary>
    internal static IReadOnlyList<string> FormatsLostByTextEdit(ImmutableArray<ClipboardFormatInfo> formats) =>
        formats
            .Where(f => f.FormatId is not (ClipboardConstants.CF_UNICODETEXT or ClipboardConstants.CF_TEXT
                or ClipboardConstants.CF_OEMTEXT or ClipboardConstants.CF_LOCALE))
            .Select(f => f.FormatName)
            .ToList();

    internal static string? ExtractUnicodeText(ImmutableArray<ClipboardFormatInfo> formats)
    {
        ClipboardFormatInfo? unicode = formats.FirstOrDefault(f => f.FormatId == ClipboardConstants.CF_UNICODETEXT);
        return unicode is null ? null : DecodeUtf16Truncated(unicode.RawData, int.MaxValue);
    }

    public async Task RestoreGroupAsync(IReadOnlyList<string> entryIds, GroupRestoreMode mode)
    {
        ArgumentNullException.ThrowIfNull(entryIds);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            List<ClipboardHistoryEntry> resolved = ResolveGroupEntriesInOrder(entryIds);
            if (resolved.Count == 0)
                return;

            switch (mode)
            {
                case GroupRestoreMode.ClearAndRestore:
                    ApplyClearAndRestoreUnderLock(resolved);
                    break;
                case GroupRestoreMode.AddToTop:
                    ApplyAddToTopUnderLock(resolved);
                    break;
                case GroupRestoreMode.AddToBottom:
                    ApplyAddToBottomUnderLock(resolved);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
            }

            EnforceCaps();
            await WriteIndexAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    private List<ClipboardHistoryEntry> ResolveGroupEntriesInOrder(IReadOnlyList<string> entryIds)
    {
        var result = new List<ClipboardHistoryEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in entryIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                continue;

            ClipboardHistoryEntry? entry = _entries.FirstOrDefault(e => e.Id == id);
            if (entry is not null && File.Exists(GetBlobPath(entry.Id)))
            {
                result.Add(entry);
                continue;
            }

            ClipboardHistoryEntry? archivedEntry = TryMaterializeArchivedGroupEntryUnderLock(id);
            if (archivedEntry is not null)
                result.Add(archivedEntry);
        }

        return result;
    }

    private ClipboardHistoryEntry? TryMaterializeArchivedGroupEntryUnderLock(string archivedEntryId)
    {
        if (!File.Exists(_groupsPath))
            return null;

        GroupsFileDto? groupsFile;
        try
        {
            byte[] bytes = File.ReadAllBytes(_groupsPath);
            groupsFile = JsonSerializer.Deserialize<GroupsFileDto>(bytes, JsonOptions);
        }
        catch (IOException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }

        if (groupsFile?.Groups is null || groupsFile.Groups.Count == 0)
            return null;

        foreach (GroupDto group in groupsFile.Groups)
        {
            if (string.IsNullOrWhiteSpace(group.Id) || group.ArchivedEntries is null)
                continue;

            ArchivedGroupEntryDto? archived = group.ArchivedEntries
                .FirstOrDefault(a => a.Id == archivedEntryId);
            if (archived is null)
                continue;

            string sourceBlob = Path.Combine(_groupsArchiveRoot, group.Id, "blobs", archived.Id + ".bin");
            if (!File.Exists(sourceBlob))
                return null;

            byte[] blobData;
            try
            {
                blobData = File.ReadAllBytes(sourceBlob);
            }
            catch (IOException)
            {
                return null;
            }

            string newHistoryId = Guid.NewGuid().ToString("N");
            var provisionalEntry = new ClipboardHistoryEntry
            {
                Id = newHistoryId,
                Name = string.IsNullOrWhiteSpace(archived.Name) ? "Clip" : archived.Name,
                TimestampUtc = archived.TimestampUtc == default ? DateTime.UtcNow : archived.TimestampUtc,
                SequenceNumber = archived.SequenceNumber,
                OwnerProcess = string.IsNullOrWhiteSpace(archived.OwnerProcess) ? "(unknown)" : archived.OwnerProcess,
                OwnerPid = archived.OwnerPid,
                Summary = archived.Summary ?? string.Empty,
                ContentType = archived.ContentType,
                DataSizeBytes = blobData.LongLength,
                ContentHash = string.Empty,
            };

            ClipboardSnapshot deserializedFromBlob;
            try
            {
                deserializedFromBlob = DeserializeSnapshot(blobData, provisionalEntry);
            }
            catch (Exception ex) when (
                ex is InvalidDataException or EndOfStreamException or IOException)
            {
                return null;
            }

            string contentHash = ComputeContentHash(deserializedFromBlob);

            EnsureDirectoriesExist();
            string targetBlob = GetBlobPath(newHistoryId);
            try
            {
                File.WriteAllBytes(targetBlob, blobData);
            }
            catch (IOException)
            {
                return null;
            }

            return new ClipboardHistoryEntry
            {
                Id = newHistoryId,
                Name = provisionalEntry.Name,
                TimestampUtc = provisionalEntry.TimestampUtc,
                SequenceNumber = provisionalEntry.SequenceNumber,
                OwnerProcess = provisionalEntry.OwnerProcess,
                OwnerPid = provisionalEntry.OwnerPid,
                Summary = provisionalEntry.Summary,
                ContentType = provisionalEntry.ContentType,
                DataSizeBytes = blobData.LongLength,
                ContentHash = contentHash,
            };
        }

        return null;
    }

    private void ApplyClearAndRestoreUnderLock(List<ClipboardHistoryEntry> resolved)
    {
        var keepSet = new HashSet<string>(resolved.Select(e => e.Id), StringComparer.Ordinal);
        foreach (ClipboardHistoryEntry entry in _entries.ToList())
        {
            if (!keepSet.Contains(entry.Id))
                DeleteBlobQuietly(entry.Id);
        }

        _entries.Clear();
        foreach (ClipboardHistoryEntry e in resolved)
            _entries.Add(e);
    }

    private void ApplyAddToTopUnderLock(List<ClipboardHistoryEntry> resolved)
    {
        if (resolved.Count == 0)
            return;

        var resolvedSet = new HashSet<string>(resolved.Select(e => e.Id), StringComparer.Ordinal);
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (resolvedSet.Contains(_entries[i].Id))
                _entries.RemoveAt(i);
        }

        for (int i = resolved.Count - 1; i >= 0; i--)
            _entries.Insert(0, resolved[i]);
    }

    private void ApplyAddToBottomUnderLock(List<ClipboardHistoryEntry> resolved)
    {
        if (resolved.Count == 0)
            return;

        var resolvedSet = new HashSet<string>(resolved.Select(e => e.Id), StringComparer.Ordinal);
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (resolvedSet.Contains(_entries[i].Id))
                _entries.RemoveAt(i);
        }

        foreach (ClipboardHistoryEntry e in resolved)
            _entries.Add(e);
    }

    internal static string DescribeSnapshotDebug(ClipboardSnapshot snapshot)
    {
        var sb = new StringBuilder();
        sb.Append(
            $"seq={snapshot.SequenceNumber} utc={snapshot.Timestamp:O} owner={snapshot.OwnerProcessName} pid={snapshot.OwnerProcessId} hwnd=0x{snapshot.OwnerWindowHandle:X}");

        ContentHashDetails contentHashDetails = ComputeContentHashDetails(snapshot);
        sb.Append($" contentHash={contentHashDetails.Hash} hashKind={contentHashDetails.Kind}{FormatHashSourceSuffix(contentHashDetails)}");

        string aggregateHash = ComputeAggregateHash(snapshot);
        if (!string.Equals(aggregateHash, contentHashDetails.Hash, StringComparison.Ordinal))
            sb.Append($" aggregateHash={aggregateHash}");

        for (int i = 0; i < snapshot.Formats.Length; i++)
        {
            var f = snapshot.Formats[i];
            string fp = f.RawData.Length == 0
                ? "empty"
                : Convert.ToHexString(SHA256.HashData(f.RawData).AsSpan(0, 8));
            sb.Append(
                $" | fmt[{i}] id=0x{f.FormatId:X4} name={f.FormatName} rawLen={f.RawData.Length} sha256prefix={fp}");
        }

        return sb.ToString();
    }

    public static string ComputeContentHash(ClipboardSnapshot snapshot)
    {
        return ComputeContentHashDetails(snapshot).Hash;
    }

    private static ContentHashDetails ComputeContentHashDetails(ClipboardSnapshot snapshot)
    {
        if (snapshot.Formats.Length == 0)
            return new ContentHashDetails(string.Empty, "empty", null);

        if (TryGetCanonicalImageFormat(snapshot, out ClipboardFormatInfo? format))
        {
            return new ContentHashDetails(
                ComputeHashForPayload(format!.FormatId, format.RawData, "imageCanonical"),
                "imageCanonical",
                format.FormatName);
        }

        return new ContentHashDetails(ComputeAggregateHash(snapshot), "aggregate", null);
    }

    private static string ComputeAggregateHash(ClipboardSnapshot snapshot)
    {
        if (snapshot.Formats.Length == 0)
            return string.Empty;

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> idBytes = stackalloc byte[4];

        foreach (var fmt in snapshot.Formats
            .OrderBy(f => f.FormatId)
            .ThenBy(f => f.FormatName, StringComparer.Ordinal))
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(idBytes, fmt.FormatId);
            sha.AppendData(idBytes);

            if (fmt.RawData.Length > 0)
                sha.AppendData(fmt.RawData);
        }

        byte[] hash = sha.GetHashAndReset();
        return Convert.ToHexString(hash);
    }

    private static string ComputeHashForPayload(uint formatId, byte[] rawData, string scheme)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] schemeBytes = Encoding.ASCII.GetBytes(scheme);
        sha.AppendData(schemeBytes);

        Span<byte> idBytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(idBytes, formatId);
        sha.AppendData(idBytes);

        if (rawData.Length > 0)
            sha.AppendData(rawData);

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static bool TryGetCanonicalImageFormat(
        ClipboardSnapshot snapshot,
        out ClipboardFormatInfo? format)
    {
        format = snapshot.Formats.FirstOrDefault(f =>
            f.FormatId == ClipboardConstants.CF_DIBV5 && f.RawData.Length > 0);
        if (format is not null)
            return true;

        format = snapshot.Formats.FirstOrDefault(f =>
            f.FormatId == ClipboardConstants.CF_DIB && f.RawData.Length > 0);
        if (format is not null)
            return true;

        format = snapshot.Formats.FirstOrDefault(f =>
            f.FormatName == PngFormatName && f.RawData.Length > 0);
        return format is not null;
    }

    private static string FormatHashSourceSuffix(ContentHashDetails details) =>
        details.SourceFormatName is { Length: > 0 } sourceFormat
            ? $" sourceFormat={sourceFormat}"
            : string.Empty;

    private void LogDuplicateSuppressed(string message, ContentHashDetails details)
    {
        if (details.Kind == "imageCanonical")
            _logger.Warn(message);
        else if (_logger.Level >= AppLogLevel.Debug)
            _logger.Debug(message);
    }

    /// <summary>
    /// Live <see cref="CaptureSnapshot"/> often includes more formats (e.g. OEM, locale) than a stored
    /// blob, so <see cref="ComputeAggregateHash"/> can differ for the same text. Suppress a second
    /// history row by comparing <c>CF_UNICODETEXT</c> payloads.
    /// </summary>
    private bool TrySuppressDuplicateByUnicodeText(
        ClipboardSnapshot live,
        ContentHashDetails contentHashDetails)
    {
        if (!TryGetUnicodeRawData(live, out byte[]? liveUcs) || liveUcs is not { Length: > 0 })
            return false;

        if (_clipboardSourceHistoryEntryId is { Length: > 0 } boundId
            && TryUnicodeTextMatchesEntryBlob(liveUcs, boundId))
        {
            LogDuplicateSuppressed(
                $"History duplicate suppressed: reason=unicodeTextMatch boundEntryId={boundId} hashKind={contentHashDetails.Kind}{FormatHashSourceSuffix(contentHashDetails)}",
                contentHashDetails);
            if (_logger.Level >= AppLogLevel.Debug)
            {
                ClipboardHistoryEntry? be = _entries.FirstOrDefault(e => e.Id == boundId);
                if (be is not null)
                {
                    _logger.Debug(
                        $"AddAsync exit: unicodeTextMatch bound id={be.Id} name={be.Name}");
                }
            }

            return true;
        }

        int unicodeLookback = Math.Min(_entries.Count, ContentHashLookback);
        for (int i = 0; i < unicodeLookback; i++)
        {
            if (!TryUnicodeTextMatchesEntryBlob(liveUcs, _entries[i].Id))
                continue;

            LogDuplicateSuppressed(
                $"History duplicate suppressed: reason=unicodeTextMatch lookbackIndex={i} hashKind={contentHashDetails.Kind}{FormatHashSourceSuffix(contentHashDetails)}",
                contentHashDetails);
            if (_logger.Level >= AppLogLevel.Debug)
            {
                _logger.Debug(
                    $"AddAsync exit: unicodeTextMatch lookback id={_entries[i].Id} name={_entries[i].Name}");
            }

            return true;
        }

        return false;
    }

    private bool TryUnicodeTextMatchesEntryBlob(byte[] liveUcs, string entryId)
    {
        ClipboardHistoryEntry? entry = _entries.FirstOrDefault(e => e.Id == entryId);
        if (entry is null)
            return false;

        string blobPath = GetBlobPath(entryId);
        if (!File.Exists(blobPath))
            return false;

        byte[] blobData;
        try
        {
            blobData = File.ReadAllBytes(blobPath);
        }
        catch (IOException)
        {
            return false;
        }

        ClipboardSnapshot stored;
        try
        {
            stored = DeserializeSnapshot(blobData, entry);
        }
        catch (Exception ex) when (
            ex is InvalidDataException or EndOfStreamException or IOException)
        {
            return false;
        }

        if (!TryGetUnicodeRawData(stored, out byte[]? storedUcs) || storedUcs is not { Length: > 0 })
            return false;

        return UnicodeRawPayloadEquals(liveUcs, storedUcs);
    }

    private static bool TryGetUnicodeRawData(ClipboardSnapshot snapshot, out byte[]? raw)
    {
        var format = snapshot.Formats.FirstOrDefault(f => f.FormatId == ClipboardConstants.CF_UNICODETEXT);
        if (format is null || format.RawData.Length == 0)
        {
            raw = null;
            return false;
        }

        raw = format.RawData;
        return true;
    }

    private static bool UnicodeRawPayloadEquals(byte[] a, byte[] b) =>
        UnicodeRawPayloadEquals(a.AsSpan(), b.AsSpan());

    private static bool UnicodeRawPayloadEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        a = TrimTrailingNullBytes(a);
        b = TrimTrailingNullBytes(b);
        return a.SequenceEqual(b);
    }

    private static ReadOnlySpan<byte> TrimTrailingNullBytes(ReadOnlySpan<byte> s)
    {
        while (s.Length > 0 && s[s.Length - 1] == 0)
            s = s[..^1];

        return s;
    }

    private readonly record struct ContentHashDetails(
        string Hash,
        string Kind,
        string? SourceFormatName);

    private void EnforceCaps()
    {
        int maxEntries = _settingsService.LoadMaxHistoryEntries();
        long maxSizeBytes = _settingsService.LoadMaxHistorySizeBytes();
        HistorySizeOverflowMode overflowMode = _settingsService.LoadHistorySizeOverflowMode();

        while (_entries.Count > maxEntries)
        {
            var oldest = _entries[^1];
            DeleteBlobQuietly(oldest.Id);
            _entries.RemoveAt(_entries.Count - 1);
        }

        bool skipSizeEviction =
            maxSizeBytes <= 0
            || overflowMode == HistorySizeOverflowMode.AllowOverLimit
            || _skipSizeEvictionOnce;
        _skipSizeEvictionOnce = false;

        if (!skipSizeEviction)
        {
            while (_entries.Count > 1 && ComputeTotalSize() > maxSizeBytes)
            {
                var oldest = _entries[^1];
                DeleteBlobQuietly(oldest.Id);
                _entries.RemoveAt(_entries.Count - 1);
            }
        }
    }

    private long ComputeTotalSize()
    {
        long total = 0;
        foreach (var e in _entries)
            total += e.DataSizeBytes;
        return total;
    }

    private async Task WriteIndexAsync()
    {
        var indexFile = new IndexFile
        {
            Entries = _entries.Select(e => new IndexEntry
            {
                Id = e.Id,
                Name = e.Name,
                TimestampUtc = e.TimestampUtc,
                SequenceNumber = e.SequenceNumber,
                OwnerProcess = e.OwnerProcess,
                OwnerPid = e.OwnerPid,
                Summary = e.Summary,
                ContentType = e.ContentType,
                DataSizeBytes = e.DataSizeBytes,
                ContentHash = e.ContentHash,
            }).ToList(),
        };

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(indexFile, JsonOptions);

        string tmpPath = _indexPath + ".tmp";
        await File.WriteAllBytesAsync(tmpPath, json).ConfigureAwait(false);
        File.Move(tmpPath, _indexPath, overwrite: true);
    }

    internal static byte[] SerializeSnapshot(ClipboardSnapshot snapshot)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        writer.Write(snapshot.Formats.Length);

        foreach (var fmt in snapshot.Formats)
        {
            writer.Write(fmt.FormatId);

            byte[] nameBytes = Encoding.UTF8.GetBytes(fmt.FormatName);
            writer.Write(nameBytes.Length);
            writer.Write(nameBytes);

            writer.Write(fmt.IsStandard ? (byte)1 : (byte)0);

            writer.Write(fmt.RawData.Length);
            if (fmt.RawData.Length > 0)
                writer.Write(fmt.RawData);
        }

        writer.Flush();
        return ms.ToArray();
    }

    internal static ClipboardSnapshot DeserializeSnapshot(byte[] data, ClipboardHistoryEntry entry)
    {
        return new ClipboardSnapshot
        {
            Timestamp = entry.TimestampUtc,
            SequenceNumber = entry.SequenceNumber,
            OwnerProcessName = entry.OwnerProcess,
            OwnerProcessId = entry.OwnerPid,
            Formats = DeserializeFormats(data),
        };
    }

    /// <summary>
    /// Decodes just the format list from a serialized blob, without needing the owning
    /// <see cref="ClipboardHistoryEntry"/> metadata that <see cref="DeserializeSnapshot"/> requires.
    /// Used where only the raw clipboard formats are needed (e.g. deriving a display summary from a
    /// group-sync blob pulled from another device, which has no local history entry to attach).
    /// </summary>
    internal static ImmutableArray<ClipboardFormatInfo> DeserializeFormats(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

        int formatCount = reader.ReadInt32();
        if (formatCount < 0 || formatCount > 10_000)
            throw new InvalidDataException($"Invalid format count {formatCount} in history blob.");

        var builder = ImmutableArray.CreateBuilder<ClipboardFormatInfo>(formatCount);

        for (int i = 0; i < formatCount; i++)
        {
            uint formatId = reader.ReadUInt32();

            int nameLen = reader.ReadInt32();
            if (nameLen < 0 || nameLen > 1_000)
                throw new InvalidDataException($"Invalid format name length {nameLen} in history blob.");
            byte[] nameBytes = reader.ReadBytes(nameLen);
            string formatName = Encoding.UTF8.GetString(nameBytes);

            bool isStandard = reader.ReadByte() != 0;

            int rawLen = reader.ReadInt32();
            if (rawLen < 0)
                throw new InvalidDataException($"Negative raw data length {rawLen} in history blob.");
            byte[] rawData = rawLen > 0 ? reader.ReadBytes(rawLen) : [];

            builder.Add(new ClipboardFormatInfo
            {
                FormatId = formatId,
                FormatName = formatName,
                IsStandard = isStandard,
                DataSize = rawData.Length,
                Memory = new MemoryInfo("0x0", "0x0", rawData.Length, []),
                RawData = rawData,
            });
        }

        return builder.ToImmutable();
    }

    internal static ContentType DetermineContentType(ClipboardSnapshot snapshot)
    {
        if (snapshot.Formats.Length == 0)
            return ContentType.Empty;

        bool hasText = snapshot.Formats.Any(f => f.FormatId == ClipboardConstants.CF_UNICODETEXT);
        bool hasImage = snapshot.Formats.Any(f =>
            f.FormatId is ClipboardConstants.CF_DIB or ClipboardConstants.CF_DIBV5 or ClipboardConstants.CF_BITMAP);
        bool hasFiles = snapshot.Formats.Any(f => f.FormatId == ClipboardConstants.CF_HDROP);

        if (hasFiles) return ContentType.Files;
        if (hasImage) return ContentType.Image;
        if (hasText) return ContentType.Text;
        return ContentType.Other;
    }

    internal static string BuildSummary(ClipboardSnapshot snapshot) => BuildSummary(snapshot.Formats);

    /// <summary>Overload used where formats were decoded without an owning snapshot (see <see cref="DeserializeFormats"/>).</summary>
    internal static string BuildSummary(ImmutableArray<ClipboardFormatInfo> formats)
    {
        const int maxSummaryLength = 80;

        var unicodeFormat = formats
            .FirstOrDefault(f => f.FormatId == ClipboardConstants.CF_UNICODETEXT);

        if (unicodeFormat is not null && unicodeFormat.RawData.Length > 0)
        {
            string text = DecodeUtf16Truncated(unicodeFormat.RawData, maxSummaryLength + 1);
            string singleLine = text.ReplaceLineEndings(" ");
            if (singleLine.Length > maxSummaryLength)
                return string.Concat(singleLine.AsSpan(0, maxSummaryLength), "...");
            return singleLine;
        }

        var hdropFormat = formats
            .FirstOrDefault(f => f.FormatId == ClipboardConstants.CF_HDROP);

        if (hdropFormat is not null && hdropFormat.RawData.Length >= 20)
        {
            var names = ParseDropFileNames(hdropFormat.RawData);
            return FormatFileNames(names);
        }

        var dibv5 = formats.FirstOrDefault(f => f.FormatId == ClipboardConstants.CF_DIBV5);
        var dib = formats.FirstOrDefault(f => f.FormatId == ClipboardConstants.CF_DIB);
        ClipboardFormatInfo? imageFormat = dibv5 ?? dib;

        if (imageFormat is not null && imageFormat.RawData.Length >= 16)
        {
            string dims = ExtractImageDimensions(imageFormat.RawData);
            return dims.Length > 0 ? dims : "Image";
        }

        bool hasBitmap = formats.Any(f => f.FormatId == ClipboardConstants.CF_BITMAP);
        if (hasBitmap)
            return "Image";

        return $"{formats.Length} format(s)";
    }

    internal static string BuildDefaultName(ClipboardSnapshot snapshot, ContentType contentType)
    {
        const int maxNameLength = 40;

        switch (contentType)
        {
            case ContentType.Text:
                var unicodeFormat = snapshot.Formats
                    .FirstOrDefault(f => f.FormatId == ClipboardConstants.CF_UNICODETEXT);
                if (unicodeFormat is not null && unicodeFormat.RawData.Length > 0)
                {
                    string text = DecodeUtf16Truncated(unicodeFormat.RawData, maxNameLength + 1).Trim();
                    string firstLine = text.Split('\n', 2)[0].Trim();
                    if (firstLine.Length > maxNameLength)
                        return string.Concat(firstLine.AsSpan(0, maxNameLength), "\u2026");
                    return firstLine.Length > 0 ? firstLine : "Text clip";
                }
                return "Text clip";

            case ContentType.Image:
                var dibv5 = snapshot.Formats.FirstOrDefault(f => f.FormatId == ClipboardConstants.CF_DIBV5);
                var dib = snapshot.Formats.FirstOrDefault(f => f.FormatId == ClipboardConstants.CF_DIB);
                ClipboardFormatInfo? imageFormat = dibv5 ?? dib;
                if (imageFormat is not null && imageFormat.RawData.Length >= 16)
                {
                    string dims = ExtractImageDimensions(imageFormat.RawData);
                    if (dims.Length > 0)
                        return $"Image {dims}";
                }
                return "Image";

            case ContentType.Files:
                var hdropFormat = snapshot.Formats
                    .FirstOrDefault(f => f.FormatId == ClipboardConstants.CF_HDROP);
                if (hdropFormat is not null && hdropFormat.RawData.Length >= 20)
                {
                    var names = ParseDropFileNames(hdropFormat.RawData);
                    if (names.Count == 1)
                    {
                        string fileName = Path.GetFileName(names[0]);
                        return fileName.Length > 0 ? fileName : "File";
                    }
                    if (names.Count > 1)
                        return $"{names.Count} files";
                }
                return "File drop";

            default:
                return $"Clip ({snapshot.Formats.Length} format{(snapshot.Formats.Length == 1 ? "" : "s")})";
        }
    }

    private static string BuildDefaultNameFromIndex(IndexEntry ie)
    {
        return ie.ContentType switch
        {
            ContentType.Text => TruncateForName(ie.Summary) ?? "Text clip",
            ContentType.Image => ie.Summary is { Length: > 0 } s ? $"Image {s}" : "Image",
            ContentType.Files => ie.Summary is { Length: > 0 } s ? s : "File drop",
            _ => "Clip",
        };

        static string? TruncateForName(string? summary)
        {
            if (string.IsNullOrWhiteSpace(summary))
                return null;
            string firstLine = summary.Split('\n', 2)[0].Trim();
            if (firstLine.Length > 40)
                return string.Concat(firstLine.AsSpan(0, 40), "\u2026");
            return firstLine.Length > 0 ? firstLine : null;
        }
    }

    internal static List<string> ParseDropFileNames(byte[] data)
    {
        var names = new List<string>();
        if (data.Length < 20)
            return names;

        int fileOffset = BitConverter.ToInt32(data, 0);
        bool isWide = BitConverter.ToInt32(data, 16) != 0;

        if (fileOffset < 0 || fileOffset >= data.Length)
            return names;

        if (isWide)
        {
            int pos = fileOffset;
            while (pos + 1 < data.Length)
            {
                if (data[pos] == 0 && data[pos + 1] == 0)
                    break;

                int start = pos;
                while (pos + 1 < data.Length && !(data[pos] == 0 && data[pos + 1] == 0))
                    pos += 2;

                string path = Encoding.Unicode.GetString(data, start, pos - start);
                names.Add(path);
                pos += 2;
            }
        }
        else
        {
            int pos = fileOffset;
            while (pos < data.Length)
            {
                if (data[pos] == 0)
                    break;

                int start = pos;
                while (pos < data.Length && data[pos] != 0)
                    pos++;

                string path = Encoding.Default.GetString(data, start, pos - start);
                names.Add(path);
                pos++;
            }
        }

        return names;
    }

    internal static string FormatFileNames(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return "0 files";

        string firstName = Path.GetFileName(paths[0]);
        if (string.IsNullOrEmpty(firstName))
            firstName = paths[0];

        if (paths.Count == 1)
            return firstName;

        return $"{firstName} +{paths.Count - 1} more";
    }

    internal static string ExtractImageDimensions(byte[] dibData)
    {
        if (dibData.Length < 16)
            return string.Empty;

        int headerSize = BitConverter.ToInt32(dibData, 0);
        if (headerSize < 16)
            return string.Empty;

        int width = BitConverter.ToInt32(dibData, 4);
        int height = BitConverter.ToInt32(dibData, 8);

        if (height < 0)
            height = -height;

        if (width <= 0 || height <= 0 || width > 100_000 || height > 100_000)
            return string.Empty;

        return $"{width}\u00D7{height}";
    }

    internal static string DecodeUtf16Truncated(byte[] data, int maxChars)
    {
        int charCount = 0;
        int byteEnd = 0;

        for (int i = 0; i + 1 < data.Length; i += 2)
        {
            if (data[i] == 0 && data[i + 1] == 0)
                break;

            charCount++;
            byteEnd = i + 2;

            if (charCount >= maxChars)
                break;
        }

        if (byteEnd == 0)
            return string.Empty;

        return Encoding.Unicode.GetString(data, 0, byteEnd);
    }

    private void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(_historyDir);
        Directory.CreateDirectory(_blobsDir);
    }

    private string GetBlobPath(string id) => Path.Combine(_blobsDir, id + ".bin");

    private void DeleteBlobQuietly(string id)
    {
        try
        {
            string path = GetBlobPath(id);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string GetDefaultHistoryDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Clipt", "History");
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _gate.Dispose();
    }

    private sealed class IndexFile
    {
        public List<IndexEntry> Entries { get; set; } = [];
    }

    private sealed class IndexEntry
    {
        public string Id { get; set; } = string.Empty;
        public string? Name { get; set; }
        public DateTime TimestampUtc { get; set; }
        public uint SequenceNumber { get; set; }
        public string? OwnerProcess { get; set; }
        public int OwnerPid { get; set; }
        public string? Summary { get; set; }
        public ContentType ContentType { get; set; }
        public long DataSizeBytes { get; set; }
        public string? ContentHash { get; set; }
    }

    private sealed class GroupsFileDto
    {
        public List<GroupDto> Groups { get; set; } = [];
    }

    private sealed class GroupDto
    {
        public string Id { get; set; } = string.Empty;
        public List<ArchivedGroupEntryDto>? ArchivedEntries { get; set; }
    }

    private sealed class ArchivedGroupEntryDto
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public DateTime TimestampUtc { get; set; }
        public uint SequenceNumber { get; set; }
        public string OwnerProcess { get; set; } = string.Empty;
        public int OwnerPid { get; set; }
        public string Summary { get; set; } = string.Empty;
        public ContentType ContentType { get; set; }
        public string? ContentHash { get; set; }
    }
}
