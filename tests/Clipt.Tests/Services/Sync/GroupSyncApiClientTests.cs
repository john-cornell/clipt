using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Clipt.Services.Sync;

namespace Clipt.Tests.Services.Sync;

public class GroupSyncApiClientTests
{
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastRequestBody { get; private set; }
        public required Func<HttpRequestMessage, HttpResponseMessage> Respond { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastRequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return Respond(request);
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object body) => new(status)
    {
        Content = JsonContent.Create(body),
    };

    private static object KdfBody() => new
    {
        salt = Convert.ToBase64String([1, 2, 3, 4]),
        argon2_time_cost = 3,
        argon2_memory_cost_kib = 65536,
        argon2_parallelism = 4,
    };

    [Fact]
    public async Task Configure_ThenGetKdfAsync_SendsRequestAgainstConfiguredBaseAddressAndToken()
    {
        var handler = new StubHttpMessageHandler { Respond = _ => JsonResponse(HttpStatusCode.OK, KdfBody()) };
        var client = new GroupSyncApiClient(new HttpClient(handler));

        client.Configure(new Uri("https://sync.example.com/"), "my-token");
        await client.GetKdfAsync();

        Assert.Equal(new Uri("https://sync.example.com/kdf"), handler.LastRequest!.RequestUri);
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization!.Scheme);
        Assert.Equal("my-token", handler.LastRequest.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Configure_CalledTwiceOnSameHttpClientAfterARequestAlreadySent_DoesNotThrow()
    {
        // Regression test: HttpClient forbids changing BaseAddress/DefaultRequestHeaders after it has sent a
        // request. GroupSyncApiClient must never rely on those — Configure must be callable any number of
        // times (Enable, then later Unlock, in the same running app) against the same long-lived HttpClient.
        var handler = new StubHttpMessageHandler { Respond = _ => JsonResponse(HttpStatusCode.OK, KdfBody()) };
        var httpClient = new HttpClient(handler);
        var client = new GroupSyncApiClient(httpClient);

        client.Configure(new Uri("https://first.example.com/"), "first-token");
        await client.GetKdfAsync(); // sends a real request on httpClient

        client.Configure(new Uri("https://second.example.com/"), "second-token");
        await client.GetKdfAsync(); // must not throw InvalidOperationException from HttpClient

        Assert.Equal(new Uri("https://second.example.com/kdf"), handler.LastRequest!.RequestUri);
        Assert.Equal("second-token", handler.LastRequest.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task GetKdfAsync_ParsesResponse()
    {
        var handler = new StubHttpMessageHandler { Respond = _ => JsonResponse(HttpStatusCode.OK, KdfBody()) };
        var client = new GroupSyncApiClient(new HttpClient(handler));
        client.Configure(new Uri("https://sync.example.com/"), "token");

        GroupSyncKdfParams result = await client.GetKdfAsync();

        Assert.Equal([1, 2, 3, 4], result.Salt);
        Assert.Equal(3, result.TimeCost);
        Assert.Equal(65536, result.MemoryCostKib);
        Assert.Equal(4, result.Parallelism);
    }

    [Fact]
    public async Task PullGroupsAsync_ParsesGroupsAndTombstones()
    {
        string ciphertextBase64 = Convert.ToBase64String([9, 9, 9]);
        var handler = new StubHttpMessageHandler
        {
            Respond = _ => JsonResponse(HttpStatusCode.OK, new
            {
                groups = new object[]
                {
                    new { id = "g1", ciphertext = ciphertextBase64, version = 5, updated_at = "2026-01-01T00:00:00Z", deleted = false },
                    new { id = "g2", ciphertext = (string?)null, version = 6, updated_at = "2026-01-01T00:00:00Z", deleted = true },
                },
                latest_version = 6,
            }),
        };
        var client = new GroupSyncApiClient(new HttpClient(handler));
        client.Configure(new Uri("https://sync.example.com/"), "token");

        GroupSyncPullResult result = await client.PullGroupsAsync(since: 0);

        Assert.Equal(6, result.LatestVersion);
        Assert.Equal(2, result.Groups.Count);
        Assert.Equal([9, 9, 9], result.Groups[0].Ciphertext);
        Assert.False(result.Groups[0].Deleted);
        Assert.Null(result.Groups[1].Ciphertext);
        Assert.True(result.Groups[1].Deleted);
    }

    [Fact]
    public async Task PushGroupAsync_Success_ReturnsNewVersion()
    {
        var handler = new StubHttpMessageHandler
        {
            Respond = _ => JsonResponse(HttpStatusCode.OK, new { id = "g1", version = 7 }),
        };
        var client = new GroupSyncApiClient(new HttpClient(handler));
        client.Configure(new Uri("https://sync.example.com/"), "token");

        int version = await client.PushGroupAsync("g1", [1, 2, 3], basedOnVersion: 6);

        Assert.Equal(7, version);
    }

    [Fact]
    public async Task PushGroupAsync_Conflict_ThrowsGroupSyncConflictException()
    {
        var handler = new StubHttpMessageHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.Conflict) };
        var client = new GroupSyncApiClient(new HttpClient(handler));
        client.Configure(new Uri("https://sync.example.com/"), "token");

        await Assert.ThrowsAsync<GroupSyncConflictException>(() => client.PushGroupAsync("g1", [1], basedOnVersion: 0));
    }

    [Fact]
    public async Task DeleteGroupAsync_Conflict_ThrowsGroupSyncConflictException()
    {
        var handler = new StubHttpMessageHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.Conflict) };
        var client = new GroupSyncApiClient(new HttpClient(handler));
        client.Configure(new Uri("https://sync.example.com/"), "token");

