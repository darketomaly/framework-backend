using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesShareGrantsApiTests
{
    [Fact]
    public async Task Asset_UploadFinalizeAttachAndRead_AreAuthenticatedAndIdempotent()
    {
        var repository = new TestAssetRepository();
        var storage = new TestAssetStore();
        await using var fixture = await CreateFixtureAsync(assetOptions: new() { Enabled = true },
            assetRepository: repository, assetStore: storage);
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await fixture.Client.PostAsJsonAsync("/v1/notes/assets", AssetManifest(asset))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssetCreateAsync(fixture, asset)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssetCreateAsync(fixture, asset)).StatusCode);
        Assert.Single(repository.Rows);
        Assert.Equal(HttpStatusCode.Conflict, (await AssetFinalizeAsync(fixture, asset)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssetUploadAsync(fixture, asset, bytes)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssetUploadAsync(fixture, asset, bytes)).StatusCode);
        var finalized = await AssetFinalizeAsync(fixture, asset);
        Assert.Equal(HttpStatusCode.OK, finalized.StatusCode);
        using (var response = JsonDocument.Parse(await finalized.Content.ReadAsStringAsync()))
        {
            Assert.Equal("notes-assets.v1", response.RootElement.GetProperty("contractVersion").GetString());
            Assert.Equal("finalized", response.RootElement.GetProperty("asset").GetProperty("state").GetString());
        }
        var reads = storage.Reads;
        Assert.Equal(HttpStatusCode.OK, (await AssetFinalizeAsync(fixture, asset)).StatusCode);
        Assert.Equal(reads, storage.Reads);
        Assert.Equal(HttpStatusCode.OK, (await AssetUploadAsync(fixture, asset, bytes)).StatusCode);
        Assert.Equal(2, storage.Puts);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, asset, 8101, "company")).StatusCode);
        var save = await AssetSaveAsync(fixture, AssetDocument(asset.Id), 0);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var read = await AssetReadAsync(fixture, asset, 8101, "company");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(bytes, await read.Content.ReadAsByteArrayAsync());
        Assert.Equal("image/png", read.Content.Headers.ContentType?.MediaType);
        Assert.True(read.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", read.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await fixture.Client.GetAsync($"/v1/notes/assets/{asset.Id}/content?boardId=company")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, asset, 8103, "company")).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Asset_MissingConfigurationNeverReportsSuccess(bool enabled)
    {
        await using var fixture = await CreateFixtureAsync(assetOptions: new() { Enabled = enabled },
            assetStore: new TestAssetStore { IsConfigured = false });
        var asset = NotesAssetTestImages.Asset(NotesAssetTestImages.Raster());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await AssetCreateAsync(fixture, asset)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssetSaveAsync(fixture, AssetDocument(null), 0)).StatusCode);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("sha")]
    [InlineData("type")]
    [InlineData("size")]
    [InlineData("board")]
    [InlineData("workspace")]
    [InlineData("owner")]
    public async Task Asset_RejectsInvalidReservations(string field)
    {
        var repository = new TestAssetRepository();
        await using var fixture = await CreateFixtureAsync(assetOptions: new() { Enabled = true }, assetRepository: repository);
        var asset = NotesAssetTestImages.Asset(NotesAssetTestImages.Raster());
        asset = field switch
        {
            "id" => asset with { Id = Guid.Empty },
            "sha" => asset with { Sha256 = "not-a-digest" },
            "type" => asset with { ContentType = "image/svg+xml" },
            "size" => asset with { ByteLength = 10 * 1024 * 1024 + 1 },
            "board" => asset with { UploadBoardId = "" },
            "workspace" => asset with { WorkspaceId = new string('w', 1000) },
            _ => asset with { OwnerUserId = 0 }
        };
        Assert.False((await AssetCreateAsync(fixture, asset)).IsSuccessStatusCode);
        Assert.Empty(repository.Rows);
    }

    [Fact]
    public async Task Asset_RejectsConflictingIdentityExpiredUploadsAndUnboundedManifests()
    {
        var repository = new TestAssetRepository();
        await using var fixture = await CreateFixtureAsync(assetOptions: new() { Enabled = true }, assetRepository: repository);
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes);
        Assert.Equal(HttpStatusCode.OK, (await AssetCreateAsync(fixture, asset)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await AssetCreateAsync(fixture, asset with { Sha256 = new string('a', 64) })).StatusCode);
        repository.Rows[asset.Id] = repository.Rows[asset.Id] with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) };
        Assert.Equal(HttpStatusCode.Gone, (await AssetCreateAsync(fixture, asset)).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await AssetUploadAsync(fixture, asset, bytes)).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await AssetFinalizeAsync(fixture, asset)).StatusCode);
        var oversized = await SendAuthorizedJsonAsync(fixture.Client, CreateSessionToken(8101, "owner"),
            HttpMethod.Post, "/v1/notes/assets", "{\"padding\":\"" + new string('p', 4096) + "\"}");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/notes/assets/{asset.Id}/finalize");
        request.Headers.Add("Cookie", $"{SessionCookieName}={CreateSessionToken(8101, "owner")}");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await fixture.Client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Asset_FailedUploadsAndFinalizationRetainTheSameRetryIdentity()
    {
        var repository = new TestAssetRepository { FailNextUploadCommit = true };
        var storage = new TestAssetStore();
        await using var fixture = await CreateFixtureAsync(assetOptions: new() { Enabled = true },
            assetRepository: repository, assetStore: storage);
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes);
        await AssetCreateAsync(fixture, asset);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await AssetUploadAsync(fixture, asset, bytes)).StatusCode);
        Assert.Equal("pending", repository.Rows[asset.Id].State);
        Assert.Single(storage.Objects);
        Assert.Equal(HttpStatusCode.OK, (await AssetUploadAsync(fixture, asset, bytes)).StatusCode);
        storage.FailRead = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await AssetFinalizeAsync(fixture, asset)).StatusCode);
        Assert.Equal("uploaded", repository.Rows[asset.Id].State);
        storage.FailRead = false;
        storage.Objects[asset.Id][^1] ^= 1;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await AssetFinalizeAsync(fixture, asset)).StatusCode);
        storage.Objects[asset.Id] = bytes;
        Assert.Equal(HttpStatusCode.OK, (await AssetFinalizeAsync(fixture, asset)).StatusCode);
        Assert.Single(repository.Rows);
        var changed = bytes.ToArray();
        changed[^1] ^= 1;
        Assert.Equal(HttpStatusCode.Conflict, (await AssetUploadAsync(fixture, asset, changed)).StatusCode);
        Assert.Equal("finalized", repository.Rows[asset.Id].State);
    }

    [Fact]
    public async Task Asset_ProviderFailuresDeadlinesAndBusyResponsesReleaseTheirLeases()
    {
        var storage = new TestAssetStore { FailPut = true };
        await using var fixture = await CreateFixtureAsync(assetOptions: new() { Enabled = true, DeadlineSeconds = 1 },
            assetStore: storage);
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes);
        await AssetCreateAsync(fixture, asset);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await AssetUploadAsync(fixture, asset, bytes)).StatusCode);
        var service = fixture.App.Services.GetRequiredService<NotesAssetService>();
        using (service.Enter(8101, true))
        using (service.Enter(8101, true))
        {
            var busy = await AssetUploadAsync(fixture, asset, bytes);
            Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), busy.Headers.RetryAfter?.Delta);
        }
        storage.FailPut = false;
        storage.HoldPut = true;
        Assert.Equal(HttpStatusCode.GatewayTimeout, (await AssetUploadAsync(fixture, asset, bytes)).StatusCode);
        storage.HoldPut = false;
        Assert.Equal(HttpStatusCode.OK, (await AssetUploadAsync(fixture, asset, bytes)).StatusCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Asset_HeldWritesRecheckEditAccessBeforeAcknowledgement(bool finalize, bool revoke)
    {
        var grants = new InMemoryNotesShareGrantRepository();
        var repository = new TestAssetRepository();
        var storage = new TestAssetStore();
        await using var fixture = await CreateFixtureAsync(grantRepository: grants,
            assetOptions: new() { Enabled = true, MaxConcurrentWrites = 1, MaxWritesPerActor = 1 },
            assetRepository: repository, assetStore: storage);
        fixture.Documents.Upsert(8101, "default", AssetDocument(null));
        var grant = await AssetGrantAsync(grants, "editor");
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes, actor: 8102);
        Assert.Equal(HttpStatusCode.OK, (await AssetCreateAsync(fixture, asset)).StatusCode);
        if (finalize)
            Assert.Equal(HttpStatusCode.OK, (await AssetUploadAsync(fixture, asset, bytes)).StatusCode);
        storage.HoldPut = !finalize;
        storage.HoldRead = finalize;
        var held = finalize ? AssetFinalizeAsync(fixture, asset) : AssetUploadAsync(fixture, asset, bytes);
        await (finalize ? storage.ReadStarted : storage.PutStarted).Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (revoke) await grants.RevokeActiveGrantAsync(8101, "default", grant.GrantId, 8101, default);
        else await AssetGrantAsync(grants, "viewer");
        storage.ReleasePut.TrySetResult();
        storage.ReleaseRead.TrySetResult();
        using var denied = await held;
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(finalize ? "uploaded" : "pending", repository.Rows[asset.Id].State);
        using (fixture.App.Services.GetRequiredService<NotesAssetService>().Enter(8102, true)) { }

        await AssetGrantAsync(grants, "editor");
        storage.HoldPut = false;
        storage.HoldRead = false;
        using var retry = finalize ? await AssetFinalizeAsync(fixture, asset) : await AssetUploadAsync(fixture, asset, bytes);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(finalize ? "finalized" : "uploaded", repository.Rows[asset.Id].State);
        Assert.Single(repository.Rows);
        Assert.Equal(bytes, storage.Objects[asset.Id]);
    }

    [Theory]
    [InlineData("https://notes.darketomaly.com", true)]
    [InlineData("https://darketomaly.com", true)]
    [InlineData("https://untrusted.example", false)]
    public async Task Asset_UploadPreflightAllowsOnlyCredentialedNotesOrigins(string origin, bool allowed)
    {
        await using var fixture = await CreateFixtureAsync(assetOptions: new() { Enabled = true });
        using var request = new HttpRequestMessage(HttpMethod.Options,
            $"/v1/notes/assets/{Guid.NewGuid()}/content");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "PUT");
        request.Headers.Add("Access-Control-Request-Headers", "content-type");
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(allowed, response.Headers.Contains("Access-Control-Allow-Origin"));
        if (allowed)
        {
            Assert.Equal(origin, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
            Assert.Equal("true", response.Headers.GetValues("Access-Control-Allow-Credentials").Single());
            Assert.Contains("PUT", response.Headers.GetValues("Access-Control-Allow-Methods"));
            Assert.Contains("content-type", response.Headers.GetValues("Access-Control-Allow-Headers"));
        }
    }

    [Fact]
    public async Task Asset_SharedUploadsAndReadsFollowCurrentReferencesAndRevocations()
    {
        var grants = new InMemoryNotesShareGrantRepository();
        var repository = new TestAssetRepository();
        var storage = new TestAssetStore();
        await using var fixture = await CreateFixtureAsync(grantRepository: grants,
            assetOptions: new() { Enabled = true }, assetRepository: repository, assetStore: storage);
        fixture.Documents.Upsert(8101, "default", AssetDocument(null));
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes, actor: 8102);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetCreateAsync(fixture, asset)).StatusCode);
        await AssetGrantAsync(grants, "viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetCreateAsync(fixture, asset)).StatusCode);
        await AssetGrantAsync(grants, "editor");
        await AssetCreateAsync(fixture, asset);
        await AssetUploadAsync(fixture, asset, bytes);
        await AssetFinalizeAsync(fixture, asset);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetUploadAsync(fixture, asset, bytes, actor: 8101)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssetSaveAsync(fixture, AssetDocument(asset.Id, root: "company"),
            1, actor: 8102, scoped: true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssetReadAsync(fixture, asset, 8102, "company")).StatusCode);
        fixture.Documents.Upsert(8101, "default", AssetDocument(asset.Id, imageBoard: "private"));
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, asset, 8102, "company")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, asset, 8102, "private")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssetReadAsync(fixture, asset, 8101, "private")).StatusCode);
        fixture.Documents.Upsert(8101, "default", AssetDocument(asset.Id));
        var grant = await AssetGrantAsync(grants, "editor");
        await grants.RevokeActiveGrantAsync(8101, "default", grant.GrantId, 8101, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, asset, 8102, "company")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetFinalizeAsync(fixture, asset)).StatusCode);
        fixture.Documents.Upsert(8101, "default", AssetDocument(null));
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, asset, 8101, "company")).StatusCode);
    }

    [Fact]
    public async Task Asset_SaveRejectsPrivateGuessesAndCrossScopeReferencesButAllowsReadableCopies()
    {
        var grants = new InMemoryNotesShareGrantRepository();
        var repository = new TestAssetRepository();
        var storage = new TestAssetStore();
        await using var fixture = await CreateFixtureAsync(grantRepository: grants,
            assetOptions: new() { Enabled = true }, assetRepository: repository, assetStore: storage);
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes);
        await AssetCreateAsync(fixture, asset);
        await AssetUploadAsync(fixture, asset, bytes);
        await AssetFinalizeAsync(fixture, asset);
        fixture.Documents.Upsert(8101, "default", AssetDocument(asset.Id, imageBoard: "private"));
        await AssetGrantAsync(grants, "editor");
        Assert.Equal(HttpStatusCode.OK, (await AssetSaveAsync(fixture, AssetDocument(null, root: "company"), 1, 8102, true)).StatusCode);
        fixture.Documents.Upsert(8101, "default", AssetDocument(asset.Id, imageBoard: "private"));
        var guessed = await AssetSaveAsync(fixture, AssetDocument(asset.Id, root: "company"), 1, 8102, true);
        Assert.Equal(HttpStatusCode.Forbidden, guessed.StatusCode);
        fixture.Documents.Upsert(8101, "default", AssetDocument(asset.Id));
        var copy = AssetDocument(asset.Id, root: "company").Replace("\"image-1\"", "\"image-copy\"");
        Assert.Equal(HttpStatusCode.OK, (await AssetSaveAsync(fixture, copy, 1, 8102, true)).StatusCode);
        foreach (var foreign in new[]
        {
            asset with { Id = Guid.NewGuid(), OwnerUserId = 8103, State = "finalized", Width = 2, Height = 2 },
            asset with { Id = Guid.NewGuid(), WorkspaceId = "other", State = "finalized", Width = 2, Height = 2 },
            asset with { Id = Guid.NewGuid(), State = "uploaded", Width = 2, Height = 2 }
        })
        {
            repository.Rows[foreign.Id] = foreign;
            Assert.Equal(HttpStatusCode.BadRequest, (await AssetSaveAsync(fixture, AssetDocument(foreign.Id), 2)).StatusCode);
            if (foreign.State == "finalized")
                Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, foreign, 8101, "company")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await AssetSaveAsync(fixture,
            AssetDocument(asset.Id).Replace(asset.Id.ToString(), "not-an-asset-id"), 2)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Asset_HeldReadsRecheckMovesAndRevocationsBeforeReturningBytes(bool revoke)
    {
        var storage = new TestAssetStore();
        var grants = new InMemoryNotesShareGrantRepository();
        await using var fixture = await CreateFixtureAsync(grantRepository: grants,
            assetOptions: new() { Enabled = true }, assetStore: storage);
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes);
        await AssetCreateAsync(fixture, asset);
        await AssetUploadAsync(fixture, asset, bytes);
        await AssetFinalizeAsync(fixture, asset);
        fixture.Documents.Upsert(8101, "default", AssetDocument(asset.Id));
        var grant = await AssetGrantAsync(grants, "viewer");
        storage.HoldRead = true;
        var read = AssetReadAsync(fixture, asset, 8102, "company");
        await storage.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (revoke) await grants.RevokeActiveGrantAsync(8101, "default", grant.GrantId, 8101, default);
        else fixture.Documents.Upsert(8101, "default", AssetDocument(asset.Id, imageBoard: "private"));
        storage.ReleaseRead.TrySetResult();
        var denied = await read;
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("application/json", denied.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Asset_GroupBackgroundReferencesUseTheContainingBoardsAccess()
    {
        var grants = new InMemoryNotesShareGrantRepository();
        await using var fixture = await CreateFixtureAsync(grantRepository: grants, assetOptions: new() { Enabled = true });
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes);
        await AssetCreateAsync(fixture, asset);
        await AssetUploadAsync(fixture, asset, bytes);
        await AssetFinalizeAsync(fixture, asset);
        var document = AssetDocument(null).Replace("\"id\":\"group-company\"",
            $"\"id\":\"group-company\",\"backgroundAssetId\":\"{asset.Id}\"");
        Assert.Equal(HttpStatusCode.OK, (await AssetSaveAsync(fixture, document, 0)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssetReadAsync(fixture, asset, 8101, "home")).StatusCode);
        await AssetGrantAsync(grants, "viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, asset, 8102, "home")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, asset, 8102, "company")).StatusCode);
    }

    [Fact]
    public async Task Asset_ReadLeaseCoversSlowHttpDeliveryNotJustObjectFetch()
    {
        await using var fixture = await CreateFixtureAsync(assetOptions: new()
            { Enabled = true, MaxConcurrentReads = 1, MaxReadsPerActor = 1 });
        var bytes = NotesAssetTestImages.Raster(width: 512, height: 512, noise: true);
        var asset = NotesAssetTestImages.Asset(bytes);
        await AssetCreateAsync(fixture, asset);
        await AssetUploadAsync(fixture, asset, bytes);
        await AssetFinalizeAsync(fixture, asset);
        await AssetSaveAsync(fixture, AssetDocument(asset.Id), 0);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/notes/assets/{asset.Id}/content?boardId=company");
        request.Headers.Add("Cookie", $"{SessionCookieName}={CreateSessionToken(8101, "actor")}");
        using var held = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, held.StatusCode);
        var service = fixture.App.Services.GetRequiredService<NotesAssetService>();
        Assert.Equal(429, Assert.Throws<NotesAssetException>(() => service.Enter(8101, false)).Status);
        Assert.Equal(bytes, await held.Content.ReadAsByteArrayAsync());
        for (var attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                using var lease = service.Enter(8101, false);
                return;
            }
            catch (NotesAssetException exception) when (exception.Code == "asset_busy")
            {
                await Task.Delay(10);
            }
        }
        Assert.Fail("Completed HTTP delivery did not release the read lease.");
    }

    [Fact]
    public async Task Asset_MetadataSeparatesCreatorStagingFromCurrentReadAccess()
    {
        var grants = new InMemoryNotesShareGrantRepository();
        await using var fixture = await CreateFixtureAsync(grantRepository: grants, assetOptions: new() { Enabled = true });
        fixture.Documents.Upsert(8101, "default", AssetDocument(null));
        await AssetGrantAsync(grants, "editor");
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes, actor: 8102);
        await AssetCreateAsync(fixture, asset);
        Assert.Equal(HttpStatusCode.OK, (await AssetGetAsync(fixture, asset, 8102, "")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetGetAsync(fixture, asset, 8102, "?boardId=company")).StatusCode);
        await AssetUploadAsync(fixture, asset, bytes);
        await AssetFinalizeAsync(fixture, asset);
        await AssetSaveAsync(fixture, AssetDocument(asset.Id), 1);
        await AssetGrantAsync(grants, "viewer");
        Assert.Equal(HttpStatusCode.OK, (await AssetGetAsync(fixture, asset, 8102, "?boardId=company")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetGetAsync(fixture, asset, 8102, "")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetGetAsync(fixture, asset, 8103, "?boardId=company")).StatusCode);
        await AssetSaveAsync(fixture, AssetDocument(asset.Id, imageBoard: "private"), 2);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetGetAsync(fixture, asset, 8102, "?boardId=company")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssetGetAsync(fixture, asset, 8102, "?boardId=private")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssetGetAsync(fixture, asset, 8101, "?boardId=private")).StatusCode);
    }

    [Fact]
    public async Task Asset_SharedCreatorCannotReattachAnAssetMovedToAnUnreadableBoard()
    {
        var grants = new InMemoryNotesShareGrantRepository();
        await using var fixture = await CreateFixtureAsync(grantRepository: grants, assetOptions: new() { Enabled = true });
        fixture.Documents.Upsert(8101, "default", AssetDocument(null));
        await AssetGrantAsync(grants, "editor");
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes, actor: 8102);
        await AssetCreateAsync(fixture, asset);
        await AssetUploadAsync(fixture, asset, bytes);
        await AssetFinalizeAsync(fixture, asset);
        Assert.Equal(HttpStatusCode.OK, (await AssetSaveAsync(fixture, AssetDocument(asset.Id), 1)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await AssetSaveAsync(fixture, AssetDocument(asset.Id, imageBoard: "private"), 2)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await AssetSaveAsync(fixture, AssetDocument(asset.Id, root: "company"), 3, 8102, true)).StatusCode);
        await grants.UpsertActiveGrantAsync(new(8101, "default", "private", 8102, "collaborator", null, "viewer", 8101), default);
        Assert.Equal(HttpStatusCode.OK,
            (await AssetSaveAsync(fixture, AssetDocument(asset.Id, root: "company"), 3, 8102, true)).StatusCode);
    }

    private static object AssetManifest(NotesAsset asset) => new
    {
        assetId = asset.Id, workspaceId = asset.WorkspaceId, ownerUserId = asset.OwnerUserId,
        boardId = asset.UploadBoardId, contentType = asset.ContentType, byteLength = asset.ByteLength, sha256 = asset.Sha256
    };

    private static Task<HttpResponseMessage> AssetCreateAsync(TestFixture fixture, NotesAsset asset) =>
        SendAuthorizedJsonAsync(fixture.Client, CreateSessionToken(asset.CreatedByUserId, "actor"),
            HttpMethod.Post, "/v1/notes/assets", JsonSerializer.Serialize(AssetManifest(asset)));

    private static async Task<HttpResponseMessage> AssetUploadAsync(TestFixture fixture, NotesAsset asset, byte[] bytes, long? actor = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/v1/notes/assets/{asset.Id}/content");
        request.Headers.Add("Cookie", $"{SessionCookieName}={CreateSessionToken(actor ?? asset.CreatedByUserId, "actor")}");
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(asset.ContentType);
        return await fixture.Client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> AssetFinalizeAsync(TestFixture fixture, NotesAsset asset) =>
        SendAuthorizedJsonAsync(fixture.Client, CreateSessionToken(asset.CreatedByUserId, "actor"),
            HttpMethod.Post, $"/v1/notes/assets/{asset.Id}/finalize", "{}");

    private static Task<HttpResponseMessage> AssetReadAsync(TestFixture fixture, NotesAsset asset, long actor, string board) =>
        AssetGetAsync(fixture, asset, actor, $"/content?boardId={board}");

    private static async Task<HttpResponseMessage> AssetGetAsync(TestFixture fixture, NotesAsset asset, long actor, string suffix)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/notes/assets/{asset.Id}{suffix}");
        request.Headers.Add("Cookie", $"{SessionCookieName}={CreateSessionToken(actor, "actor")}");
        return await fixture.Client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> AssetSaveAsync(TestFixture fixture, string document, long version,
        long actor = 8101, bool scoped = false)
    {
        using var parsed = JsonDocument.Parse(document);
        return SendAuthorizedJsonAsync(fixture.Client, CreateSessionToken(actor, "actor"),
            HttpMethod.Put, "/v1/notes/document",
            JsonSerializer.Serialize(new { workspaceId = "default", baseVersion = version, document = parsed.RootElement,
                ownerUserId = scoped ? (long?)8101 : null, scopeRootBoardId = scoped ? "company" : null }));
    }

    private static async Task<NotesShareGrantRecord> AssetGrantAsync(InMemoryNotesShareGrantRepository grants, string role) =>
        (await grants.UpsertActiveGrantAsync(new(8101, "default", "company", 8102, "collaborator", null, role, 8101, null), default)).Grant;

    private static string AssetDocument(Guid? assetId, string root = "home", string imageBoard = "company")
    {
        object Board(string id) => new
        {
            id, title = id, connections = Array.Empty<object>(),
            items = assetId is not null && id == imageBoard
                ? new object[] { new { id = "image-1", type = "image", assetId } } : []
        };
        var rootBoard = root == "home" ? (object)new
        {
            id = "home", title = "Home", connections = Array.Empty<object>(), items = new object[]
            {
                new { id = "group-company", type = "group", title = "Company", board = Board("company") },
                new { id = "group-private", type = "group", title = "Private", board = Board("private") }
            }
        } : Board(root);
        return JsonSerializer.Serialize(new { version = 1, rootBoard, boardPathIds = new[] { root }, selectedItemIds = Array.Empty<string>() });
    }
}
