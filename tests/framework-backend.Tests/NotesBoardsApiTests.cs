using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace framework_backend.Tests;

public sealed class NotesBoardsApiTests
{
    private const long ActorUserId = 8101;
    private const string SessionSecret = "boards-api-test-only-session-signing-key";

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("expired")]
    public async Task BoardList_RequiresVerifiedSessionBeforeStorage(string session)
    {
        await using var fixture = await CreateFixtureAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/boards");
        if (session != "missing")
            request.Headers.Add("Cookie", $"darketomaly_session={(session == "invalid" ? "invalid" : CreateSessionToken(ActorUserId, -1))}");
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("unauthorized", (await ReadErrorAsync(response)).Error);
        Assert.Equal(0, fixture.Repository.CallCount);
    }

    [Fact]
    public async Task BoardList_MisconfiguredAuthenticationFailsExplicitly()
    {
        await using var fixture = await CreateFixtureAsync(configured: false);
        using var response = await fixture.Client.GetAsync("/v1/notes/boards");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("auth_not_configured", (await ReadErrorAsync(response)).Error);
        Assert.Equal(0, fixture.Repository.CallCount);
    }

    [Fact]
    public async Task BoardList_ReturnsVersionedMetadataOnlyAndUsesSessionIdentity()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Repository.Page = new([
            new(ActorUserId, "default", "home", "Home", "owner", OwnerLogin: "fixture-user"),
            new(9001, "work", "company", "Company", "viewer", OwnerLogin: "company-owner")
        ], false);
        using var response = await SendAsync(fixture.Client, "?userId=9001&ownerUserId=9001&workspaceId=hidden&ownerLogin=spoofed");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var payload = await ReadListAsync(response);
        Assert.Equal("notes-accessible-boards.v1", payload.ContractVersion);
        Assert.Equal(fixture.Repository.Page.Boards, payload.Boards);
        Assert.Null(payload.NextCursor);
        Assert.Equal(ActorUserId, fixture.Repository.ActorUserId);
        Assert.Equal("fixture-user", fixture.Repository.Profile?.Login);
        Assert.InRange(fixture.Repository.Profile!.IssuedAt,
            DateTimeOffset.UtcNow.AddHours(-1).AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(-1).AddMinutes(1));
        Assert.Equal(new NotesBoardListRequest(string.Empty, 50, null), fixture.Repository.Request);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(["boards", "contractVersion", "nextCursor"],
            json.RootElement.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.All(json.RootElement.GetProperty("boards").EnumerateArray(), board =>
            Assert.Equal(["boardId", "boardTitle", "effectiveRole", "ownerLogin", "ownerUserId", "workspaceId"],
                board.EnumerateObject().Select(property => property.Name).Order().ToArray()));
    }

    [Fact]
    public async Task BoardList_ReturnsReadableAncestorContextWithoutChangingItsRole()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Repository.Page = new([
            new(9001, "work", "team", "Team", "editor",
                [new("company", "Company", "viewer"), new("division", "Division", "editor")])
        ], false);
        using var response = await SendAsync(fixture.Client, "?query=Team&limit=1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var board = Assert.Single((await ReadListAsync(response)).Boards);
        Assert.Equal("editor", board.EffectiveRole);
        Assert.Equal([new NotesAccessibleBoardAncestorDto("company", "Company", "viewer"),
            new NotesAccessibleBoardAncestorDto("division", "Division", "editor")], board.Ancestors);
    }

    [Fact]
    public async Task BoardList_EmptyWorkspaceDoesNotCreateOrInventBoards()
    {
        await using var fixture = await CreateFixtureAsync();
        using var response = await SendAsync(fixture.Client);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await ReadListAsync(response);
        Assert.Empty(payload.Boards);
        Assert.Null(payload.NextCursor);
        Assert.Equal(1, fixture.Repository.CallCount);
    }

    [Fact]
    public async Task BoardList_CursorRoundTripsFullIdentityAndAllowsDifferentPageSizes()
    {
        await using var fixture = await CreateFixtureAsync();
        var last = new NotesAccessibleBoardDto(9001, "work", "company", "Company", "editor");
        fixture.Repository.Page = new([last], true);
        using var first = await SendAsync(fixture.Client, "?query=%20Company%20&limit=1");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var cursor = (await ReadListAsync(first)).NextCursor;
        Assert.NotNull(cursor);
        fixture.Repository.Page = new([], false);
        using var second = await SendAsync(fixture.Client, $"?query=Company&limit=100&cursor={cursor}");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(new NotesBoardListRequest("Company", 100, new(9001, "work", "company")),
            fixture.Repository.Request);
        Assert.Null((await ReadListAsync(second)).NextCursor);
    }

    [Theory]
    [InlineData("limit=", "invalid_limit")]
    [InlineData("limit=0", "invalid_limit")]
    [InlineData("limit=101", "invalid_limit")]
    [InlineData("limit=-1", "invalid_limit")]
    [InlineData("limit=1.5", "invalid_limit")]
    [InlineData("limit=abc", "invalid_limit")]
    [InlineData("cursor=", "invalid_cursor")]
    [InlineData("cursor=not-a-cursor", "invalid_cursor")]
    [InlineData("cursor=e30", "invalid_cursor")]
    [InlineData("query=%0A", "invalid_query")]
    [InlineData("query=one&query=two", "invalid_query")]
    [InlineData("limit=1&limit=2", "invalid_limit")]
    [InlineData("cursor=e30&cursor=e30", "invalid_cursor")]
    public async Task BoardList_RejectsInvalidParametersBeforeStorage(string query, string code)
    {
        await using var fixture = await CreateFixtureAsync();
        using var response = await SendAsync(fixture.Client, $"?{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, (await ReadErrorAsync(response)).Error);
        Assert.Equal(0, fixture.Repository.CallCount);
    }

    [Theory]
    [InlineData("query")]
    [InlineData("cursor")]
    public async Task BoardList_RejectsOversizedInputsBeforeStorage(string parameter)
    {
        await using var fixture = await CreateFixtureAsync();
        var length = parameter == "query" ? 121 : 2049;
        using var response = await SendAsync(fixture.Client, $"?{parameter}={new string('a', length)}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal($"invalid_{parameter}", (await ReadErrorAsync(response)).Error);
        Assert.Equal(0, fixture.Repository.CallCount);
    }

    [Theory]
    [InlineData(8102, "Company")]
    [InlineData(8101, "Different")]
    public async Task BoardList_CursorsCannotCrossAccountsOrSearches(long actor, string query)
    {
        await using var fixture = await CreateFixtureAsync();
        var cursor = NotesBoardListingContracts.CreateCursor(ActorUserId, "Company",
            new(9001, "default", "company", "Company", "viewer"));
        using var response = await SendAsync(fixture.Client, $"?query={query}&cursor={cursor}", actor);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_cursor", (await ReadErrorAsync(response)).Error);
        Assert.Equal(0, fixture.Repository.CallCount);
    }

    [Fact]
    public async Task BoardList_IndexFailureIsNotAnEmptySuccessfulList()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Repository.Failure = new NotesRepositoryUnavailableException("Test-only missing index.");
        using var response = await SendAsync(fixture.Client);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("storage_unavailable", (await ReadErrorAsync(response)).Error);
    }

    private static async Task<TestFixture> CreateFixtureAsync(bool configured = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var repository = new RecordingBoardRepository();
        builder.Services.AddCors(options => options.AddPolicy(NotesDocumentApi.NotesCorsPolicyName, policy =>
            policy.WithOrigins(NotesDocumentApi.AllowedOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
        builder.Services.AddSingleton<ISessionCookieAuthenticator>(new SessionCookieAuthenticator(
            configured ? new SessionCookieAuthOptions("darketomaly_session", SessionSecret) : null));
        builder.Services.AddSingleton<INotesBoardListingRepository>(repository);
        var app = builder.Build();
        app.UseCors();
        NotesBoardsApi.Configure(app);
        await app.StartAsync();
        return new(app, app.GetTestClient(), repository);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string query = "", long actor = ActorUserId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/boards" + query);
        request.Headers.Add("Cookie", $"darketomaly_session={CreateSessionToken(actor)}");
        return await client.SendAsync(request);
    }

    private static string CreateSessionToken(long actor, int expiresInSeconds = 3600)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iat = now - 3600, exp = now + expiresInSeconds,
            user = new { id = actor, login = "fixture-user" }
        }));
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(SessionSecret));
        return $"{payload}.{WebEncoders.Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)))}";
    }

    private static async Task<ListNotesAccessibleBoardsResponseDto> ReadListAsync(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<ListNotesAccessibleBoardsResponseDto>(await response.Content.ReadAsStringAsync())!;

    private static async Task<NotesSharingErrorResponseDto> ReadErrorAsync(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<NotesSharingErrorResponseDto>(await response.Content.ReadAsStringAsync())!;

    private sealed class TestFixture(WebApplication app, HttpClient client, RecordingBoardRepository repository) : IAsyncDisposable
    {
        public HttpClient Client => client;
        public RecordingBoardRepository Repository => repository;
        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed class RecordingBoardRepository : INotesBoardListingRepository
    {
        public int CallCount { get; private set; }
        public long ActorUserId { get; private set; }
        public NotesBoardListRequest? Request { get; private set; }
        public NotesBoardActorProfile? Profile { get; private set; }
        public NotesBoardListPage Page { get; set; } = new([], false);
        public NotesRepositoryUnavailableException? Failure { get; set; }
        public Task<NotesBoardListPage> ListAccessibleAsync(
            long actorUserId, NotesBoardListRequest request, CancellationToken cancellationToken,
            NotesBoardActorProfile? actorProfile = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            ActorUserId = actorUserId;
            Request = request;
            Profile = actorProfile;
            if (Failure is not null) throw Failure;
            return Task.FromResult(Page);
        }
    }
}
