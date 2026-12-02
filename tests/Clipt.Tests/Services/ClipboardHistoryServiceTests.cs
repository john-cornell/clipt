using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using Clipt.Models;
using Clipt.Native;
using Clipt.Services;
using Moq;

namespace Clipt.Tests.Services;

public class ClipboardHistoryServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly Mock<ISettingsService> _settingsMock;
    private readonly Mock<IAppLogger> _loggerMock;
    private readonly Mock<IHistorySizeOverflowPrompt> _promptMock;
    private readonly Mock<ICliptPluginHost> _pluginHostMock;

    public ClipboardHistoryServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CliptTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _settingsMock = new Mock<ISettingsService>();
        _settingsMock.Setup(s => s.LoadMaxHistoryEntries()).Returns(10);
        _settingsMock.Setup(s => s.LoadMaxHistorySizeBytes()).Returns(100L * 1024 * 1024);
        _settingsMock.Setup(s => s.LoadHistorySizeOverflowMode()).Returns(HistorySizeOverflowMode.TrimOldest);
        _settingsMock.Setup(s => s.LoadDisabledHistoryTypes()).Returns(new HashSet<ContentType>());
        _loggerMock = new Mock<IAppLogger>();
        _loggerMock.Setup(l => l.Level).Returns(AppLogLevel.Off);
        _promptMock = new Mock<IHistorySizeOverflowPrompt>();
        _promptMock
            .Setup(p => p.PromptAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistorySizeOverflowAnswer.TrimOldest);
        _pluginHostMock = new Mock<ICliptPluginHost>();
        _pluginHostMock
            .Setup(h => h.EvaluateFilters(It.IsAny<ClipboardSnapshot>()))
            .Returns(CliptPluginFilterResult.Allowed);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException) { }
    }

    private ClipboardHistoryService CreateService() =>
        new(_settingsMock.Object, _loggerMock.Object, _tempDir, _promptMock.Object, _pluginHostMock.Object);

    private static ClipboardSnapshot CreateTextSnapshot(
        string text, uint seqNum = 1, DateTime? timestamp = null)
    {
        byte[] data = Encoding.Unicode.GetBytes(text + "\0");
        return new ClipboardSnapshot
        {
            Timestamp = timestamp ?? DateTime.UtcNow,
            SequenceNumber = seqNum,
            OwnerProcessName = "test",
            OwnerProcessId = 1,
            Formats = ImmutableArray.Create(new ClipboardFormatInfo
            {
                FormatId = ClipboardConstants.CF_UNICODETEXT,
                FormatName = "CF_UNICODETEXT",
                IsStandard = true,
                DataSize = data.Length,
                Memory = new MemoryInfo("0x0", "0x0", data.Length, []),
                RawData = data,
            }),
        };
    }

    /// <summary>
    /// Same Unicode text as <see cref="CreateTextSnapshot"/> but with an extra non-Unicode format so
    /// <see cref="ClipboardHistoryService.ComputeContentHash"/> (aggregate) differs from a minimal clip.
    /// </summary>
    private static ClipboardSnapshot CreateTextSnapshotWithExtraRawFormat(
        string text, uint seqNum = 1, DateTime? timestamp = null)
    {
        byte[] unicodeData = Encoding.Unicode.GetBytes(text + "\0");
        byte[] extra = [0xAB, 0xCD];
        return new ClipboardSnapshot
        {
            Timestamp = timestamp ?? DateTime.UtcNow,
            SequenceNumber = seqNum,
            OwnerProcessName = "test",
            OwnerProcessId = 1,
            Formats = ImmutableArray.Create(
                new ClipboardFormatInfo
                {
                    FormatId = ClipboardConstants.CF_UNICODETEXT,
                    FormatName = "CF_UNICODETEXT",
                    IsStandard = true,
                    DataSize = unicodeData.Length,
                    Memory = new MemoryInfo("0x0", "0x0", unicodeData.Length, []),
                    RawData = unicodeData,
                },
                new ClipboardFormatInfo
                {
                    FormatId = 0xC001,
                    FormatName = "CliptTestExtra",
                    IsStandard = false,
                    DataSize = extra.Length,
                    Memory = new MemoryInfo("0x0", "0x0", extra.Length, []),
                    RawData = extra,
                }),
        };
    }

    [Fact]
    public async Task AddAsync_PersistsToDisk()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Hello"));

        Assert.Single(svc.Entries);
        Assert.Equal("Hello", svc.Entries[0].Summary);

        string indexPath = Path.Combine(_tempDir, "index.json");
        Assert.True(File.Exists(indexPath));

        string blobPath = Path.Combine(_tempDir, "blobs", svc.Entries[0].Id + ".bin");
        Assert.True(File.Exists(blobPath));
    }

    [Fact]
    public async Task AddAsync_SkipsDuplicateSequenceNumber()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("First", seqNum: 42));
        await svc.AddAsync(CreateTextSnapshot("Second", seqNum: 42));

        Assert.Single(svc.Entries);
        Assert.Equal("First", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task AddAsync_DifferentSequenceNumbers_AddsBoth()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-10);
        await svc.AddAsync(CreateTextSnapshot("First", seqNum: 1, timestamp: t0));
        await svc.AddAsync(CreateTextSnapshot("Second", seqNum: 2, timestamp: t0.AddSeconds(3)));

        Assert.Equal(2, svc.Entries.Count);
        Assert.Equal("Second", svc.Entries[0].Summary);
        Assert.Equal("First", svc.Entries[1].Summary);
    }

    [Fact]
    public async Task AddAsync_SameUnicodeText_DifferentFormats_DoesNotDuplicate()
    {
        var minimal = CreateTextSnapshot("Hello", seqNum: 1);
        var rich = CreateTextSnapshotWithExtraRawFormat("Hello", seqNum: 2);

        Assert.NotEqual(
            ClipboardHistoryService.ComputeContentHash(minimal),
            ClipboardHistoryService.ComputeContentHash(rich));

        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(minimal);
        Assert.Single(svc.Entries);

        await svc.AddAsync(rich);
        Assert.Single(svc.Entries);
        Assert.Equal("Hello", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task AddAsync_EntryCountCap_EvictsOldest()
    {
        _settingsMock.Setup(s => s.LoadMaxHistoryEntries()).Returns(3);
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-30);
        for (uint i = 1; i <= 5; i++)
            await svc.AddAsync(CreateTextSnapshot($"Item{i}", seqNum: i,
                timestamp: t0.AddSeconds(i * 3)));

        Assert.Equal(3, svc.Entries.Count);
        Assert.Equal("Item5", svc.Entries[0].Summary);
        Assert.Equal("Item4", svc.Entries[1].Summary);
        Assert.Equal("Item3", svc.Entries[2].Summary);
    }

    [Fact]
    public async Task AddAsync_SizeCap_EvictsOldest()
    {
        _settingsMock.Setup(s => s.LoadMaxHistoryEntries()).Returns(100);
        _settingsMock.Setup(s => s.LoadMaxHistorySizeBytes()).Returns(200L);

        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-60);
        string largeText = new string('A', 50);
        for (uint i = 1; i <= 10; i++)
            await svc.AddAsync(CreateTextSnapshot(largeText + i, seqNum: i,
                timestamp: t0.AddSeconds(i * 3)));

        long totalSize = svc.Entries.Sum(e => e.DataSizeBytes);
        Assert.True(totalSize <= 200 || svc.Entries.Count == 1,
            $"Total size {totalSize} should be <= 200 or only 1 entry should remain");
    }

    [Fact]
    public async Task AddAsync_AllowOverLimit_DoesNotEvictForSize()
    {
        _settingsMock.Setup(s => s.LoadMaxHistoryEntries()).Returns(100);
        _settingsMock.Setup(s => s.LoadMaxHistorySizeBytes()).Returns(200L);
        _settingsMock.Setup(s => s.LoadHistorySizeOverflowMode()).Returns(HistorySizeOverflowMode.AllowOverLimit);

        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-60);
        string largeText = new string('A', 50);
        for (uint i = 1; i <= 10; i++)
            await svc.AddAsync(CreateTextSnapshot(largeText + i, seqNum: i,
                timestamp: t0.AddSeconds(i * 3)));

        Assert.Equal(10, svc.Entries.Count);
        Assert.True(svc.Entries.Sum(e => e.DataSizeBytes) > 200);
    }

    [Fact]
    public async Task AddAsync_AskMode_SkipIncoming_DoesNotPersist()
    {
        _settingsMock.Setup(s => s.LoadMaxHistoryEntries()).Returns(10);
        _settingsMock.Setup(s => s.LoadMaxHistorySizeBytes()).Returns(80L);
        _settingsMock.Setup(s => s.LoadHistorySizeOverflowMode()).Returns(HistorySizeOverflowMode.AskEachTime);
        _promptMock
            .Setup(p => p.PromptAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistorySizeOverflowAnswer.SkipIncoming);

        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot(new string('Z', 200), seqNum: 1));

        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task IsClipboardStateStale_DefaultsFalse()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        Assert.False(svc.IsClipboardStateStale);
    }

    [Fact]
    public async Task AddAsync_EmptyFormats_MarksClipboardStateStale()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("Something", seqNum: 1));

        await svc.AddAsync(ClipboardSnapshot.Empty);

        Assert.True(svc.IsClipboardStateStale);
    }

    [Fact]
    public async Task AddAsync_EmptyFormats_RaisesEntriesChangedOnceUntilResolved()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        int raisedCount = 0;
        svc.EntriesChanged += (_, _) => raisedCount++;

        await svc.AddAsync(ClipboardSnapshot.Empty);
        await svc.AddAsync(ClipboardSnapshot.Empty);
        await svc.AddAsync(ClipboardSnapshot.Empty);

        Assert.Equal(1, raisedCount);
    }

    [Fact]
    public async Task AddAsync_NewEntryAfterEmptyFormats_ClearsClipboardStateStale()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(ClipboardSnapshot.Empty);
        Assert.True(svc.IsClipboardStateStale);

        await svc.AddAsync(CreateTextSnapshot("Fresh copy", seqNum: 2));

        Assert.False(svc.IsClipboardStateStale);
    }

    [Fact]
    public async Task AddAsync_PluginFilterBlocked_DoesNotMarkClipboardStateStale()
    {
        _pluginHostMock
            .Setup(h => h.EvaluateFilters(It.IsAny<ClipboardSnapshot>()))
            .Returns(new CliptPluginFilterResult(false, "clipt.plugins.test", "blocked"));

        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("blocked clip"));

        Assert.False(svc.IsClipboardStateStale);
    }

    [Fact]
    public async Task AddAsync_DisabledContentType_DoesNotMarkClipboardStateStale()
    {
        _settingsMock.Setup(s => s.LoadDisabledHistoryTypes())
            .Returns(new HashSet<ContentType> { ContentType.Text });

        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Blocked", seqNum: 1));

        Assert.False(svc.IsClipboardStateStale);
    }

    [Fact]
    public async Task SetClipboardSourceHistoryEntryId_NonNullId_ClearsClipboardStateStale()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(ClipboardSnapshot.Empty);
        Assert.True(svc.IsClipboardStateStale);

        svc.SetClipboardSourceHistoryEntryId("some-entry-id");

        Assert.False(svc.IsClipboardStateStale);
    }

    [Fact]
    public async Task SetClipboardSourceHistoryEntryId_NullId_DoesNotClearClipboardStateStale()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(ClipboardSnapshot.Empty);
        Assert.True(svc.IsClipboardStateStale);

        svc.SetClipboardSourceHistoryEntryId(null);

        Assert.True(svc.IsClipboardStateStale);
    }

    [Fact]
    public async Task AddAsync_EmptySnapshot_IsIgnored()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(ClipboardSnapshot.Empty);

        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task LoadAsync_RestoresFromDisk()
    {
        string entryId;
        {
            using var svc1 = CreateService();
            await svc1.LoadAsync();
            await svc1.AddAsync(CreateTextSnapshot("Persisted"));
            entryId = svc1.Entries[0].Id;
        }

        using var svc2 = CreateService();
        await svc2.LoadAsync();

        Assert.Single(svc2.Entries);
        Assert.Equal(entryId, svc2.Entries[0].Id);
        Assert.Equal("Persisted", svc2.Entries[0].Summary);
    }

    [Fact]
    public async Task RestoreAsync_ReadsBlob_ReturnsSnapshot()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("Restore Me", seqNum: 7));

        var entry = svc.Entries[0];
        var restored = await svc.RestoreAsync(entry.Id);

        Assert.NotNull(restored);
        Assert.Equal(7u, restored.SequenceNumber);
        Assert.Single(restored.Formats);
        Assert.Equal(ClipboardConstants.CF_UNICODETEXT, restored.Formats[0].FormatId);

        string text = Encoding.Unicode.GetString(restored.Formats[0].RawData).TrimEnd('\0');
        Assert.Equal("Restore Me", text);
    }

    [Fact]
    public async Task RestoreAsync_UnknownId_ReturnsNull()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var result = await svc.RestoreAsync("nonexistent");
        Assert.Null(result);
    }

    [Fact]
    public async Task RemoveAsync_DeletesEntryAndBlob()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("ToDelete", seqNum: 1));

        string id = svc.Entries[0].Id;
        string blobPath = Path.Combine(_tempDir, "blobs", id + ".bin");
        Assert.True(File.Exists(blobPath));

        await svc.RemoveAsync(id);

        Assert.Empty(svc.Entries);
        Assert.False(File.Exists(blobPath));
    }

    [Fact]
    public async Task ClearAsync_RemovesAllEntriesAndBlobs()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-20);
        for (uint i = 1; i <= 3; i++)
            await svc.AddAsync(CreateTextSnapshot($"Item{i}", seqNum: i,
                timestamp: t0.AddSeconds(i * 3)));

        Assert.Equal(3, svc.Entries.Count);

        await svc.ClearAsync();

        Assert.Empty(svc.Entries);

        string blobsDir = Path.Combine(_tempDir, "blobs");
        var remaining = Directory.GetFiles(blobsDir, "*.bin");
        Assert.Empty(remaining);
    }

    [Fact]
    public async Task LoadAsync_CorruptIndex_StartsEmpty()
    {
        Directory.CreateDirectory(_tempDir);
        string indexPath = Path.Combine(_tempDir, "index.json");
        await File.WriteAllTextAsync(indexPath, "{{{{not json");

        using var svc = CreateService();
        await svc.LoadAsync();

        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task LoadAsync_MissingIndex_StartsEmpty()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task AddAsync_RaisesEntriesChanged()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        bool raised = false;
        svc.EntriesChanged += (_, _) => raised = true;

        await svc.AddAsync(CreateTextSnapshot("Event"));
        Assert.True(raised);
    }

    [Fact]
    public async Task ClearAsync_RaisesEntriesChanged()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("ToRemove", seqNum: 1));

        bool raised = false;
        svc.EntriesChanged += (_, _) => raised = true;

        await svc.ClearAsync();
        Assert.True(raised);
    }

    [Fact]
    public async Task ClearExceptMatchingContentHashAsync_KeepsMatchingEntriesAndDeletesOthers()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-20);
        await svc.AddAsync(CreateTextSnapshot("Keep", seqNum: 1, timestamp: t0));
        await svc.AddAsync(CreateTextSnapshot("RemoveA", seqNum: 2, timestamp: t0.AddSeconds(3)));
        await svc.AddAsync(CreateTextSnapshot("RemoveB", seqNum: 3, timestamp: t0.AddSeconds(6)));

        Assert.Equal(3, svc.Entries.Count);
        string keepHash = svc.Entries.First(e => e.Summary == "Keep").ContentHash;

        await svc.ClearExceptMatchingContentHashAsync(keepHash);

        Assert.Single(svc.Entries);
        Assert.Equal("Keep", svc.Entries[0].Summary);

        string blobsDir = Path.Combine(_tempDir, "blobs");
        Assert.Single(Directory.GetFiles(blobsDir, "*.bin"));
    }

    [Fact]
    public async Task ClearExceptMatchingContentHashAsync_EmptyString_ClearsAll()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("X", seqNum: 1));

        await svc.ClearExceptMatchingContentHashAsync(string.Empty);

        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task ClearExceptMatchingContentHashAsync_Null_ClearsAll()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("X", seqNum: 1));

        await svc.ClearExceptMatchingContentHashAsync(null!);

        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task ClearExceptMatchingContentHashAsync_KeepsClipboardSourceEntryWhenHashMismatches()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-20);
        await svc.AddAsync(CreateTextSnapshot("KeepByHash", seqNum: 1, timestamp: t0));
        await svc.AddAsync(CreateTextSnapshot("KeepByBound", seqNum: 2, timestamp: t0.AddSeconds(3)));
        await svc.AddAsync(CreateTextSnapshot("Remove", seqNum: 3, timestamp: t0.AddSeconds(6)));

        string hashKeepByHash = svc.Entries.First(e => e.Summary == "KeepByHash").ContentHash;
        string idBound = svc.Entries.First(e => e.Summary == "KeepByBound").Id;

        svc.SetClipboardSourceHistoryEntryId(idBound);

        await svc.ClearExceptMatchingContentHashAsync(hashKeepByHash);

        Assert.Equal(2, svc.Entries.Count);
        Assert.Contains(svc.Entries, e => e.Summary == "KeepByHash");
        Assert.Contains(svc.Entries, e => e.Summary == "KeepByBound");
        Assert.DoesNotContain(svc.Entries, e => e.Summary == "Remove");
    }

    [Fact]
    public async Task ClearAsync_ClearsClipboardSourceHistoryEntryId()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("A", seqNum: 1));

        string id = svc.Entries[0].Id;
        svc.SetClipboardSourceHistoryEntryId(id);

        await svc.ClearAsync();

        await svc.AddAsync(CreateTextSnapshot("B", seqNum: 2));
        await svc.AddAsync(CreateTextSnapshot("C", seqNum: 3));
        string hashB = svc.Entries.First(e => e.Summary == "B").ContentHash;

        await svc.ClearExceptMatchingContentHashAsync(hashB);

        Assert.Single(svc.Entries);
        Assert.Equal("B", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task AddAsync_NewInsert_ClearsClipboardSourceHistoryEntryId()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("First", seqNum: 1));

        string firstId = svc.Entries[0].Id;
        svc.SetClipboardSourceHistoryEntryId(firstId);

        await svc.AddAsync(CreateTextSnapshot("Second", seqNum: 2));

        string hashSecond = svc.Entries.First(e => e.Summary == "Second").ContentHash;

        await svc.ClearExceptMatchingContentHashAsync(hashSecond);

        Assert.Single(svc.Entries);
        Assert.Equal("Second", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task RemoveAsync_RemovingBoundEntry_AllowsClearExceptToDropFormerBound()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("Bound", seqNum: 1));
        await svc.AddAsync(CreateTextSnapshot("Other", seqNum: 2));

        string boundId = svc.Entries.First(e => e.Summary == "Bound").Id;
        string otherHash = svc.Entries.First(e => e.Summary == "Other").ContentHash;

        svc.SetClipboardSourceHistoryEntryId(boundId);
        await svc.RemoveAsync(boundId);

        await svc.ClearExceptMatchingContentHashAsync(otherHash);

        Assert.Single(svc.Entries);
        Assert.Equal("Other", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task RestoreGroupAsync_ClearAndRestore_KeepsOrderedEntries()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("A", seqNum: 1));
        await svc.AddAsync(CreateTextSnapshot("B", seqNum: 2));
        await svc.AddAsync(CreateTextSnapshot("C", seqNum: 3));

        string idC = svc.Entries[0].Id;
        string idB = svc.Entries[1].Id;
        string idA = svc.Entries[2].Id;

        await svc.RestoreGroupAsync(new[] { idB, idA }, GroupRestoreMode.ClearAndRestore);

        Assert.Equal(2, svc.Entries.Count);
        Assert.Equal(idB, svc.Entries[0].Id);
        Assert.Equal(idA, svc.Entries[1].Id);
    }

    [Fact]
    public async Task RestoreGroupAsync_ClearAndRestore_NoResolvedEntries_NoOp()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("A", seqNum: 1));
        await svc.AddAsync(CreateTextSnapshot("B", seqNum: 2));

        string idB = svc.Entries[0].Id;
        string idA = svc.Entries[1].Id;

        await svc.RestoreGroupAsync(["missing-1", "missing-2"], GroupRestoreMode.ClearAndRestore);

        Assert.Equal(2, svc.Entries.Count);
        Assert.Equal(idB, svc.Entries[0].Id);
        Assert.Equal(idA, svc.Entries[1].Id);
    }

    [Fact]
    public async Task RestoreGroupAsync_AddToTop_ReordersAndPrepends()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("A", seqNum: 1));
        await svc.AddAsync(CreateTextSnapshot("B", seqNum: 2));
        await svc.AddAsync(CreateTextSnapshot("C", seqNum: 3));

        string idC = svc.Entries[0].Id;
        string idB = svc.Entries[1].Id;
        string idA = svc.Entries[2].Id;

        await svc.RestoreGroupAsync(new[] { idA, idC }, GroupRestoreMode.AddToTop);

        Assert.Equal(3, svc.Entries.Count);
        Assert.Equal(idA, svc.Entries[0].Id);
        Assert.Equal(idC, svc.Entries[1].Id);
        Assert.Equal(idB, svc.Entries[2].Id);
    }

    [Fact]
    public async Task RestoreGroupAsync_AddToBottom_AppendsAfterRemaining()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("A", seqNum: 1));
        await svc.AddAsync(CreateTextSnapshot("B", seqNum: 2));
        await svc.AddAsync(CreateTextSnapshot("C", seqNum: 3));

        string idC = svc.Entries[0].Id;
        string idB = svc.Entries[1].Id;
        string idA = svc.Entries[2].Id;

        await svc.RestoreGroupAsync(new[] { idA, idB }, GroupRestoreMode.AddToBottom);

        Assert.Equal(3, svc.Entries.Count);
        Assert.Equal(idC, svc.Entries[0].Id);
        Assert.Equal(idA, svc.Entries[1].Id);
        Assert.Equal(idB, svc.Entries[2].Id);
    }

    [Fact]
    public async Task RestoreGroupAsync_ClearAndRestore_UsesArchivedGroupPayloadWhenLiveEntryMissing()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("Live", seqNum: 1));
        await svc.ClearAsync();

        string groupsPath = Path.Combine(_tempDir, "groups.json");
        string groupId = "group1";
        string archivedId = "arch1";
        string groupBlobDir = Path.Combine(_tempDir, "groups", groupId, "blobs");
        Directory.CreateDirectory(groupBlobDir);

        ClipboardSnapshot archivedSnapshot = CreateTextSnapshot("Archived payload", seqNum: 99);
        byte[] archivedBlob = ClipboardHistoryService.SerializeSnapshot(archivedSnapshot);
        await File.WriteAllBytesAsync(Path.Combine(groupBlobDir, archivedId + ".bin"), archivedBlob);

        string groupsJson = """
            {
              "groups": [
                {
                  "id": "group1",
                  "name": "Archived",
                  "createdUtc": "2026-01-01T00:00:00Z",
                  "entryIds": ["arch1"],
                  "archivedEntries": [
                    {
                      "id": "arch1",
                      "sourceEntryId": "old-id",
                      "name": "Archived clip",
                      "timestampUtc": "2026-01-01T00:00:00Z",
                      "sequenceNumber": 99,
                      "ownerProcess": "test",
                      "ownerPid": 1,
                      "summary": "Archived payload",
                      "contentType": 1,
                      "dataSizeBytes": 10,
                      "contentHash": "DEADBEEF"
                    }
                  ]
                }
              ]
            }
            """;
        await File.WriteAllTextAsync(groupsPath, groupsJson);

        await svc.RestoreGroupAsync([archivedId], GroupRestoreMode.ClearAndRestore);

        Assert.Single(svc.Entries);
        Assert.Equal("Archived clip", svc.Entries[0].Name);
        var restored = await svc.RestoreAsync(svc.Entries[0].Id);
        Assert.NotNull(restored);
        string text = Encoding.Unicode.GetString(restored.Formats[0].RawData).TrimEnd('\0');
        Assert.Equal("Archived payload", text);
    }

    [Fact]
    public async Task RestoreGroupAsync_MaterializedEntry_EmptyArchivedContentHash_AddAsync_DoesNotDuplicate()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("Live", seqNum: 1));
        await svc.ClearAsync();

        string groupsPath = Path.Combine(_tempDir, "groups.json");
        string groupId = "group1";
        string archivedId = "arch1";
        string groupBlobDir = Path.Combine(_tempDir, "groups", groupId, "blobs");
        Directory.CreateDirectory(groupBlobDir);

        ClipboardSnapshot archivedSnapshot = CreateTextSnapshot("Archived payload", seqNum: 99);
        byte[] archivedBlob = ClipboardHistoryService.SerializeSnapshot(archivedSnapshot);
        await File.WriteAllBytesAsync(Path.Combine(groupBlobDir, archivedId + ".bin"), archivedBlob);

        string expectedHash = ClipboardHistoryService.ComputeContentHash(archivedSnapshot);

        string groupsJson = """
            {
              "groups": [
                {
                  "id": "group1",
                  "name": "Archived",
                  "createdUtc": "2026-01-01T00:00:00Z",
                  "entryIds": ["arch1"],
                  "archivedEntries": [
                    {
                      "id": "arch1",
                      "sourceEntryId": "old-id",
                      "name": "My Named Item",
                      "timestampUtc": "2026-01-01T00:00:00Z",
                      "sequenceNumber": 99,
                      "ownerProcess": "test",
                      "ownerPid": 1,
                      "summary": "Archived payload",
                      "contentType": 1,
                      "dataSizeBytes": 10,
                      "contentHash": ""
                    }
                  ]
                }
              ]
            }
            """;
        await File.WriteAllTextAsync(groupsPath, groupsJson);

        await svc.RestoreGroupAsync([archivedId], GroupRestoreMode.ClearAndRestore);

        Assert.Single(svc.Entries);
        Assert.Equal("My Named Item", svc.Entries[0].Name);
        Assert.Equal(expectedHash, svc.Entries[0].ContentHash);

        await svc.AddAsync(CreateTextSnapshot("Archived payload", seqNum: 500));

        Assert.Single(svc.Entries);
        Assert.Equal("My Named Item", svc.Entries[0].Name);
        Assert.Equal(expectedHash, svc.Entries[0].ContentHash);
    }

    [Fact]
    public async Task ClearHistoryMatchingCurrentClipboardAsync_EmptyClipboard_CallsClearAsync()
    {
        var historyMock = new Mock<IClipboardHistoryService>();
        var clipboardMock = new Mock<IClipboardService>();
        clipboardMock.Setup(c => c.CaptureSnapshot(It.IsAny<nint>())).Returns(new ClipboardSnapshot
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = 1,
            OwnerProcessName = "test",
            OwnerProcessId = 1,
            Formats = ImmutableArray<ClipboardFormatInfo>.Empty,
        });

        await ClipboardHistoryService.ClearHistoryMatchingCurrentClipboardAsync(
            historyMock.Object,
            clipboardMock.Object,
            (nint)0);

        historyMock.Verify(h => h.ClearAsync(), Times.Once);
        historyMock.Verify(h => h.ClearExceptMatchingContentHashAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ClearHistoryMatchingCurrentClipboardAsync_WithData_CallsClearExceptMatching()
    {
        var snapshot = CreateTextSnapshot("ClipboardText", seqNum: 5);
        string hash = ClipboardHistoryService.ComputeContentHash(snapshot);

        var historyMock = new Mock<IClipboardHistoryService>();
        var clipboardMock = new Mock<IClipboardService>();
        clipboardMock.Setup(c => c.CaptureSnapshot(It.IsAny<nint>())).Returns(snapshot);

        await ClipboardHistoryService.ClearHistoryMatchingCurrentClipboardAsync(
            historyMock.Object,
            clipboardMock.Object,
            (nint)0);

        historyMock.Verify(h => h.ClearExceptMatchingContentHashAsync(hash), Times.Once);
        historyMock.Verify(h => h.ClearAsync(), Times.Never);
    }

    [Fact]
    public void SerializeDeserialize_RoundTrips()
    {
        var snapshot = CreateTextSnapshot("RoundTrip", seqNum: 42);
        byte[] blob = ClipboardHistoryService.SerializeSnapshot(snapshot);

        var entry = new ClipboardHistoryEntry
        {
            Id = "test",
            Name = "RoundTrip",
            TimestampUtc = snapshot.Timestamp,
            SequenceNumber = 42,
            OwnerProcess = "test",
            OwnerPid = 1,
            Summary = "RoundTrip",
            ContentType = ContentType.Text,
            DataSizeBytes = blob.Length,
        };

        var restored = ClipboardHistoryService.DeserializeSnapshot(blob, entry);

        Assert.Equal(42u, restored.SequenceNumber);
        Assert.Single(restored.Formats);
        Assert.Equal(ClipboardConstants.CF_UNICODETEXT, restored.Formats[0].FormatId);
        Assert.Equal("CF_UNICODETEXT", restored.Formats[0].FormatName);
        Assert.True(restored.Formats[0].IsStandard);
    }

    [Fact]
    public void DetermineContentType_Text()
    {
        var snapshot = CreateTextSnapshot("Hello");
        Assert.Equal(ContentType.Text, ClipboardHistoryService.DetermineContentType(snapshot));
    }

    [Fact]
    public void DetermineContentType_EmptyFormats()
    {
        Assert.Equal(ContentType.Empty, ClipboardHistoryService.DetermineContentType(ClipboardSnapshot.Empty));
    }

    [Fact]
    public void BuildSummary_TextSnapshot_ReturnsTextContent()
    {
        var snapshot = CreateTextSnapshot("Hello World");
        string summary = ClipboardHistoryService.BuildSummary(snapshot);
        Assert.Equal("Hello World", summary);
    }

    [Fact]
    public void BuildSummary_LongText_Truncates()
    {
        var snapshot = CreateTextSnapshot(new string('X', 200));
        string summary = ClipboardHistoryService.BuildSummary(snapshot);
        Assert.Equal(83, summary.Length);
        Assert.EndsWith("...", summary);
    }

    [Fact]
    public async Task Dispose_PreventsSubsequentOperations()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        svc.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            svc.AddAsync(CreateTextSnapshot("After dispose")));
    }

    [Fact]
    public async Task AddAsync_WhenSuppressed_DoesNotAddEntry()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        svc.IsSuppressed = true;
        await svc.AddAsync(CreateTextSnapshot("Suppressed", seqNum: 1));

        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task AddAsync_WhenSuppressed_DoesNotRaiseEvent()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        bool raised = false;
        svc.EntriesChanged += (_, _) => raised = true;

        svc.IsSuppressed = true;
        await svc.AddAsync(CreateTextSnapshot("Suppressed", seqNum: 1));

        Assert.False(raised);
    }

    [Fact]
    public async Task AddAsync_AfterSuppressionCleared_AddsNormally()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        svc.IsSuppressed = true;
        await svc.AddAsync(CreateTextSnapshot("Suppressed", seqNum: 1));

        svc.IsSuppressed = false;
        await svc.AddAsync(CreateTextSnapshot("NotSuppressed", seqNum: 2));

        Assert.Single(svc.Entries);
        Assert.Equal("NotSuppressed", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task AddAsync_DifferentSeqNum_SameContent_Rejected()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Hello", seqNum: 1));
        await svc.AddAsync(CreateTextSnapshot("Hello", seqNum: 2));

        Assert.Single(svc.Entries);
    }

    [Fact]
    public async Task AddAsync_SameContent_BeyondLookback_Accepted()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-60);
        await svc.AddAsync(CreateTextSnapshot("Repeat", seqNum: 1, timestamp: t0));

        for (uint i = 2; i <= (uint)ClipboardHistoryService.ContentHashLookback + 1; i++)
            await svc.AddAsync(CreateTextSnapshot($"Filler{i}", seqNum: i,
                timestamp: t0.AddSeconds(i * 3)));

        uint nextSeq = (uint)ClipboardHistoryService.ContentHashLookback + 2;
        await svc.AddAsync(CreateTextSnapshot("Repeat", seqNum: nextSeq,
            timestamp: t0.AddSeconds(nextSeq * 3)));

        Assert.Equal(ClipboardHistoryService.ContentHashLookback + 2, svc.Entries.Count);
        Assert.Equal("Repeat", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task AddAsync_ContentHash_PersistedAndRestoredOnLoad()
    {
        string hash;
        {
            using var svc1 = CreateService();
            await svc1.LoadAsync();
            await svc1.AddAsync(CreateTextSnapshot("HashTest", seqNum: 1));
            hash = svc1.Entries[0].ContentHash;
            Assert.False(string.IsNullOrEmpty(hash));
        }

        using var svc2 = CreateService();
        await svc2.LoadAsync();
        Assert.Equal(hash, svc2.Entries[0].ContentHash);
    }

    [Fact]
    public void ComputeContentHash_EmptySnapshot_ReturnsEmpty()
    {
        string hash = ClipboardHistoryService.ComputeContentHash(ClipboardSnapshot.Empty);
        Assert.Equal(string.Empty, hash);
    }

    [Fact]
    public void ComputeContentHash_SameContent_SameHash()
    {
        var a = CreateTextSnapshot("Identical", seqNum: 1);
        var b = CreateTextSnapshot("Identical", seqNum: 99);
        Assert.Equal(
            ClipboardHistoryService.ComputeContentHash(a),
            ClipboardHistoryService.ComputeContentHash(b));
    }

    [Fact]
    public void ComputeContentHash_DifferentContent_DifferentHash()
    {
        var a = CreateTextSnapshot("Alpha", seqNum: 1);
        var b = CreateTextSnapshot("Beta", seqNum: 1);
        Assert.NotEqual(
            ClipboardHistoryService.ComputeContentHash(a),
            ClipboardHistoryService.ComputeContentHash(b));
    }

    [Fact]
    public async Task IsSuppressed_ThreadSafety()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        bool observedTrue = false;

        var writer = Task.Run(() =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                svc.IsSuppressed = true;
                svc.IsSuppressed = false;
            }
        }, cts.Token);

        var reader = Task.Run(() =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                bool val = svc.IsSuppressed;
                if (val) observedTrue = true;
            }
        }, cts.Token);

        try { await Task.WhenAll(writer, reader); }
        catch (OperationCanceledException) { }

        Assert.True(observedTrue, "Reader should observe IsSuppressed=true at least once");
        Assert.False(svc.IsSuppressed, "IsSuppressed should be false after writer finishes");
    }

    [Fact]
    public async Task AddAsync_RapidDistinctSameType_KeepsBoth()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("First", seqNum: 1));
        Assert.Single(svc.Entries);

        await svc.AddAsync(CreateTextSnapshot("Second", seqNum: 2));
        Assert.Equal(2, svc.Entries.Count);
        Assert.Equal("Second", svc.Entries[0].Summary);
        Assert.Equal("First", svc.Entries[1].Summary);
    }

    [Fact]
    public async Task AddAsync_RapidDistinctDifferentType_KeepsBoth()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Text", seqNum: 1));

        var imageSnapshot = CreateImageSnapshot(seqNum: 2);
        await svc.AddAsync(imageSnapshot);

        Assert.Equal(2, svc.Entries.Count);
    }

    [Fact]
    public async Task AddAsync_IdenticalContent_RejectedByHash()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Same", seqNum: 1));
        await svc.AddAsync(CreateTextSnapshot("Same", seqNum: 2));

        Assert.Single(svc.Entries);
        Assert.Equal("Same", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task AddAsync_ImageSnapshotsWithVolatileMetadata_SuppressDuplicate()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var first = CreateSnippingToolLikeImageSnapshot(
            dataObjectBytes: [0x70, 0xD5, 0xC7, 0xCE, 0xC0, 0x02, 0xA8, 0x4B],
            dibBytes: BuildBitmapPayload(40, 357, 377, 0x11, 0x22, 0x33),
            dibv5Bytes: BuildBitmapPayload(124, 357, 377, 0x44, 0x55, 0x66),
            pngBytes: [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02, 0x03],
            seqNum: 3139);

        var second = CreateSnippingToolLikeImageSnapshot(
            dataObjectBytes: [0xAF, 0x55, 0x70, 0xF5, 0xA1, 0x81, 0x0B, 0x7A],
            dibBytes: BuildBitmapPayload(40, 357, 377, 0x11, 0x22, 0x33),
            dibv5Bytes: BuildBitmapPayload(124, 357, 377, 0x44, 0x55, 0x66),
            pngBytes: [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02, 0x03],
            seqNum: 3141);

        await svc.AddAsync(first);
        await svc.AddAsync(second);

        Assert.Single(svc.Entries);
        _loggerMock.Verify(l => l.Warn(It.Is<string>(msg =>
            msg.Contains("reason=contentHashMatch")
            && msg.Contains("hashKind=imageCanonical")
            && msg.Contains("sourceFormat=CF_DIBV5"))), Times.Once);
    }

    [Fact]
    public async Task AddAsync_DifferentCanonicalImages_AddsBoth()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateSnippingToolLikeImageSnapshot(
            dataObjectBytes: [0x01],
            dibBytes: BuildBitmapPayload(40, 320, 200, 0x01, 0x02, 0x03),
            dibv5Bytes: BuildBitmapPayload(124, 320, 200, 0x10, 0x20, 0x30),
            pngBytes: [0x89, 0x50, 0x4E, 0x47, 0x10],
            seqNum: 1));

        await svc.AddAsync(CreateSnippingToolLikeImageSnapshot(
            dataObjectBytes: [0x02],
            dibBytes: BuildBitmapPayload(40, 320, 200, 0x01, 0x02, 0x03),
            dibv5Bytes: BuildBitmapPayload(124, 320, 200, 0x99, 0x88, 0x77),
            pngBytes: [0x89, 0x50, 0x4E, 0x47, 0x10],
            seqNum: 2));

        Assert.Equal(2, svc.Entries.Count);
    }

    private static ClipboardSnapshot CreateImageSnapshot(uint seqNum = 1)
    {
        byte[] dibHeader = new byte[40];
        dibHeader[0] = 40; // biSize
        return new ClipboardSnapshot
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = seqNum,
            OwnerProcessName = "test",
            OwnerProcessId = 1,
            Formats = System.Collections.Immutable.ImmutableArray.Create(new ClipboardFormatInfo
            {
                FormatId = ClipboardConstants.CF_DIB,
                FormatName = "CF_DIB",
                IsStandard = true,
                DataSize = dibHeader.Length,
                Memory = new MemoryInfo("0x0", "0x0", dibHeader.Length, []),
                RawData = dibHeader,
            }),
        };
    }

    private static ClipboardSnapshot CreateSnippingToolLikeImageSnapshot(
        byte[] dataObjectBytes,
        byte[] dibBytes,
        byte[] dibv5Bytes,
        byte[] pngBytes,
        uint seqNum)
    {
        return new ClipboardSnapshot
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = seqNum,
            OwnerProcessName = "SnippingTool",
            OwnerProcessId = 1,
            Formats =
            [
                CreateFormat(0xC009, "DataObject", dataObjectBytes, isStandard: false),
                CreateFormat(ClipboardConstants.CF_BITMAP, "CF_BITMAP", [], isStandard: true),
                CreateFormat(0xC1B2, "PNG", pngBytes, isStandard: false),
                CreateFormat(0xC1D2, "CanUploadToCloudClipboard", [1, 0, 0, 0], isStandard: false),
                CreateFormat(0xC1D3, "CanIncludeInClipboardHistory", [1, 0, 0, 0], isStandard: false),
                CreateFormat(0xC013, "Ole Private Data", [0x0D, 0x0E, 0x0F], isStandard: false),
                CreateFormat(ClipboardConstants.CF_DIB, "CF_DIB", dibBytes, isStandard: true),
                CreateFormat(ClipboardConstants.CF_DIBV5, "CF_DIBV5", dibv5Bytes, isStandard: true),
            ],
        };
    }

    private static ClipboardFormatInfo CreateFormat(
        uint formatId,
        string formatName,
        byte[] rawData,
        bool isStandard)
    {
        return new ClipboardFormatInfo
        {
            FormatId = formatId,
            FormatName = formatName,
            IsStandard = isStandard,
            DataSize = rawData.Length,
            Memory = new MemoryInfo("0x0", "0x0", rawData.Length, []),
            RawData = rawData,
        };
    }

    private static byte[] BuildBitmapPayload(
        int headerSize,
        int width,
        int height,
        params byte[] tail)
    {
        byte[] payload = new byte[Math.Max(headerSize, 16) + tail.Length];
        BitConverter.TryWriteBytes(payload.AsSpan(0, 4), headerSize);
        BitConverter.TryWriteBytes(payload.AsSpan(4, 4), width);
        BitConverter.TryWriteBytes(payload.AsSpan(8, 4), height);

        if (tail.Length > 0)
            tail.CopyTo(payload, Math.Max(headerSize, 16));

        return payload;
    }

    private static ClipboardSnapshot CreateImageSnapshotWithDimensions(
        int width, int height, uint seqNum = 1)
    {
        byte[] dibHeader = new byte[40];
        BitConverter.TryWriteBytes(dibHeader.AsSpan(0, 4), 40);   // biSize
        BitConverter.TryWriteBytes(dibHeader.AsSpan(4, 4), width);  // biWidth
        BitConverter.TryWriteBytes(dibHeader.AsSpan(8, 4), height); // biHeight

        return new ClipboardSnapshot
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = seqNum,
            OwnerProcessName = "test",
            OwnerProcessId = 1,
            Formats = System.Collections.Immutable.ImmutableArray.Create(new ClipboardFormatInfo
            {
                FormatId = ClipboardConstants.CF_DIB,
                FormatName = "CF_DIB",
                IsStandard = true,
                DataSize = dibHeader.Length,
                Memory = new MemoryInfo("0x0", "0x0", dibHeader.Length, []),
                RawData = dibHeader,
            }),
        };
    }

    private static byte[] BuildHdropWide(params string[] paths)
    {
        const int headerSize = 20;
        using var ms = new MemoryStream();

        ms.Write(BitConverter.GetBytes(headerSize), 0, 4); // pFiles offset
        ms.Write(new byte[4], 0, 4);                       // pt.x
        ms.Write(new byte[4], 0, 4);                       // pt.y
        ms.Write(new byte[4], 0, 4);                       // fNC
        ms.Write(BitConverter.GetBytes(1), 0, 4);           // fWide = true

        foreach (var path in paths)
        {
            byte[] encoded = Encoding.Unicode.GetBytes(path);
            ms.Write(encoded, 0, encoded.Length);
            ms.Write(new byte[2], 0, 2); // null terminator (wide)
        }

        ms.Write(new byte[2], 0, 2); // double null terminator
        return ms.ToArray();
    }

    private static byte[] BuildHdropAnsi(params string[] paths)
    {
        const int headerSize = 20;
        using var ms = new MemoryStream();

        ms.Write(BitConverter.GetBytes(headerSize), 0, 4); // pFiles offset
        ms.Write(new byte[4], 0, 4);                       // pt.x
        ms.Write(new byte[4], 0, 4);                       // pt.y
        ms.Write(new byte[4], 0, 4);                       // fNC
        ms.Write(BitConverter.GetBytes(0), 0, 4);           // fWide = false

        foreach (var path in paths)
        {
            byte[] encoded = Encoding.Default.GetBytes(path);
            ms.Write(encoded, 0, encoded.Length);
            ms.WriteByte(0); // null terminator
        }

        ms.WriteByte(0); // double null terminator
        return ms.ToArray();
    }

    private static ClipboardSnapshot CreateFileDropSnapshot(byte[] hdropData, uint seqNum = 1)
    {
        return new ClipboardSnapshot
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = seqNum,
            OwnerProcessName = "test",
            OwnerProcessId = 1,
            Formats = System.Collections.Immutable.ImmutableArray.Create(new ClipboardFormatInfo
            {
                FormatId = ClipboardConstants.CF_HDROP,
                FormatName = "CF_HDROP",
                IsStandard = true,
                DataSize = hdropData.Length,
                Memory = new MemoryInfo("0x0", "0x0", hdropData.Length, []),
                RawData = hdropData,
            }),
        };
    }

    [Fact]
    public void BuildSummary_SingleFileHdrop_ReturnsFilename()
    {
        byte[] hdrop = BuildHdropWide(@"C:\Users\Test\Documents\report.pdf");
        var snapshot = CreateFileDropSnapshot(hdrop);
        string summary = ClipboardHistoryService.BuildSummary(snapshot);
        Assert.Equal("report.pdf", summary);
    }

    [Fact]
    public void BuildSummary_MultipleFilesHdrop_ReturnsFirstPlusCount()
    {
        byte[] hdrop = BuildHdropWide(
            @"C:\Photos\sunset.jpg",
            @"C:\Photos\mountain.png",
            @"C:\Photos\river.bmp");
        var snapshot = CreateFileDropSnapshot(hdrop);
        string summary = ClipboardHistoryService.BuildSummary(snapshot);
        Assert.Equal("sunset.jpg +2 more", summary);
    }

    [Fact]
    public void BuildSummary_ImageWithDimensions_ReturnsDimensionString()
    {
        var snapshot = CreateImageSnapshotWithDimensions(1920, 1080);
        string summary = ClipboardHistoryService.BuildSummary(snapshot);
        Assert.Equal("1920\u00D71080", summary);
    }

    [Fact]
    public void BuildSummary_ImageWithNegativeHeight_ReturnsAbsoluteDimensions()
    {
        var snapshot = CreateImageSnapshotWithDimensions(800, -600);
        string summary = ClipboardHistoryService.BuildSummary(snapshot);
        Assert.Equal("800\u00D7600", summary);
    }

    [Fact]
    public void BuildSummary_ImageWithZeroDimensions_FallsBackToImage()
    {
        var snapshot = CreateImageSnapshotWithDimensions(0, 0);
        string summary = ClipboardHistoryService.BuildSummary(snapshot);
        Assert.Equal("Image", summary);
    }

    [Fact]
    public void ParseDropFileNames_Wide_ParsesCorrectly()
    {
        byte[] hdrop = BuildHdropWide(
            @"C:\a.txt",
            @"D:\folder\b.doc");
        var names = ClipboardHistoryService.ParseDropFileNames(hdrop);
        Assert.Equal(2, names.Count);
        Assert.Equal(@"C:\a.txt", names[0]);
        Assert.Equal(@"D:\folder\b.doc", names[1]);
    }

    [Fact]
    public void ParseDropFileNames_Ansi_ParsesCorrectly()
    {
        byte[] hdrop = BuildHdropAnsi(@"C:\test.txt");
        var names = ClipboardHistoryService.ParseDropFileNames(hdrop);
        Assert.Single(names);
        Assert.Equal(@"C:\test.txt", names[0]);
    }

    [Fact]
    public void ParseDropFileNames_TooSmallData_ReturnsEmpty()
    {
        var names = ClipboardHistoryService.ParseDropFileNames(new byte[5]);
        Assert.Empty(names);
    }

    [Fact]
    public void ParseDropFileNames_InvalidOffset_ReturnsEmpty()
    {
        byte[] data = new byte[20];
        BitConverter.TryWriteBytes(data.AsSpan(0, 4), 9999); // offset beyond data
        var names = ClipboardHistoryService.ParseDropFileNames(data);
        Assert.Empty(names);
    }

    [Fact]
    public void ExtractImageDimensions_ValidHeader_ReturnsDimensions()
    {
        byte[] dib = new byte[40];
        BitConverter.TryWriteBytes(dib.AsSpan(0, 4), 40);
        BitConverter.TryWriteBytes(dib.AsSpan(4, 4), 2560);
        BitConverter.TryWriteBytes(dib.AsSpan(8, 4), 1440);
        string dims = ClipboardHistoryService.ExtractImageDimensions(dib);
        Assert.Equal("2560\u00D71440", dims);
    }

    [Fact]
    public void ExtractImageDimensions_NegativeHeight_ReturnsAbsoluteValue()
    {
        byte[] dib = new byte[40];
        BitConverter.TryWriteBytes(dib.AsSpan(0, 4), 40);
        BitConverter.TryWriteBytes(dib.AsSpan(4, 4), 100);
        BitConverter.TryWriteBytes(dib.AsSpan(8, 4), -200);
        string dims = ClipboardHistoryService.ExtractImageDimensions(dib);
        Assert.Equal("100\u00D7200", dims);
    }

    [Fact]
    public void ExtractImageDimensions_TooSmallData_ReturnsEmpty()
    {
        string dims = ClipboardHistoryService.ExtractImageDimensions(new byte[8]);
        Assert.Equal(string.Empty, dims);
    }

    [Fact]
    public void ExtractImageDimensions_ZeroDimensions_ReturnsEmpty()
    {
        byte[] dib = new byte[40];
        BitConverter.TryWriteBytes(dib.AsSpan(0, 4), 40);
        string dims = ClipboardHistoryService.ExtractImageDimensions(dib);
        Assert.Equal(string.Empty, dims);
    }

    [Fact]
    public void FormatFileNames_EmptyList_ReturnsZeroFiles()
    {
        string result = ClipboardHistoryService.FormatFileNames([]);
        Assert.Equal("0 files", result);
    }

    [Fact]
    public void FormatFileNames_SingleFile_ReturnsNameOnly()
    {
        string result = ClipboardHistoryService.FormatFileNames([@"C:\folder\readme.md"]);
        Assert.Equal("readme.md", result);
    }

    [Fact]
    public void FormatFileNames_MultipleFiles_ReturnsFirstPlusCount()
    {
        string result = ClipboardHistoryService.FormatFileNames([
            @"C:\a.txt", @"C:\b.txt", @"C:\c.txt"]);
        Assert.Equal("a.txt +2 more", result);
    }

    [Fact]
    public async Task AddAsync_DisabledContentType_SkipsEntry()
    {
        _settingsMock.Setup(s => s.LoadDisabledHistoryTypes())
            .Returns(new HashSet<ContentType> { ContentType.Text });

        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Blocked", seqNum: 1));

        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task AddAsync_EnabledContentType_AddsEntry()
    {
        _settingsMock.Setup(s => s.LoadDisabledHistoryTypes())
            .Returns(new HashSet<ContentType> { ContentType.Image });

        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Allowed", seqNum: 1));

        Assert.Single(svc.Entries);
        Assert.Equal("Allowed", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task AddAsync_DisabledImageType_SkipsImageEntry()
    {
        _settingsMock.Setup(s => s.LoadDisabledHistoryTypes())
            .Returns(new HashSet<ContentType> { ContentType.Image });

        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateImageSnapshot(seqNum: 1));

        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task AddAsync_DisabledContentType_DoesNotRaiseEvent()
    {
        _settingsMock.Setup(s => s.LoadDisabledHistoryTypes())
            .Returns(new HashSet<ContentType> { ContentType.Text });

        using var svc = CreateService();
        await svc.LoadAsync();

        bool raised = false;
        svc.EntriesChanged += (_, _) => raised = true;

        await svc.AddAsync(CreateTextSnapshot("Blocked", seqNum: 1));

        Assert.False(raised);
    }

    [Fact]
    public async Task RemoveByOwnerProcessAsync_RemovesMatchingEntries()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var wisprFirst = new ClipboardSnapshot
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = 1,
            OwnerProcessName = "Wispr Flow Helper",
            OwnerProcessId = 99,
            Formats = CreateTextSnapshot("Wispr text", seqNum: 1).Formats,
        };
        await svc.AddAsync(wisprFirst);
        var wisprSecond = new ClipboardSnapshot
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = 2,
            OwnerProcessName = "Wispr Flow Helper",
            OwnerProcessId = 99,
            Formats = CreateTextSnapshot("More wispr", seqNum: 2).Formats,
        };
        await svc.AddAsync(wisprSecond);
        await svc.AddAsync(CreateTextSnapshot("Mine", seqNum: 3));

        Assert.Equal(3, svc.Entries.Count);

        await svc.RemoveByOwnerProcessAsync("Wispr Flow Helper");

        Assert.Single(svc.Entries);
        Assert.Equal("Mine", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task AddAsync_PluginFilterBlocks_SkipsEntry()
    {
        _pluginHostMock
            .Setup(h => h.EvaluateFilters(It.IsAny<ClipboardSnapshot>()))
            .Returns(new CliptPluginFilterResult(false, "clipt.plugins.test", "blocked"));

        using var svc = CreateService();
        await svc.LoadAsync();

        HistoryAddResult result = await svc.AddAsync(CreateTextSnapshot("blocked clip"));

        Assert.Equal(HistoryAddResult.SkippedByPluginFilter, result);
        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task AddAsync_BlockedWindowClassPrefix_SkipsEntry()
    {
        _pluginHostMock
            .Setup(h => h.EvaluateFilters(It.IsAny<ClipboardSnapshot>()))
            .Returns(new CliptPluginFilterResult(false, "clipt.plugins.owner-blocker", "Blocked process"));

        using var svc = CreateService();
        await svc.LoadAsync();

        var snapshot = CreateTextSnapshot("Polluted", seqNum: 1);
        snapshot = new ClipboardSnapshot
        {
            Timestamp = snapshot.Timestamp,
            SequenceNumber = snapshot.SequenceNumber,
            OwnerProcessName = "(no owner)",
            OwnerProcessId = 0,
            OwnerWindowClass = "WisprClipboard_abc123",
            Formats = snapshot.Formats,
        };

        HistoryAddResult result = await svc.AddAsync(snapshot);

        Assert.Equal(HistoryAddResult.SkippedByPluginFilter, result);
        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task AddAsync_BlockedProcessName_SkipsEntry()
    {
        _pluginHostMock
            .Setup(h => h.EvaluateFilters(It.IsAny<ClipboardSnapshot>()))
            .Returns(new CliptPluginFilterResult(false, "clipt.plugins.owner-blocker", "Blocked process"));

        using var svc = CreateService();
        await svc.LoadAsync();

        var snapshot = CreateTextSnapshot("Polluted", seqNum: 1);
        snapshot = new ClipboardSnapshot
        {
            Timestamp = snapshot.Timestamp,
            SequenceNumber = snapshot.SequenceNumber,
            OwnerProcessName = "Wispr",
            OwnerProcessId = 1234,
            Formats = snapshot.Formats,
        };

        HistoryAddResult result = await svc.AddAsync(snapshot);

        Assert.Equal(HistoryAddResult.SkippedByPluginFilter, result);
        Assert.Empty(svc.Entries);
    }

    [Fact]
    public async Task AddAsync_BlockedProcessName_DoesNotRaiseEvent()
    {
        _pluginHostMock
            .Setup(h => h.EvaluateFilters(It.IsAny<ClipboardSnapshot>()))
            .Returns(new CliptPluginFilterResult(false, "clipt.plugins.owner-blocker", "Blocked process"));

        using var svc = CreateService();
        await svc.LoadAsync();

        bool raised = false;
        svc.EntriesChanged += (_, _) => raised = true;

        var snapshot = CreateTextSnapshot("Polluted", seqNum: 1);
        snapshot = new ClipboardSnapshot
        {
            Timestamp = snapshot.Timestamp,
            SequenceNumber = snapshot.SequenceNumber,
            OwnerProcessName = "Wispr",
            OwnerProcessId = 1234,
            Formats = snapshot.Formats,
        };
        await svc.AddAsync(snapshot);

        Assert.False(raised);
    }

    [Fact]
    public void BuildDefaultName_TextSnapshot_FirstLineOfText()
    {
        var snapshot = CreateTextSnapshot("First line\nSecond line");
        string name = ClipboardHistoryService.BuildDefaultName(snapshot, ContentType.Text);
        Assert.Equal("First line", name);
    }

    [Fact]
    public void BuildDefaultName_TextSnapshot_LongText_Truncates()
    {
        var snapshot = CreateTextSnapshot(new string('X', 100));
        string name = ClipboardHistoryService.BuildDefaultName(snapshot, ContentType.Text);
        Assert.Equal(41, name.Length);
        Assert.EndsWith("\u2026", name);
    }

    [Fact]
    public void BuildDefaultName_TextSnapshot_EmptyText_FallsBack()
    {
        var snapshot = CreateTextSnapshot(" ");
        string name = ClipboardHistoryService.BuildDefaultName(snapshot, ContentType.Text);
        Assert.Equal("Text clip", name);
    }

    [Fact]
    public void BuildDefaultName_ImageSnapshot_WithDimensions()
    {
        var snapshot = CreateImageSnapshotWithDimensions(1920, 1080);
        string name = ClipboardHistoryService.BuildDefaultName(snapshot, ContentType.Image);
        Assert.Equal("Image 1920\u00D71080", name);
    }

    [Fact]
    public void BuildDefaultName_ImageSnapshot_NoDimensions_FallsBack()
    {
        var snapshot = CreateImageSnapshot();
        string name = ClipboardHistoryService.BuildDefaultName(snapshot, ContentType.Image);
        Assert.Equal("Image", name);
    }

    [Fact]
    public void BuildDefaultName_SingleFile_ReturnsFileName()
    {
        byte[] hdrop = BuildHdropWide(@"C:\Documents\readme.md");
        var snapshot = CreateFileDropSnapshot(hdrop);
        string name = ClipboardHistoryService.BuildDefaultName(snapshot, ContentType.Files);
        Assert.Equal("readme.md", name);
    }

    [Fact]
    public void BuildDefaultName_MultipleFiles_ReturnsCount()
    {
        byte[] hdrop = BuildHdropWide(@"C:\a.txt", @"C:\b.txt", @"C:\c.txt");
        var snapshot = CreateFileDropSnapshot(hdrop);
        string name = ClipboardHistoryService.BuildDefaultName(snapshot, ContentType.Files);
        Assert.Equal("3 files", name);
    }

    [Fact]
    public void BuildDefaultName_OtherType_ReturnsFormatCount()
    {
        string name = ClipboardHistoryService.BuildDefaultName(CreateTextSnapshot("x"), ContentType.Other);
        Assert.Equal("Clip (1 format)", name);
    }

    [Fact]
    public async Task AddAsync_SetsDefaultName()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Hello World", seqNum: 1));

        Assert.Equal("Hello World", svc.Entries[0].Name);
    }

    [Fact]
    public async Task RenameAsync_ChangesName()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Original", seqNum: 1));
        string id = svc.Entries[0].Id;

        await svc.RenameAsync(id, "Custom Name");

        Assert.Equal("Custom Name", svc.Entries[0].Name);
    }

    [Fact]
    public async Task RenameAsync_PersistsAcrossReload()
    {
        string id;
        {
            using var svc1 = CreateService();
            await svc1.LoadAsync();
            await svc1.AddAsync(CreateTextSnapshot("Original", seqNum: 1));
            id = svc1.Entries[0].Id;
            await svc1.RenameAsync(id, "Renamed");
        }

        using var svc2 = CreateService();
        await svc2.LoadAsync();

        Assert.Equal("Renamed", svc2.Entries[0].Name);
    }

    [Fact]
    public async Task RenameAsync_UnknownId_DoesNotThrow()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.RenameAsync("nonexistent", "Name");
    }

    [Fact]
    public async Task RenameAsync_RaisesEntriesChanged()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("Test", seqNum: 1));

        bool raised = false;
        svc.EntriesChanged += (_, _) => raised = true;

        await svc.RenameAsync(svc.Entries[0].Id, "New Name");
        Assert.True(raised);
    }

    [Fact]
    public async Task LoadAsync_OldIndex_WithoutName_GeneratesDefault()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Migrate Me", seqNum: 1));
        Assert.Equal("Migrate Me", svc.Entries[0].Name);
    }

    [Fact]
    public async Task AddAsync_SyncOnOpen_DifferentContent_AddsToHistory()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-10);
        await svc.AddAsync(CreateTextSnapshot("Original", seqNum: 1, timestamp: t0));
        Assert.Single(svc.Entries);

        await svc.AddAsync(CreateTextSnapshot("Changed externally", seqNum: 2, timestamp: t0.AddSeconds(5)));
        Assert.Equal(2, svc.Entries.Count);
        Assert.Equal("Changed externally", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task AddAsync_SyncOnOpen_SameContent_Deduplicated()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Unchanged", seqNum: 1));
        Assert.Single(svc.Entries);

        await svc.AddAsync(CreateTextSnapshot("Unchanged", seqNum: 2));
        Assert.Single(svc.Entries);
    }

    [Fact]
    public async Task MoveAsync_MoveDown_SwapsWithNext()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-20);
        await svc.AddAsync(CreateTextSnapshot("A", seqNum: 1, timestamp: t0));
        await svc.AddAsync(CreateTextSnapshot("B", seqNum: 2, timestamp: t0.AddSeconds(3)));
        await svc.AddAsync(CreateTextSnapshot("C", seqNum: 3, timestamp: t0.AddSeconds(6)));

        string topId = svc.Entries[0].Id;
        await svc.MoveAsync(topId, +1);

        Assert.Equal("B", svc.Entries[0].Summary);
        Assert.Equal("C", svc.Entries[1].Summary);
        Assert.Equal("A", svc.Entries[2].Summary);
    }

    [Fact]
    public async Task MoveAsync_MoveUp_SwapsWithPrevious()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-20);
        await svc.AddAsync(CreateTextSnapshot("A", seqNum: 1, timestamp: t0));
        await svc.AddAsync(CreateTextSnapshot("B", seqNum: 2, timestamp: t0.AddSeconds(3)));
        await svc.AddAsync(CreateTextSnapshot("C", seqNum: 3, timestamp: t0.AddSeconds(6)));

        string lastId = svc.Entries[2].Id;
        await svc.MoveAsync(lastId, -1);

        Assert.Equal("C", svc.Entries[0].Summary);
        Assert.Equal("A", svc.Entries[1].Summary);
        Assert.Equal("B", svc.Entries[2].Summary);
    }

    [Fact]
    public async Task MoveAsync_AtTopBoundary_NoOp()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-10);
        await svc.AddAsync(CreateTextSnapshot("First", seqNum: 1, timestamp: t0));
        await svc.AddAsync(CreateTextSnapshot("Second", seqNum: 2, timestamp: t0.AddSeconds(3)));

        string topId = svc.Entries[0].Id;
        await svc.MoveAsync(topId, -1);

        Assert.Equal("Second", svc.Entries[0].Summary);
        Assert.Equal("First", svc.Entries[1].Summary);
    }

    [Fact]
    public async Task MoveAsync_AtBottomBoundary_NoOp()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-10);
        await svc.AddAsync(CreateTextSnapshot("First", seqNum: 1, timestamp: t0));
        await svc.AddAsync(CreateTextSnapshot("Second", seqNum: 2, timestamp: t0.AddSeconds(3)));

        string lastId = svc.Entries[1].Id;
        await svc.MoveAsync(lastId, +1);

        Assert.Equal("Second", svc.Entries[0].Summary);
        Assert.Equal("First", svc.Entries[1].Summary);
    }

    [Fact]
    public async Task MoveAsync_InvalidId_NoOp()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Only", seqNum: 1));

        await svc.MoveAsync("nonexistent", +1);

        Assert.Single(svc.Entries);
        Assert.Equal("Only", svc.Entries[0].Summary);
    }

    [Fact]
    public async Task MoveAsync_PersistsAfterReload()
    {
        {
            using var svc1 = CreateService();
            await svc1.LoadAsync();

            var t0 = DateTime.UtcNow.AddSeconds(-20);
            await svc1.AddAsync(CreateTextSnapshot("A", seqNum: 1, timestamp: t0));
            await svc1.AddAsync(CreateTextSnapshot("B", seqNum: 2, timestamp: t0.AddSeconds(3)));
            await svc1.AddAsync(CreateTextSnapshot("C", seqNum: 3, timestamp: t0.AddSeconds(6)));

            await svc1.MoveAsync(svc1.Entries[0].Id, +1);
        }

        using var svc2 = CreateService();
        await svc2.LoadAsync();

        Assert.Equal(3, svc2.Entries.Count);
        Assert.Equal("B", svc2.Entries[0].Summary);
        Assert.Equal("C", svc2.Entries[1].Summary);
        Assert.Equal("A", svc2.Entries[2].Summary);
    }

    [Fact]
    public async Task MoveAsync_RaisesEntriesChanged()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        var t0 = DateTime.UtcNow.AddSeconds(-10);
        await svc.AddAsync(CreateTextSnapshot("A", seqNum: 1, timestamp: t0));
        await svc.AddAsync(CreateTextSnapshot("B", seqNum: 2, timestamp: t0.AddSeconds(3)));

        bool raised = false;
        svc.EntriesChanged += (_, _) => raised = true;

        await svc.MoveAsync(svc.Entries[0].Id, +1);
        Assert.True(raised);
    }

    [Fact]
    public async Task MoveAsync_NoOpAtBoundary_DoesNotRaiseEvent()
    {
        using var svc = CreateService();
        await svc.LoadAsync();

        await svc.AddAsync(CreateTextSnapshot("Only", seqNum: 1));

        bool raised = false;
        svc.EntriesChanged += (_, _) => raised = true;

        await svc.MoveAsync(svc.Entries[0].Id, -1);
        Assert.False(raised);
    }
    [Fact]
    public async Task ReplaceTextAsync_ReplacesContent_KeepsIdPositionAndCustomName()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("older", seqNum: 1));
        await svc.AddAsync(CreateTextSnapshot("newer", seqNum: 2));
        string id = svc.Entries[1].Id;
        await svc.RenameAsync(id, "My snippet");

        bool replaced = await svc.ReplaceTextAsync(id, "edited\r\nsecond line");

        Assert.True(replaced);
        Assert.Equal(id, svc.Entries[1].Id);
        Assert.Equal("My snippet", svc.Entries[1].Name);
        Assert.Equal("edited second line", svc.Entries[1].Summary);
        ClipboardSnapshot? restored = await svc.RestoreAsync(id);
        Assert.Equal("edited\r\nsecond line", ClipboardHistoryService.ExtractUnicodeText(restored!.Formats));
        Assert.Equal(ClipboardHistoryService.ComputeContentHash(restored), svc.Entries[1].ContentHash);
    }

    [Fact]
    public async Task ReplaceTextAsync_AutoName_IsRebuiltFromNewText()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("original text", seqNum: 1));
        string id = svc.Entries[0].Id;
        Assert.Equal("original text", svc.Entries[0].Name);

        await svc.ReplaceTextAsync(id, "brand new");

        Assert.Equal("brand new", svc.Entries[0].Name);
    }

    [Fact]
    public async Task ReplaceTextAsync_DropsExtraFormats_AndPersistsAcrossReload()
    {
        string id;
        {
            using var svc = CreateService();
            await svc.LoadAsync();
            await svc.AddAsync(CreateTextSnapshotWithExtraRawFormat("rich", seqNum: 1));
            id = svc.Entries[0].Id;
            await svc.ReplaceTextAsync(id, "plain now");
        }

        using var reloaded = CreateService();
        await reloaded.LoadAsync();
        ClipboardSnapshot? restored = await reloaded.RestoreAsync(id);
        ClipboardFormatInfo only = Assert.Single(restored!.Formats);
        Assert.Equal(ClipboardConstants.CF_UNICODETEXT, only.FormatId);
        Assert.Equal("plain now", ClipboardHistoryService.ExtractUnicodeText(restored.Formats));
        Assert.Equal("plain now", reloaded.Entries[0].Summary);
    }

    [Fact]
    public async Task ReplaceTextAsync_RaisesEntriesChanged()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateTextSnapshot("x", seqNum: 1));
        bool raised = false;
        svc.EntriesChanged += (_, _) => raised = true;

        await svc.ReplaceTextAsync(svc.Entries[0].Id, "y");

        Assert.True(raised);
    }

    [Fact]
    public async Task ReplaceTextAsync_NonTextOrUnknown_ReturnsFalseAndChangesNothing()
    {
        using var svc = CreateService();
        await svc.LoadAsync();
        await svc.AddAsync(CreateImageSnapshot(seqNum: 1));
        string imageId = svc.Entries[0].Id;
        string hashBefore = svc.Entries[0].ContentHash;

        Assert.False(await svc.ReplaceTextAsync(imageId, "nope"));
        Assert.False(await svc.ReplaceTextAsync("ghost", "nope"));
        Assert.Equal(hashBefore, svc.Entries[0].ContentHash);
        Assert.Equal(ContentType.Image, svc.Entries[0].ContentType);
    }

    [Fact]
    public void FormatsLostByTextEdit_IgnoresPlainTextVariants()
    {
        ClipboardSnapshot snapshot = CreateTextSnapshotWithExtraRawFormat("x");
        var withSynth = snapshot.Formats.Add(CreateFormat(ClipboardConstants.CF_TEXT, "CF_TEXT", [0x78, 0], isStandard: true));

        IReadOnlyList<string> lost = ClipboardHistoryService.FormatsLostByTextEdit(withSynth);

        Assert.Single(lost);
        Assert.DoesNotContain("CF_TEXT", lost);
        Assert.DoesNotContain("CF_UNICODETEXT", lost);
    }
}
