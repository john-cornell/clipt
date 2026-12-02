using System.IO;
using System.IO.Compression;
using System.Text.Json;
using Clipt.Models;
using Clipt.Native;
using Clipt.Services;
using Moq;
using Xunit;

namespace Clipt.Tests.Services;

public class ClipboardGroupServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly Mock<IAppLogger> _loggerMock;
    private readonly List<HistorySeedIndexEntry> _seedEntries = [];

    public ClipboardGroupServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CliptGroupTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _loggerMock = new Mock<IAppLogger>();
        _loggerMock.Setup(l => l.Level).Returns(AppLogLevel.Debug);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private ClipboardGroupService CreateService() => new(_tempDir, _loggerMock.Object);

    private async Task SeedHistoryEntryAsync(
        string id,
        string name = "Clip",
        string summary = "Summary",
        string blobText = "blob")
    {
        string blobsDir = Path.Combine(_tempDir, "blobs");
        Directory.CreateDirectory(blobsDir);
        await File.WriteAllTextAsync(Path.Combine(blobsDir, id + ".bin"), blobText);

        string indexPath = Path.Combine(_tempDir, "index.json");
        _seedEntries.Add(new HistorySeedIndexEntry
        {
            Id = id,
            Name = name,
            TimestampUtc = DateTime.UtcNow,
            SequenceNumber = 1u,
            OwnerProcess = "test",
            OwnerPid = 1,
            Summary = summary,
            ContentType = ContentType.Text,
            DataSizeBytes = blobText.Length,
            ContentHash = "ABC",
        });

        string json = JsonSerializer.Serialize(
            new { Entries = _seedEntries.ToList() },
            CliptJsonOptions.Shared);
        await File.WriteAllTextAsync(indexPath, json);
    }

    private sealed class HistorySeedIndexEntry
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

    [Fact]
    public async Task SaveGroupAsync_PersistsToGroupsJson()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("id1");
        await SeedHistoryEntryAsync("id2");

        await svc.SaveGroupAsync("Alpha", new[] { "id1", "id2" });

        Assert.Single(svc.Groups);
        Assert.Equal("Alpha", svc.Groups[0].Name);
        Assert.Equal(2, svc.Groups[0].EntryIds.Count);

        string path = Path.Combine(_tempDir, "groups.json");
        Assert.True(File.Exists(path));
        string json = await File.ReadAllTextAsync(path);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("groups", out JsonElement arr));
        Assert.Equal(1, arr.GetArrayLength());
        Assert.True(arr[0].TryGetProperty("archivedEntries", out JsonElement archived));
        Assert.Equal(2, archived.GetArrayLength());
    }

    [Fact]
    public async Task LoadAsync_RoundTripsSavedGroups()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a");
        await SeedHistoryEntryAsync("b");
        await SeedHistoryEntryAsync("c");
        await svc.SaveGroupAsync("One", new[] { "a" });
        await svc.SaveGroupAsync("Two", new[] { "b", "c" });

        var svc2 = CreateService();
        await svc2.LoadAsync();

        Assert.Equal(2, svc2.Groups.Count);
        Assert.Equal("Two", svc2.Groups[0].Name);
        Assert.Equal("One", svc2.Groups[1].Name);
    }

    [Fact]
    public async Task RenameGroupAsync_UpdatesName()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("x");
        await svc.SaveGroupAsync("Old", new[] { "x" });
        string id = svc.Groups[0].Id;

        await svc.RenameGroupAsync(id, "New");

        Assert.Equal("New", svc.Groups[0].Name);
    }

    [Fact]
    public async Task DeleteGroupAsync_RemovesGroup()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("x");
        await svc.SaveGroupAsync("G", new[] { "x" });
        string id = svc.Groups[0].Id;

        await svc.DeleteGroupAsync(id);

        Assert.Empty(svc.Groups);
    }

    [Fact]
    public async Task SaveGroupAsync_DeduplicatesIds_PreservesOrder()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a");
        await SeedHistoryEntryAsync("b");
        await svc.SaveGroupAsync("Dup", new[] { "a", "a", "b" });

        Assert.Equal(2, svc.Groups[0].EntryIds.Count);
    }

    [Fact]
    public async Task SaveGroupAsync_CopiesBlobsToGroupArchive()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("id1", blobText: "hello-blob");

        await svc.SaveGroupAsync("Archive", new[] { "id1" });

        string groupId = svc.Groups[0].Id;
        string archivedId = svc.Groups[0].EntryIds[0];
        string archivedBlobPath = Path.Combine(_tempDir, "groups", groupId, "blobs", archivedId + ".bin");
        Assert.True(File.Exists(archivedBlobPath));
        Assert.Equal("hello-blob", await File.ReadAllTextAsync(archivedBlobPath));
    }

    [Fact]
    public async Task SaveGroupAsync_LogsWarningWhenEntryNotInIndex()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("exists");

        await svc.SaveGroupAsync("Partial", new[] { "exists", "ghost" });

        Assert.Single(svc.Groups);
        Assert.Single(svc.Groups[0].EntryIds);
        _loggerMock.Verify(
            l => l.Warn(It.Is<string>(m => m.Contains("ghost") && m.Contains("not found in index"))),
            Times.Once);
    }

    [Fact]
    public async Task SaveGroupAsync_LogsWarningWhenAllEntriesUnresolvable()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("real");

        await svc.SaveGroupAsync("Empty", new[] { "fake1", "fake2" });

        Assert.Empty(svc.Groups);
        _loggerMock.Verify(
            l => l.Warn(It.Is<string>(m => m.Contains("could not resolve any entries"))),
            Times.Once);
    }

    [Fact]
    public async Task SaveGroupAsync_IndexWithStringContentType_WritesGroup()
    {
        string entryId = "prodstyle1";
        Directory.CreateDirectory(Path.Combine(_tempDir, "blobs"));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "blobs", entryId + ".bin"), "payload");

        string indexJson = JsonSerializer.Serialize(new
        {
            Entries = new[]
            {
                new
                {
                    Id = entryId,
                    Name = "Line",
                    TimestampUtc = DateTime.UtcNow,
                    SequenceNumber = 42u,
                    OwnerProcess = "test",
                    OwnerPid = 1,
                    Summary = "hello",
                    ContentType = ContentType.Text,
                    DataSizeBytes = 7L,
                    ContentHash = "abc",
                },
            },
        }, CliptJsonOptions.Shared);
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "index.json"), indexJson);

        var svc = CreateService();
        await svc.LoadAsync();
        await svc.SaveGroupAsync("FromStringEnumIndex", new[] { entryId });

        Assert.Single(svc.Groups);
        Assert.Equal("FromStringEnumIndex", svc.Groups[0].Name);
        Assert.Single(svc.Groups[0].EntryIds);

        string rawJson = await File.ReadAllTextAsync(Path.Combine(_tempDir, "index.json"));
        Assert.Contains("\"text\"", rawJson);
        Assert.DoesNotContain("\"1\"", rawJson);
    }

    [Fact]
    public async Task LoadAsync_CorruptJson_ReturnsEmpty()
    {
        string path = Path.Combine(_tempDir, "groups.json");
        await File.WriteAllTextAsync(path, "NOT VALID JSON {{{");

        var svc = CreateService();
        await svc.LoadAsync();

        Assert.Empty(svc.Groups);
        _loggerMock.Verify(
            l => l.Warn(It.Is<string>(m => m.Contains("failed to deserialize groups.json"))),
            Times.Once);
    }

    [Fact]
    public async Task LoadAsync_EmptyGroupsJson_ReturnsEmpty()
    {
        string path = Path.Combine(_tempDir, "groups.json");
        await File.WriteAllTextAsync(path, "{}");

        var svc = CreateService();
        await svc.LoadAsync();

        Assert.Empty(svc.Groups);
    }

    [Fact]
    public async Task SaveGroupAsync_NoIndexFile_LogsWarning()
    {
        var svc = CreateService();
        Directory.CreateDirectory(Path.Combine(_tempDir, "blobs"));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "blobs", "x.bin"), "data");

        await svc.SaveGroupAsync("NoIndex", new[] { "x" });

        Assert.Empty(svc.Groups);
        _loggerMock.Verify(
            l => l.Warn(It.Is<string>(m => m.Contains("index.json not found"))),
            Times.Once);
    }

    [Fact]
    public async Task ExportGroupToPackageAsync_UnknownGroup_Fails()
    {
        var svc = CreateService();
        await svc.LoadAsync();

        GroupPackageOperationResult r = await svc.ExportGroupToPackageAsync(
            "ffffffffffffffffffffffffffffffff",
            Path.Combine(_tempDir, "out.cliptgroup"));

        Assert.False(r.Success);
        Assert.NotNull(r.ErrorMessage);
    }

    [Fact]
    public async Task ExportGroupToPackageAsync_MissingArchiveBlob_Fails()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("id1", blobText: "keep");
        await svc.SaveGroupAsync("G", new[] { "id1" });
        string gid = svc.Groups[0].Id;
        string bid = svc.Groups[0].EntryIds[0];
        File.Delete(Path.Combine(_tempDir, "groups", gid, "blobs", bid + ".bin"));

        GroupPackageOperationResult r = await svc.ExportGroupToPackageAsync(
            gid,
            Path.Combine(_tempDir, "out.cliptgroup"));

        Assert.False(r.Success);
    }

    [Fact]
    public async Task ExportGroupToPackageAsync_WritesZipWithManifestAndBlobs()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("id1", blobText: "payload-a");
        await SeedHistoryEntryAsync("id2", blobText: "payload-b");
        await svc.SaveGroupAsync("Pack", new[] { "id1", "id2" });
        string gid = svc.Groups[0].Id;

        string zipPath = Path.Combine(_tempDir, "export.cliptgroup");
        GroupPackageOperationResult r = await svc.ExportGroupToPackageAsync(gid, zipPath);

        Assert.True(r.Success, r.ErrorMessage);
        Assert.True(File.Exists(zipPath));

        using var zip = ZipFile.OpenRead(zipPath);
        Assert.NotNull(zip.GetEntry("manifest.json"));
        foreach (string entryId in svc.Groups[0].EntryIds)
        {
            Assert.NotNull(zip.GetEntry("blobs/" + entryId + ".bin"));
        }
    }

    [Fact]
    public async Task ExportThenImport_RoundTripsWithNewIdsAndSameBlobBytes()
    {
        string importDir = Path.Combine(Path.GetTempPath(), "CliptImport_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(importDir);
        try
        {
            var exportSvc = CreateService();
            await exportSvc.LoadAsync();
            await SeedHistoryEntryAsync("hist1", blobText: "round-trip-bytes");
            await exportSvc.SaveGroupAsync("Remote", new[] { "hist1" });
            string origGroupId = exportSvc.Groups[0].Id;
            string origEntryId = exportSvc.Groups[0].EntryIds[0];

            string zipPath = Path.Combine(_tempDir, "move.cliptgroup");
            Assert.True((await exportSvc.ExportGroupToPackageAsync(origGroupId, zipPath)).Success);

            var importSvc = new ClipboardGroupService(importDir, _loggerMock.Object);
            await importSvc.LoadAsync();
            GroupPackageOperationResult importResult = await importSvc.ImportGroupFromPackageAsync(zipPath);
            Assert.True(importResult.Success, importResult.ErrorMessage);

            Assert.Single(importSvc.Groups);
            Assert.Equal("Remote", importSvc.Groups[0].Name);
            Assert.NotEqual(origGroupId, importSvc.Groups[0].Id);
            Assert.Single(importSvc.Groups[0].EntryIds);
            Assert.NotEqual(origEntryId, importSvc.Groups[0].EntryIds[0]);

            string newBlob = Path.Combine(
                importDir,
                "groups",
                importSvc.Groups[0].Id,
                "blobs",
                importSvc.Groups[0].EntryIds[0] + ".bin");
            Assert.True(File.Exists(newBlob));
            Assert.Equal("round-trip-bytes", await File.ReadAllTextAsync(newBlob));
        }
        finally
        {
            try
            {
                if (Directory.Exists(importDir))
                    Directory.Delete(importDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task ImportGroupFromPackageAsync_NotAZip_FailsWithoutAddingGroup()
    {
        string zipPath = Path.Combine(_tempDir, "garbage.cliptgroup");
        await File.WriteAllTextAsync(zipPath, "not a zip file");

        var svc = CreateService();
        await svc.LoadAsync();
        GroupPackageOperationResult r = await svc.ImportGroupFromPackageAsync(zipPath);

        Assert.False(r.Success);
        Assert.Empty(svc.Groups);
    }

    [Fact]
    public async Task CreateFolderAsync_AddsFolderAndPersists()
    {
        var svc = CreateService();
        await svc.LoadAsync();

        await svc.CreateFolderAsync("Work");

        Assert.Single(svc.Folders);
        Assert.Equal("Work", svc.Folders[0].Name);
        Assert.False(svc.Folders[0].IsCollapsed);

        var svc2 = CreateService();
        await svc2.LoadAsync();
        Assert.Single(svc2.Folders);
        Assert.Equal("Work", svc2.Folders[0].Name);
    }

    [Fact]
    public async Task CreateFolderAsync_BlankName_UsesDefault()
    {
        var svc = CreateService();
        await svc.LoadAsync();

        await svc.CreateFolderAsync("   ");

        Assert.Equal("Untitled folder", svc.Folders[0].Name);
    }

    [Fact]
    public async Task RenameFolderAsync_UpdatesName()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await svc.CreateFolderAsync("Old");
        string id = svc.Folders[0].Id;

        await svc.RenameFolderAsync(id, "New");

        Assert.Equal("New", svc.Folders[0].Name);
    }

    [Fact]
    public async Task RenameFolderAsync_UnknownId_DoesNotThrow()
    {
        var svc = CreateService();
        await svc.LoadAsync();

        await svc.RenameFolderAsync("nope", "New");

        Assert.Empty(svc.Folders);
    }

    [Fact]
    public async Task MoveGroupToFolderAsync_FilesGroupUnderFolder()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("x");
        await svc.SaveGroupAsync("G", new[] { "x" });
        await svc.CreateFolderAsync("Work");
        string groupId = svc.Groups[0].Id;
        string folderId = svc.Folders[0].Id;

        await svc.MoveGroupToFolderAsync(groupId, folderId);

        Assert.Equal(folderId, svc.Groups[0].FolderId);

        var svc2 = CreateService();
        await svc2.LoadAsync();
        Assert.Equal(folderId, svc2.Groups[0].FolderId);
    }

    [Fact]
    public async Task MoveGroupToFolderAsync_NullFolderId_MovesToUngrouped()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("x");
        await svc.SaveGroupAsync("G", new[] { "x" });
        await svc.CreateFolderAsync("Work");
        string groupId = svc.Groups[0].Id;
        await svc.MoveGroupToFolderAsync(groupId, svc.Folders[0].Id);

        await svc.MoveGroupToFolderAsync(groupId, null);

        Assert.Null(svc.Groups[0].FolderId);
    }

    [Fact]
    public async Task MoveGroupToFolderAsync_UnknownFolderId_DoesNotChangeGroup()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("x");
        await svc.SaveGroupAsync("G", new[] { "x" });
        string groupId = svc.Groups[0].Id;

        await svc.MoveGroupToFolderAsync(groupId, "does-not-exist");

        Assert.Null(svc.Groups[0].FolderId);
    }

    [Fact]
    public async Task DeleteFolderAsync_MovesGroupsToUngroupedAndKeepsData()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("x");
        await svc.SaveGroupAsync("G", new[] { "x" });
        await svc.CreateFolderAsync("Work");
        string groupId = svc.Groups[0].Id;
        string folderId = svc.Folders[0].Id;
        await svc.MoveGroupToFolderAsync(groupId, folderId);

        await svc.DeleteFolderAsync(folderId);

        Assert.Empty(svc.Folders);
        Assert.Single(svc.Groups);
        Assert.Null(svc.Groups[0].FolderId);
        Assert.Equal("G", svc.Groups[0].Name);
    }

    [Fact]
    public async Task SetFolderCollapsedAsync_PersistsCollapseState()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await svc.CreateFolderAsync("Work");
        string folderId = svc.Folders[0].Id;

        await svc.SetFolderCollapsedAsync(folderId, true);

        Assert.True(svc.Folders[0].IsCollapsed);

        var svc2 = CreateService();
        await svc2.LoadAsync();
        Assert.True(svc2.Folders[0].IsCollapsed);
    }

    [Fact]
    public async Task MoveFolderAsync_ReordersFolders()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await svc.CreateFolderAsync("First");
        await svc.CreateFolderAsync("Second");
        string firstId = svc.Folders[0].Id;

        await svc.MoveFolderAsync(firstId, +1);

        Assert.Equal("Second", svc.Folders[0].Name);
        Assert.Equal("First", svc.Folders[1].Name);
    }

    [Fact]
    public async Task MoveFolderAsync_AtBoundary_NoOp()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await svc.CreateFolderAsync("Only");
        string id = svc.Folders[0].Id;

        await svc.MoveFolderAsync(id, -1);

        Assert.Equal("Only", svc.Folders[0].Name);
    }

    [Fact]
    public async Task MoveGroupAsync_ReordersWithinSameFolderOnly()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("a");
        await SeedHistoryEntryAsync("b");
        await SeedHistoryEntryAsync("c");
        await svc.CreateFolderAsync("Work");
        string folderId = svc.Folders[0].Id;

        // Saved newest-first: C, B, A. File B and C into Work; leave A ungrouped.
        await svc.SaveGroupAsync("A", new[] { "a" });
        await svc.SaveGroupAsync("B", new[] { "b" });
        await svc.SaveGroupAsync("C", new[] { "c" });
        string bId = svc.Groups.First(g => g.Name == "B").Id;
        string cId = svc.Groups.First(g => g.Name == "C").Id;
        await svc.MoveGroupToFolderAsync(bId, folderId);
        await svc.MoveGroupToFolderAsync(cId, folderId);

        // In-memory order is now [C, B, A] (all Work/Work/Ungrouped respectively after filing).
        // Moving C (index 0, a Work-folder member) with direction -1 must skip over "A" if it were
        // between them and only swap with another Work-folder member; here B is the only such sibling.
        await svc.MoveGroupAsync(cId, +1);

        Assert.Equal("B", svc.Groups[0].Name);
        Assert.Equal("C", svc.Groups[1].Name);
        Assert.Equal("A", svc.Groups[2].Name);
    }

    [Fact]
    public async Task MoveGroupAsync_UnknownId_DoesNotThrow()
    {
        var svc = CreateService();
        await svc.LoadAsync();

        await svc.MoveGroupAsync("nope", +1);
    }

    [Fact]
    public async Task SaveGroupAsync_PopulatesEntriesWithFullMetadata()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("id1", name: "My Clip", summary: "hello world", blobText: "payload");

        await svc.SaveGroupAsync("G", new[] { "id1" });

        Assert.Single(svc.Groups[0].Entries);
        ArchivedGroupEntryInfo entry = svc.Groups[0].Entries[0];
        Assert.Equal(svc.Groups[0].EntryIds[0], entry.Id);
        Assert.Equal("My Clip", entry.Name);
        Assert.Equal("hello world", entry.Summary);
        Assert.Equal(ContentType.Text, entry.ContentType);
        Assert.Equal(7, entry.DataSizeBytes);
    }

    [Fact]
    public async Task SaveGroupAsync_WithEntryNameOverride_UsesOverrideInsteadOfSourceName()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("id1", name: "hunter2", summary: "hunter2");

        await svc.SaveGroupAsync("passwords", new[] { "id1" }, new Dictionary<string, string> { ["id1"] = "Password" });

        Assert.Equal("Password", svc.Groups[0].Entries[0].Name);
    }

    [Fact]
    public async Task SaveGroupAsync_EntryNameOverrideForUnrelatedId_DoesNotAffectRequestedEntry()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("id1", name: "My Clip", summary: "hello world");

        await svc.SaveGroupAsync("G", new[] { "id1" }, new Dictionary<string, string> { ["other-id"] = "Password" });

        Assert.Equal("My Clip", svc.Groups[0].Entries[0].Name);
    }

    [Fact]
    public async Task LoadAsync_RoundTripsEntriesMetadata()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a", name: "Alpha clip", summary: "alpha summary");
        await svc.SaveGroupAsync("One", new[] { "a" });

        var svc2 = CreateService();
        await svc2.LoadAsync();

        Assert.Single(svc2.Groups[0].Entries);
        Assert.Equal("Alpha clip", svc2.Groups[0].Entries[0].Name);
        Assert.Equal("alpha summary", svc2.Groups[0].Entries[0].Summary);
    }

    [Fact]
    public async Task RenameGroupEntryAsync_UpdatesNameAndPersists()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a", name: "Original");
        await svc.SaveGroupAsync("G", new[] { "a" });
        string groupId = svc.Groups[0].Id;
        string entryId = svc.Groups[0].EntryIds[0];

        await svc.RenameGroupEntryAsync(groupId, entryId, "Renamed");

        Assert.Equal("Renamed", svc.Groups[0].Entries[0].Name);

        var svc2 = CreateService();
        await svc2.LoadAsync();
        Assert.Equal("Renamed", svc2.Groups[0].Entries[0].Name);
    }

    [Fact]
    public async Task RenameGroupEntryAsync_DoesNotAffectOtherEntriesInGroup()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a", name: "First", summary: "first-summary");
        await SeedHistoryEntryAsync("b", name: "Second", summary: "second-summary");
        await svc.SaveGroupAsync("G", new[] { "a", "b" });
        string groupId = svc.Groups[0].Id;
        string firstEntryId = svc.Groups[0].EntryIds[0];

        await svc.RenameGroupEntryAsync(groupId, firstEntryId, "Renamed First");

        var svc2 = CreateService();
        await svc2.LoadAsync();
        ArchivedGroupEntryInfo second = svc2.Groups[0].Entries[1];
        Assert.Equal("Second", second.Name);
        Assert.Equal("second-summary", second.Summary);
    }

    [Fact]
    public async Task RenameGroupEntryAsync_UnknownEntry_DoesNotThrow()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a");
        await svc.SaveGroupAsync("G", new[] { "a" });
        string groupId = svc.Groups[0].Id;

        await svc.RenameGroupEntryAsync(groupId, "ghost-entry", "New name");

        Assert.Equal("Clip", svc.Groups[0].Entries[0].Name);
    }

    [Fact]
    public async Task DeleteGroupEntryAsync_RemovesEntryAndBlobButKeepsGroup()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a", blobText: "keep-me");
        await SeedHistoryEntryAsync("b", blobText: "delete-me");
        await svc.SaveGroupAsync("G", new[] { "a", "b" });
        string groupId = svc.Groups[0].Id;
        string keepId = svc.Groups[0].EntryIds[0];
        string deleteId = svc.Groups[0].EntryIds[1];

        await svc.DeleteGroupEntryAsync(groupId, deleteId);

        Assert.Single(svc.Groups);
        Assert.Single(svc.Groups[0].EntryIds);
        Assert.Equal(keepId, svc.Groups[0].EntryIds[0]);
        Assert.False(File.Exists(Path.Combine(_tempDir, "groups", groupId, "blobs", deleteId + ".bin")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "groups", groupId, "blobs", keepId + ".bin")));
    }

    [Fact]
    public async Task DeleteGroupEntryAsync_LastEntry_DeletesWholeGroupAndArchive()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a");
        await svc.SaveGroupAsync("G", new[] { "a" });
        string groupId = svc.Groups[0].Id;
        string entryId = svc.Groups[0].EntryIds[0];

        await svc.DeleteGroupEntryAsync(groupId, entryId);

        Assert.Empty(svc.Groups);
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "groups", groupId)));

        var svc2 = CreateService();
        await svc2.LoadAsync();
        Assert.Empty(svc2.Groups);
    }

    [Fact]
    public async Task DeleteGroupEntryAsync_UnknownEntry_DoesNotThrowOrChangeGroup()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a");
        await svc.SaveGroupAsync("G", new[] { "a" });
        string groupId = svc.Groups[0].Id;

        await svc.DeleteGroupEntryAsync(groupId, "ghost-entry");

        Assert.Single(svc.Groups[0].EntryIds);
    }

    [Fact]
    public async Task DeleteGroupEntryAsync_UnknownGroup_DoesNotThrow()
    {
        var svc = CreateService();
        await svc.LoadAsync();

        await svc.DeleteGroupEntryAsync("no-such-group", "no-such-entry");
    }

    [Fact]
    public async Task MoveGroupEntryAsync_ReordersEntryIdsAndEntries()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a", name: "First");
        await SeedHistoryEntryAsync("b", name: "Second");
        await svc.SaveGroupAsync("G", new[] { "a", "b" });
        string groupId = svc.Groups[0].Id;
        string firstId = svc.Groups[0].EntryIds[0];
        string secondId = svc.Groups[0].EntryIds[1];

        await svc.MoveGroupEntryAsync(groupId, secondId, -1);

        Assert.Equal(secondId, svc.Groups[0].EntryIds[0]);
        Assert.Equal(firstId, svc.Groups[0].EntryIds[1]);
        Assert.Equal("Second", svc.Groups[0].Entries[0].Name);
        Assert.Equal("First", svc.Groups[0].Entries[1].Name);

        var svc2 = CreateService();
        await svc2.LoadAsync();
        Assert.Equal(secondId, svc2.Groups[0].EntryIds[0]);
        Assert.Equal("Second", svc2.Groups[0].Entries[0].Name);
    }

    [Fact]
    public async Task MoveGroupEntryAsync_AtTopBoundary_NoOp()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a");
        await SeedHistoryEntryAsync("b");
        await svc.SaveGroupAsync("G", new[] { "a", "b" });
        string groupId = svc.Groups[0].Id;
        string firstId = svc.Groups[0].EntryIds[0];

        await svc.MoveGroupEntryAsync(groupId, firstId, -1);

        Assert.Equal(firstId, svc.Groups[0].EntryIds[0]);
    }

    [Fact]
    public async Task MoveGroupEntryAsync_AtBottomBoundary_NoOp()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a");
        await SeedHistoryEntryAsync("b");
        await svc.SaveGroupAsync("G", new[] { "a", "b" });
        string groupId = svc.Groups[0].Id;
        string lastId = svc.Groups[0].EntryIds[1];

        await svc.MoveGroupEntryAsync(groupId, lastId, +1);

        Assert.Equal(lastId, svc.Groups[0].EntryIds[1]);
    }

    [Fact]
    public async Task MoveGroupEntryAsync_UnknownEntry_DoesNotThrow()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a");
        await svc.SaveGroupAsync("G", new[] { "a" });
        string groupId = svc.Groups[0].Id;

        await svc.MoveGroupEntryAsync(groupId, "ghost-entry", +1);
    }

    [Fact]
    public async Task MoveGroupEntryAsync_InvalidDirection_Throws()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a");
        await svc.SaveGroupAsync("G", new[] { "a" });
        string groupId = svc.Groups[0].Id;
        string entryId = svc.Groups[0].EntryIds[0];

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => svc.MoveGroupEntryAsync(groupId, entryId, 2));
    }

    [Fact]
    public async Task AddEntriesToGroupAsync_PreservesFolderId()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("a");
        await SeedHistoryEntryAsync("b");
        await svc.SaveGroupAsync("G", new[] { "a" });
        await svc.CreateFolderAsync("Work");
        string groupId = svc.Groups[0].Id;
        string folderId = svc.Folders[0].Id;
        await svc.MoveGroupToFolderAsync(groupId, folderId);

        await svc.AddEntriesToGroupAsync(groupId, new[] { "b" });

        Assert.Equal(folderId, svc.Groups[0].FolderId);
        Assert.Equal(2, svc.Groups[0].EntryIds.Count);

        var svc2 = CreateService();
        await svc2.LoadAsync();
        Assert.Equal(folderId, svc2.Groups[0].FolderId);
    }

    [Fact]
    public async Task AddEntriesToGroupAsync_AppendsToEntriesMetadata()
    {
        var svc = CreateService();
        await svc.LoadAsync();
        await SeedHistoryEntryAsync("a", name: "First");
        await SeedHistoryEntryAsync("b", name: "Second");
        await svc.SaveGroupAsync("G", new[] { "a" });
        string groupId = svc.Groups[0].Id;

        await svc.AddEntriesToGroupAsync(groupId, new[] { "b" });

        Assert.Equal(2, svc.Groups[0].Entries.Count);
        Assert.Equal("First", svc.Groups[0].Entries[0].Name);
        Assert.Equal("Second", svc.Groups[0].Entries[1].Name);
    }

    [Fact]
    public async Task LoadAsync_OldFormatFileWithoutFolders_LoadsGroupsAsUngrouped()
    {
        string groupsPath = Path.Combine(_tempDir, "groups.json");
        var oldFormat = new
        {
            groups = new[]
            {
                new
                {
                    id = "g1",
                    name = "Legacy",
                    createdUtc = DateTime.UtcNow,
                    entryIds = new[] { "x" },
                    archivedEntries = new[]
                    {
                        new
                        {
                            id = "x",
                            sourceEntryId = "src",
                            name = "Clip",
                            timestampUtc = DateTime.UtcNow,
                            sequenceNumber = 1u,
                            ownerProcess = "test",
                            ownerPid = 1,
                            summary = "s",
                            contentType = ContentType.Text,
                            dataSizeBytes = 4L,
                            contentHash = "abc",
                        },
                    },
                },
            },
        };
        await File.WriteAllTextAsync(groupsPath, JsonSerializer.Serialize(oldFormat, CliptJsonOptions.Shared));

        var svc = CreateService();
        await svc.LoadAsync();

        Assert.Empty(svc.Folders);
        Assert.Single(svc.Groups);
        Assert.Null(svc.Groups[0].FolderId);
        Assert.Equal("Legacy", svc.Groups[0].Name);
    }

    [Fact]
    public async Task LoadAsync_SyncedEntryWithStaleTitleAsSummary_RepairsFromRealBlobContentAndPersists()
    {
        // Regression test: a bug in GroupSyncEnvelopeConverter.FromEnvelope (fixed alongside this) used
        // to write the entry's title into Summary instead of decoding the real blob content, so every
        // synced entry displayed its title as its value. LoadAsync must self-heal any groups.json written
        // by that buggy version, using the real content already sitting correctly in the blob file.
        byte[] realBlob = ClipboardHistoryService.SerializeSnapshot(new ClipboardSnapshot
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = 1,
            OwnerProcessName = "test",
            OwnerProcessId = 1,
            Formats = System.Collections.Immutable.ImmutableArray.Create(new ClipboardFormatInfo
            {
                FormatId = ClipboardConstants.CF_UNICODETEXT,
                FormatName = "CF_UNICODETEXT",
                IsStandard = true,
                DataSize = 0,
                Memory = new MemoryInfo("0x0", "0x0", 0, []),
                RawData = System.Text.Encoding.Unicode.GetBytes("the real secret value\0"),
            }),
        });

        string blobDir = Path.Combine(_tempDir, "groups", "g1", "blobs");
        Directory.CreateDirectory(blobDir);
        await File.WriteAllBytesAsync(Path.Combine(blobDir, "e1.bin"), realBlob);

        string groupsPath = Path.Combine(_tempDir, "groups.json");
        var fixture = new
        {
            groups = new[]
            {
                new
                {
                    id = "g1",
                    name = "Account Id",
                    createdUtc = DateTime.UtcNow,
                    entryIds = new[] { "e1" },
                    archivedEntries = new[]
                    {
                        new
                        {
                            id = "e1",
                            sourceEntryId = "",
                            name = "Account Id",
                            timestampUtc = DateTime.UtcNow,
                            sequenceNumber = 0u,
                            ownerProcess = "(synced)",
                            ownerPid = 0,
                            summary = "Account Id", // the bug: same as title, not the real content
                            contentType = ContentType.Text,
                            dataSizeBytes = (long)realBlob.Length,
                            contentHash = "irrelevant",
                        },
                    },
                },
            },
        };
        await File.WriteAllTextAsync(groupsPath, JsonSerializer.Serialize(fixture, CliptJsonOptions.Shared));

        var svc = CreateService();
        await svc.LoadAsync();

        Assert.Equal("the real secret value", svc.Groups[0].Entries[0].Summary);

        // Repair must be persisted, not just held in memory, so a second load doesn't need to repeat it.
        string reloaded = await File.ReadAllTextAsync(groupsPath);
        Assert.Contains("the real secret value", reloaded);
        Assert.DoesNotContain("\"summary\":\"Account Id\"", reloaded);
    }

    [Fact]
    public async Task ApplyRemoteGroupAsync_NewGroup_CreatesGroupAndWritesBlobs()
    {
        var service = CreateService();
        await service.LoadAsync();

        var entries = new List<ArchivedGroupEntryInfo>
        {
            new(Id: "e1", SourceEntryId: "", Name: "Clip", TimestampUtc: DateTime.UtcNow,
                SequenceNumber: 0, OwnerProcess: "(synced)", OwnerPid: 0, Summary: "Clip",
                ContentType: ContentType.Text, DataSizeBytes: 3, ContentHash: "x"),
        };
        var blobs = new Dictionary<string, byte[]> { ["e1"] = [1, 2, 3] };

        await service.ApplyRemoteGroupAsync("g1", "Synced Group", null, DateTime.UtcNow, entries, blobs);

        ClipboardGroup group = Assert.Single(service.Groups);
        Assert.Equal("g1", group.Id);
        Assert.Equal("Synced Group", group.Name);
        string blobPath = Path.Combine(_tempDir, "groups", "g1", "blobs", "e1.bin");
        Assert.True(File.Exists(blobPath));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(blobPath));
    }

    [Fact]
    public async Task ApplyRemoteGroupAsync_ExistingGroupId_OverwritesInPlace()
    {
        var service = CreateService();
        await service.LoadAsync();
        var entries = new List<ArchivedGroupEntryInfo>
        {
            new(Id: "e1", SourceEntryId: "", Name: "Original", TimestampUtc: DateTime.UtcNow,
                SequenceNumber: 0, OwnerProcess: "(synced)", OwnerPid: 0, Summary: "Original",
                ContentType: ContentType.Text, DataSizeBytes: 1, ContentHash: "x"),
        };
        await service.ApplyRemoteGroupAsync("g1", "Original Name", null, DateTime.UtcNow, entries, new Dictionary<string, byte[]> { ["e1"] = [1] });

        var updatedEntries = new List<ArchivedGroupEntryInfo>
        {
            new(Id: "e1", SourceEntryId: "", Name: "Updated", TimestampUtc: DateTime.UtcNow,
                SequenceNumber: 0, OwnerProcess: "(synced)", OwnerPid: 0, Summary: "Updated",
                ContentType: ContentType.Text, DataSizeBytes: 1, ContentHash: "y"),
        };
        await service.ApplyRemoteGroupAsync("g1", "Updated Name", null, DateTime.UtcNow, updatedEntries, new Dictionary<string, byte[]> { ["e1"] = [2] });

        ClipboardGroup group = Assert.Single(service.Groups);
        Assert.Equal("Updated Name", group.Name);
        Assert.Equal("Updated", group.Entries[0].Name);
    }

    [Fact]
    public async Task ApplyRemoteGroupAsync_UnknownFolderId_FallsBackToUngrouped()
    {
        var service = CreateService();
        await service.LoadAsync();
        var entries = new List<ArchivedGroupEntryInfo>
        {
            new(Id: "e1", SourceEntryId: "", Name: "Clip", TimestampUtc: DateTime.UtcNow,
                SequenceNumber: 0, OwnerProcess: "(synced)", OwnerPid: 0, Summary: "Clip",
                ContentType: ContentType.Text, DataSizeBytes: 1, ContentHash: "x"),
        };

        await service.ApplyRemoteGroupAsync("g1", "Synced Group", "unknown-folder-id", DateTime.UtcNow, entries, new Dictionary<string, byte[]> { ["e1"] = [1] });

        Assert.Null(service.Groups[0].FolderId);
    }

    [Fact]
    public async Task ApplyRemoteGroupAsync_RaisesGroupsChanged()
    {
        var service = CreateService();
        await service.LoadAsync();
        bool raised = false;
        service.GroupsChanged += (_, _) => raised = true;
        var entries = new List<ArchivedGroupEntryInfo>
        {
            new(Id: "e1", SourceEntryId: "", Name: "Clip", TimestampUtc: DateTime.UtcNow,
                SequenceNumber: 0, OwnerProcess: "(synced)", OwnerPid: 0, Summary: "Clip",
                ContentType: ContentType.Text, DataSizeBytes: 1, ContentHash: "x"),
        };

        await service.ApplyRemoteGroupAsync("g1", "Synced Group", null, DateTime.UtcNow, entries, new Dictionary<string, byte[]> { ["e1"] = [1] });

        Assert.True(raised);
    }
    private static byte[] SerializedTextBlob(string text, bool withHtml = false)
    {
        var formats = ClipboardHistoryService.BuildUnicodeTextFormats(text);
        if (withHtml)
        {
            byte[] html = System.Text.Encoding.UTF8.GetBytes("<b>" + text + "</b>");
            formats = formats.Add(new ClipboardFormatInfo
            {
                FormatId = 0xC0FF,
                FormatName = "HTML Format",
                IsStandard = false,
                DataSize = html.Length,
                Memory = new MemoryInfo("0x0", "0x0", html.Length, []),
                RawData = html,
            });
        }

        return ClipboardHistoryService.SerializeSnapshot(new ClipboardSnapshot
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = 1,
            OwnerProcessName = "test",
            OwnerProcessId = 1,
            Formats = formats,
        });
    }

    [Fact]
    public async Task ReplaceGroupEntryTextAsync_ReplacesBlobAndMetadata_AndPersists()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a", name: "Keep this name");
        await SeedHistoryEntryAsync("b", name: "Other", summary: "other-summary");
        await svc.SaveGroupAsync("G", new[] { "a", "b" });
        string groupId = svc.Groups[0].Id;
        string entryId = svc.Groups[0].EntryIds[0];
        string blobPath = Path.Combine(_tempDir, "groups", groupId, "blobs", entryId + ".bin");
        await File.WriteAllBytesAsync(blobPath, SerializedTextBlob("old text", withHtml: true));
        bool raised = false;
        svc.GroupsChanged += (_, _) => raised = true;

        bool replaced = await svc.ReplaceGroupEntryTextAsync(groupId, entryId, "new text");

        Assert.True(replaced);
        Assert.True(raised);
        var svc2 = CreateService();
        await svc2.LoadAsync();
        ArchivedGroupEntryInfo edited = svc2.Groups[0].Entries[0];
        Assert.Equal(entryId, edited.Id);
        Assert.Equal("Keep this name", edited.Name);
        Assert.Equal("new text", edited.Summary);
        Assert.Equal("other-summary", svc2.Groups[0].Entries[1].Summary);

        var formats = await svc2.ReadGroupEntryFormatsAsync(groupId, entryId);
        ClipboardFormatInfo only = Assert.Single(formats!.Value);
        Assert.Equal(ClipboardConstants.CF_UNICODETEXT, only.FormatId);
        Assert.Equal("new text", ClipboardHistoryService.ExtractUnicodeText(formats.Value));
    }

    [Fact]
    public async Task ReplaceGroupEntryTextAsync_AutoName_IsRebuilt()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a", name: "old text");
        await svc.SaveGroupAsync("G", new[] { "a" });
        string groupId = svc.Groups[0].Id;
        string entryId = svc.Groups[0].EntryIds[0];
        await File.WriteAllBytesAsync(
            Path.Combine(_tempDir, "groups", groupId, "blobs", entryId + ".bin"),
            SerializedTextBlob("old text"));

        await svc.ReplaceGroupEntryTextAsync(groupId, entryId, "fresh words");

        Assert.Equal("fresh words", svc.Groups[0].Entries[0].Name);
    }

    [Fact]
    public async Task ReplaceGroupEntryTextAsync_UnknownEntry_ReturnsFalse()
    {
        var svc = CreateService();
        await SeedHistoryEntryAsync("a");
        await svc.SaveGroupAsync("G", new[] { "a" });

        Assert.False(await svc.ReplaceGroupEntryTextAsync(svc.Groups[0].Id, "ghost", "x"));
        Assert.False(await svc.ReplaceGroupEntryTextAsync("ghost-group", "ghost", "x"));
    }
}