        await Assert.ThrowsAsync<GroupSyncConflictException>(() => client.DeleteGroupAsync("g1", basedOnVersion: 3));
    }

    [Fact]
    public async Task GetKdfAsync_BeforeConfigure_ThrowsInvalidOperationException()
    {
        var handler = new StubHttpMessageHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) };
        var client = new GroupSyncApiClient(new HttpClient(handler));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetKdfAsync());
    }

    private static GroupSyncApiClient ConfiguredClient(StubHttpMessageHandler handler)
    {
        var client = new GroupSyncApiClient(new HttpClient(handler));
        client.Configure(new Uri("https://sync.example.com/"), "t");
        return client;
    }

    [Fact]
    public async Task GetKeyCheckAsync_OldServerWithoutTheRoute_ThrowsOutdated()
    {
        var client = ConfiguredClient(new StubHttpMessageHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) });

        await Assert.ThrowsAsync<GroupSyncServerOutdatedException>(() => client.GetKeyCheckAsync());
    }

    [Fact]
    public async Task GetKeyCheckAsync_NotSetYet_ReturnsNull()
    {
        var client = ConfiguredClient(new StubHttpMessageHandler { Respond = _ => JsonResponse(HttpStatusCode.OK, new { ciphertext = (string?)null }) });

        Assert.Null(await client.GetKeyCheckAsync());
    }

    [Fact]
    public async Task SetKeyCheckAsync_AlreadySet_ThrowsConflict()
    {
        var client = ConfiguredClient(new StubHttpMessageHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.Conflict) });

        await Assert.ThrowsAsync<GroupSyncConflictException>(() => client.SetKeyCheckAsync([1]));
    }

    [Fact]
    public async Task GetHistoryAsync_ParsesVersionsAsUtc()
    {
        var handler = new StubHttpMessageHandler
        {
            Respond = _ => JsonResponse(HttpStatusCode.OK, new
            {
                versions = new[]
                {
                    new { group_id = "g1", version = 5, updated_at = "2026-12-03T01:02:03+00:00", deleted = true, size = 42 },
                },
            }),
        };
        var client = ConfiguredClient(handler);

        IReadOnlyList<GroupSyncVersionInfo> history = await client.GetHistoryAsync();

        GroupSyncVersionInfo v = Assert.Single(history);
        Assert.Equal(new Uri("https://sync.example.com/history"), handler.LastRequest!.RequestUri);
        Assert.Equal(("g1", 5, true, 42L), (v.GroupId, v.Version, v.Deleted, v.SizeBytes));
        Assert.Equal(new DateTime(2026, 12, 3, 1, 2, 3, DateTimeKind.Utc), v.UpdatedUtc);
        Assert.Equal(DateTimeKind.Utc, v.UpdatedUtc.Kind);
    }

    [Fact]
    public async Task GetHistoryVersionAsync_DecodesCiphertext()
    {
        var handler = new StubHttpMessageHandler
        {
            Respond = _ => JsonResponse(HttpStatusCode.OK, new { group_id = "g 1", version = 2, ciphertext = Convert.ToBase64String([8, 9]) }),
        };
        var client = ConfiguredClient(handler);

        byte[] content = await client.GetHistoryVersionAsync("g 1", 2);

        Assert.Equal(new byte[] { 8, 9 }, content);
        Assert.Equal("/history/g%201/2", handler.LastRequest!.RequestUri!.AbsolutePath);
    }
}
