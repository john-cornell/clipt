using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Clipt.Models;
using Clipt.Services;
using Clipt.Services.Sync;
using Moq;

namespace Clipt.Tests.Services.Sync;

public class GroupSyncServiceTests
{
    private readonly Mock<IClipboardGroupService> _groupServiceMock = new();
    private readonly Mock<IGroupSyncApiClient> _apiClientMock = new();
    private readonly Mock<IGroupSyncCrypto> _cryptoMock = new();
    private readonly Mock<IGroupSyncStateStore> _stateStoreMock = new();
    private readonly Mock<IGroupEntryBlobReader> _blobReaderMock = new();
    private readonly Mock<ISettingsService> _settingsMock = new();

    private static readonly byte[] FakeKey = new byte[32];

    public GroupSyncServiceTests()
    {
        _settingsMock.Setup(s => s.LoadGroupSyncServerUrl()).Returns((string?)null);
        _settingsMock.Setup(s => s.LoadGroupSyncToken()).Returns((string?)null);
        _settingsMock.Setup(s => s.LoadGroupSyncEnabled()).Returns(false);
        _groupServiceMock.Setup(g => g.Groups).Returns([]);
        _apiClientMock
            .Setup(a => a.GetKdfAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GroupSyncKdfParams([1, 2, 3, 4], 3, 65536, 4));
        _cryptoMock
            .Setup(c => c.DeriveKey(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
            .Returns(FakeKey);
        _stateStoreMock.Setup(s => s.LoadAsync()).ReturnsAsync(new GroupSyncState());
        _apiClientMock
            .Setup(a => a.PullGroupsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GroupSyncPullResult([], 0));
        // A fresh server: no key check yet
        _apiClientMock
            .Setup(a => a.GetKeyCheckAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[]?)null);
    }

    private GroupSyncService CreateService() => new(
        _groupServiceMock.Object,
        _apiClientMock.Object,
        _cryptoMock.Object,
        _stateStoreMock.Object,
        _blobReaderMock.Object,
        _settingsMock.Object);

    private static ClipboardGroup MakeGroup(string id, params string[] entryIds) => new()
    {
        Id = id,
        Name = "Group",
        CreatedUtc = DateTime.UtcNow,
        EntryIds = entryIds.ToList(),
        Entries = entryIds.Select(eid => new ArchivedGroupEntryInfo(
            Id: eid, SourceEntryId: "", Name: "Clip", TimestampUtc: DateTime.UtcNow,
            SequenceNumber: 0, OwnerProcess: "test", OwnerPid: 0, Summary: "Clip",
            ContentType: ContentType.Text, DataSizeBytes: 1, ContentHash: "x")).ToList(),
    };

    [Fact]
    public async Task EnableAsync_ConfiguresApiClientDerivesKeyAndSavesSettings()
    {
        var service = CreateService();

        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");

        _apiClientMock.Verify(a => a.Configure(new Uri("https://sync.example.com/"), "token"), Times.Once);
        _settingsMock.Verify(s => s.SaveGroupSyncServerUrl("https://sync.example.com/"), Times.Once);
        _settingsMock.Verify(s => s.SaveGroupSyncToken("token"), Times.Once);
        _settingsMock.Verify(s => s.SaveGroupSyncEnabled(true), Times.Once);
        Assert.True(service.IsConfigured);
        Assert.True(service.IsUnlocked);
    }

    [Fact]
    public async Task EnableAsync_PushesExistingLocalGroupWithBasedOnVersionZero()
    {
        _groupServiceMock.Setup(g => g.Groups).Returns([MakeGroup("g1", "e1")]);
        _blobReaderMock.Setup(b => b.ReadEntryBlobAsync("g1", "e1")).ReturnsAsync([1, 2, 3]);
        _cryptoMock.Setup(c => c.Encrypt(FakeKey, It.IsAny<byte[]>())).Returns([9, 9, 9]);
        _apiClientMock
            .Setup(a => a.PushGroupAsync("g1", It.IsAny<byte[]>(), 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var service = CreateService();
        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");

        _apiClientMock.Verify(a => a.PushGroupAsync("g1", It.IsAny<byte[]>(), 0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncNowAsync_NotUnlocked_DoesNothing()
    {
        var service = CreateService(); // EnableAsync never called

        await service.SyncNowAsync();

        _apiClientMock.Verify(a => a.PullGroupsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SyncNowAsync_UnchangedGroup_SkipsPush()
    {
        var group = MakeGroup("g1", "e1");
        _groupServiceMock.Setup(g => g.Groups).Returns([group]);
        _blobReaderMock.Setup(b => b.ReadEntryBlobAsync("g1", "e1")).ReturnsAsync([1, 2, 3]);

        GroupSyncEnvelope envelope = GroupSyncEnvelopeConverter.ToEnvelope(group, new Dictionary<string, byte[]> { ["e1"] = [1, 2, 3] });
        string hash = GroupSyncEnvelopeConverter.ComputeContentHash(envelope);
        var state = new GroupSyncState();
        state.Groups["g1"] = new GroupSyncStateEntry { SyncedVersion = 1, ContentHash = hash };
        _stateStoreMock.Setup(s => s.LoadAsync()).ReturnsAsync(state);

        var service = CreateService();
        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");
        _apiClientMock.Invocations.Clear();

        await service.SyncNowAsync();

        _apiClientMock.Verify(a => a.PushGroupAsync(
            It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SyncNowAsync_LocallyDeletedGroup_CallsDeleteGroupAsync()
    {
        var state = new GroupSyncState();
        state.Groups["gone"] = new GroupSyncStateEntry { SyncedVersion = 4, ContentHash = "irrelevant" };
        _stateStoreMock.Setup(s => s.LoadAsync()).ReturnsAsync(state);
        _groupServiceMock.Setup(g => g.Groups).Returns([]); // "gone" no longer exists locally
        _apiClientMock
            .Setup(a => a.DeleteGroupAsync("gone", 4, It.IsAny<CancellationToken>()))
            .ReturnsAsync(5);

        var service = CreateService();
        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");

        _apiClientMock.Verify(a => a.DeleteGroupAsync("gone", 4, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncNowAsync_PullAppliesRemoteGroup_WhenNotLocallyDirty()
    {
        GroupSyncEnvelope envelope = new()
        {
            Name = "Remote Group",
            FolderId = null,
            CreatedUtc = DateTime.UtcNow,
            Entries = [new GroupSyncEnvelopeEntry { Id = "e1", Name = "Clip", TimestampUtc = DateTime.UtcNow, ContentType = ContentType.Text, BlobBase64 = Convert.ToBase64String([1, 2, 3]) }],
        };
        byte[] plaintext = GroupSyncEnvelopeConverter.SerializeToBytes(envelope);
        _apiClientMock
            .Setup(a => a.PullGroupsAsync(0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GroupSyncPullResult([new GroupSyncPulledGroup("remote1", [9, 9, 9], 3, false)], 3));
        _cryptoMock.Setup(c => c.Decrypt(FakeKey, new byte[] { 9, 9, 9 })).Returns(plaintext);

        var service = CreateService();
        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");

        _groupServiceMock.Verify(g => g.ApplyRemoteGroupAsync(
            "remote1", "Remote Group", null, envelope.CreatedUtc,
            It.Is<IReadOnlyList<ArchivedGroupEntryInfo>>(e => e.Count == 1 && e[0].Id == "e1"),
            It.Is<IReadOnlyDictionary<string, byte[]>>(b => b["e1"].SequenceEqual(new byte[] { 1, 2, 3 }))),
            Times.Once);
    }

    [Fact]
    public async Task SyncNowAsync_PullTombstone_DeletesLocalGroupIfPresent()
    {
        _groupServiceMock.Setup(g => g.Groups).Returns([MakeGroup("g1", "e1")]);
        var state = new GroupSyncState();
        state.Groups["g1"] = new GroupSyncStateEntry { SyncedVersion = 2, ContentHash = "will-not-match-anyway" };
        _stateStoreMock.Setup(s => s.LoadAsync()).ReturnsAsync(state);
        _blobReaderMock.Setup(b => b.ReadEntryBlobAsync("g1", "e1")).ReturnsAsync([1, 2, 3]);
        // Make the local content hash match tracked state, so the incoming tombstone isn't skipped as "locally dirty".
        GroupSyncEnvelope localEnvelope = GroupSyncEnvelopeConverter.ToEnvelope(MakeGroup("g1", "e1"), new Dictionary<string, byte[]> { ["e1"] = [1, 2, 3] });
        state.Groups["g1"].ContentHash = GroupSyncEnvelopeConverter.ComputeContentHash(localEnvelope);
        _apiClientMock
            .Setup(a => a.PullGroupsAsync(0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GroupSyncPullResult([new GroupSyncPulledGroup("g1", null, 3, true)], 3));

        var service = CreateService();
        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");

        _groupServiceMock.Verify(g => g.DeleteGroupAsync("g1"), Times.Once);
    }

    [Fact]
    public async Task PushConflict_PullsThenRetriesOnce_ThenSucceeds()
    {
        var group = MakeGroup("g1", "e1");
        _groupServiceMock.Setup(g => g.Groups).Returns([group]);
        _blobReaderMock.Setup(b => b.ReadEntryBlobAsync("g1", "e1")).ReturnsAsync([1, 2, 3]);
        var callCount = 0;
        _apiClientMock
            .Setup(a => a.PushGroupAsync("g1", It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                callCount++;
                return callCount == 1 ? throw new GroupSyncConflictException() : Task.FromResult(9);
            });

        var service = CreateService();
        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");

        Assert.Equal(2, callCount);
        _apiClientMock.Verify(a => a.PullGroupsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.AtLeast(2));
    }

    private static readonly byte[] CheckCiphertext = [7, 7, 7];
    private static readonly byte[] KeyCheckPlain = System.Text.Encoding.UTF8.GetBytes("clipt-group-sync-key-check-v1");

    private static GroupSyncEnvelope MakeEnvelope(string name) => new()
    {
        Name = name,
        FolderId = null,
        CreatedUtc = DateTime.UtcNow,
        Entries = [new GroupSyncEnvelopeEntry { Id = "e1", Name = "Clip", TimestampUtc = DateTime.UtcNow, ContentType = ContentType.Text, BlobBase64 = Convert.ToBase64String([1, 2, 3]) }],
    };

    [Fact]
    public async Task EnableAsync_KeyCheckDoesNotDecrypt_ThrowsWrongPassphraseAndSavesNothing()
    {
        _apiClientMock.Setup(a => a.GetKeyCheckAsync(It.IsAny<CancellationToken>())).ReturnsAsync(CheckCiphertext);
        _cryptoMock.Setup(c => c.Decrypt(FakeKey, CheckCiphertext)).Throws(new AuthenticationTagMismatchException());
        var service = CreateService();

        await Assert.ThrowsAsync<GroupSyncWrongPassphraseException>(
            () => service.EnableAsync(new Uri("https://sync.example.com/"), "token", "wrong"));

        Assert.False(service.IsUnlocked);
        _settingsMock.Verify(s => s.SaveGroupSyncEnabled(true), Times.Never);
        _apiClientMock.Verify(a => a.PushGroupAsync(
            It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UnlockAsync_KeyCheckDecryptsToTheKnownValue_Unlocks()
    {
        _settingsMock.Setup(s => s.LoadGroupSyncServerUrl()).Returns("https://sync.example.com/");
        _settingsMock.Setup(s => s.LoadGroupSyncToken()).Returns("token");
        _apiClientMock.Setup(a => a.GetKeyCheckAsync(It.IsAny<CancellationToken>())).ReturnsAsync(CheckCiphertext);
        _cryptoMock.Setup(c => c.Decrypt(FakeKey, CheckCiphertext)).Returns(KeyCheckPlain);
        var service = CreateService();

        await service.UnlockAsync("right");

        Assert.True(service.IsUnlocked);
        _apiClientMock.Verify(a => a.SetKeyCheckAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnableAsync_NoKeyCheckAndExistingGroupsDontDecrypt_ThrowsWrongPassphrase()
    {
        _apiClientMock
            .Setup(a => a.PullGroupsAsync(0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GroupSyncPullResult([new GroupSyncPulledGroup("g1", [9, 9, 9], 3, false)], 3));
        _cryptoMock.Setup(c => c.Decrypt(FakeKey, new byte[] { 9, 9, 9 })).Throws(new AuthenticationTagMismatchException());
        var service = CreateService();

        await Assert.ThrowsAsync<GroupSyncWrongPassphraseException>(
            () => service.EnableAsync(new Uri("https://sync.example.com/"), "token", "wrong"));

        _apiClientMock.Verify(a => a.SetKeyCheckAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnableAsync_NoKeyCheckOnEmptyServer_SetsTheKeyCheck()
    {
        _cryptoMock.Setup(c => c.Encrypt(FakeKey, It.Is<byte[]>(b => b.SequenceEqual(KeyCheckPlain)))).Returns(CheckCiphertext);
        var service = CreateService();

        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "first device");

        _apiClientMock.Verify(a => a.SetKeyCheckAsync(CheckCiphertext, It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(service.IsUnlocked);
    }

    [Fact]
    public async Task EnableAsync_ServerWithoutKeyCheck_StillUnlocks()
    {
        _apiClientMock.Setup(a => a.GetKeyCheckAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new GroupSyncServerOutdatedException());
        var service = CreateService();

        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");

        Assert.True(service.IsUnlocked);
    }

    [Fact]
    public async Task SyncNowAsync_PulledGroupThatWontDecrypt_IsSkippedReportedAndRetriedLater()
    {
        byte[] good = GroupSyncEnvelopeConverter.SerializeToBytes(MakeEnvelope("Good"));
        var state = new GroupSyncState();
        _stateStoreMock.Setup(s => s.LoadAsync()).ReturnsAsync(state);
        _apiClientMock
            .Setup(a => a.PullGroupsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GroupSyncPullResult(
                [new GroupSyncPulledGroup("bad", [6], 4, false), new GroupSyncPulledGroup("good", [5], 5, false)], 5));
        _cryptoMock.Setup(c => c.Decrypt(FakeKey, new byte[] { 5 })).Returns(good);
        _cryptoMock.Setup(c => c.Decrypt(FakeKey, new byte[] { 6 })).Throws(new AuthenticationTagMismatchException());
        var service = CreateService();

        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");

        _groupServiceMock.Verify(g => g.ApplyRemoteGroupAsync(
            "good", "Good", null, It.IsAny<DateTime>(),
            It.IsAny<IReadOnlyList<ArchivedGroupEntryInfo>>(), It.IsAny<IReadOnlyDictionary<string, byte[]>>()), Times.Once);
        _groupServiceMock.Verify(g => g.ApplyRemoteGroupAsync(
            "bad", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<DateTime>(),
            It.IsAny<IReadOnlyList<ArchivedGroupEntryInfo>>(), It.IsAny<IReadOnlyDictionary<string, byte[]>>()), Times.Never);
        Assert.Contains("can't be decrypted", service.LastError);
        Assert.Equal(3, state.GlobalLastPulledVersion);
    }

    [Fact]
    public async Task SyncNowAsync_GroupWithMissingClipFile_IsNotUploadedAndIsReported()
    {
        var group = MakeGroup("g1", "e1");
        _groupServiceMock.Setup(g => g.Groups).Returns([group]);
        _blobReaderMock.Setup(b => b.ReadEntryBlobAsync("g1", "e1")).ThrowsAsync(new FileNotFoundException("gone"));
        var service = CreateService();

        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");

        _apiClientMock.Verify(a => a.PushGroupAsync(
            It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains("wasn't uploaded", service.LastError);
    }

    [Fact]
    public async Task SyncNowAsync_ServerUnreachable_SetsLastErrorAndRaisesStatusChanged()
    {
        var service = CreateService();
        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");
        _apiClientMock
            .Setup(a => a.PullGroupsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("no route"));
        bool raised = false;
        service.StatusChanged += (_, _) => raised = true;

        await Assert.ThrowsAsync<HttpRequestException>(() => service.SyncNowAsync());

        Assert.True(raised);
        Assert.Contains("Couldn't reach the sync server", service.LastError);
    }

    [Fact]
    public async Task RestoreVersionAsync_PushesOldCopyOnTopOfCurrentAndAppliesItHere()
    {
        var service = CreateService();
        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");
        byte[] oldCiphertext = [4, 4];
        GroupSyncEnvelope oldEnvelope = MakeEnvelope("Before the mess");
        _apiClientMock.Setup(a => a.GetHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new GroupSyncVersionInfo("g1", 12, DateTime.UtcNow, true, 10),
            new GroupSyncVersionInfo("g1", 8, DateTime.UtcNow.AddDays(-1), false, 10),
        ]);
        _apiClientMock.Setup(a => a.GetHistoryVersionAsync("g1", 8, It.IsAny<CancellationToken>())).ReturnsAsync(oldCiphertext);
        _cryptoMock.Setup(c => c.Decrypt(FakeKey, oldCiphertext)).Returns(GroupSyncEnvelopeConverter.SerializeToBytes(oldEnvelope));
        _apiClientMock.Setup(a => a.PushGroupAsync("g1", oldCiphertext, 12, It.IsAny<CancellationToken>())).ReturnsAsync(13);

        await service.RestoreVersionAsync("g1", 8);

        _apiClientMock.Verify(a => a.PushGroupAsync("g1", oldCiphertext, 12, It.IsAny<CancellationToken>()), Times.Once);
        _groupServiceMock.Verify(g => g.ApplyRemoteGroupAsync(
            "g1", "Before the mess", null, oldEnvelope.CreatedUtc,
            It.IsAny<IReadOnlyList<ArchivedGroupEntryInfo>>(), It.IsAny<IReadOnlyDictionary<string, byte[]>>()), Times.Once);
    }

    [Fact]
    public async Task RestoreVersionAsync_VersionThisKeyCantOpen_PushesNothing()
    {
        var service = CreateService();
        await service.EnableAsync(new Uri("https://sync.example.com/"), "token", "passphrase");
        _apiClientMock.Setup(a => a.GetHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new GroupSyncVersionInfo("g1", 3, DateTime.UtcNow, false, 1)]);
        _apiClientMock.Setup(a => a.GetHistoryVersionAsync("g1", 2, It.IsAny<CancellationToken>())).ReturnsAsync([1]);
        _cryptoMock.Setup(c => c.Decrypt(FakeKey, new byte[] { 1 })).Throws(new AuthenticationTagMismatchException());

        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => service.RestoreVersionAsync("g1", 2));

        _apiClientMock.Verify(a => a.PushGroupAsync(
            It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
