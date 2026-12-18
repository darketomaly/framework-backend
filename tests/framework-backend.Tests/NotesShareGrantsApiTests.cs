using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesShareGrantsApiTests
{
    private const string SessionSecret = "test-session-secret-that-is-at-least-32-characters";
    private const string SessionCookieName = "darketomaly_session";

    [Fact]
    public async Task ShareGrant_CreateListRevoke_EnforcesScopedAccess()
    {
        await using var fixture = await CreateFixtureAsync();
        const long ownerUserId = 8101;
        const long collaboratorUserId = 8102;
        fixture.UserLookup.AddUser(new NotesPublicUserSuggestion(
            UserId: collaboratorUserId,
            Login: "octocat",
            AvatarUrl: "https://avatars.githubusercontent.com/u/8102",
            ProfileUrl: "https://github.com/octocat"));
        fixture.Documents.Upsert(
            userId: ownerUserId,
            workspaceId: "default",
            documentJson:
            """
            {
              "version": 1,
              "rootBoard": {
                "id": "home",
                "title": "Home",
                "items": [
                  {
                    "id": "group-company",
                    "type": "group",
                    "title": "Company",
                    "board": {
                      "id": "company",
                      "title": "Company",
                      "items": [],
                      "connections": []
                    }
                  }
                ],
                "connections": []
              },
              "boardPathIds": ["home"],
              "selectedItemIds": [],
              "metadata": {
                "ownerId": "8101",
                "workspaceId": "default",
                "updatedAt": "2026-01-01T00:00:00.000Z"
              }
            }
            """);

        var ownerToken = CreateSessionToken(ownerUserId, "owner");
        var collaboratorToken = CreateSessionToken(collaboratorUserId, "octocat");

        var createResponse = await SendAuthorizedJsonAsync(
            fixture.Client,
            ownerToken,
            HttpMethod.Post,
            "/v1/notes/share/grants",
            """
            {
              "workspaceId": "default",
              "scopeRootBoardId": "company",
              "role": "editor",
              "inviteeLogin": "octocat"
            }
            """);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);

        string grantId;
        using (var json = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync()))
        {
            var grant = json.RootElement.GetProperty("grant");
            grantId = grant.GetProperty("grantId").GetString() ?? string.Empty;
            Assert.NotEqual(string.Empty, grantId);
            Assert.Equal("editor", grant.GetProperty("role").GetString());
            Assert.Equal("octocat", grant.GetProperty("principalLogin").GetString());
        }

        var listRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/share/grants?workspaceId=default&boardId=company");
        listRequest.Headers.Add("Cookie", $"{SessionCookieName}={ownerToken}");
        var listResponse = await fixture.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using (var listJson = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(1, listJson.RootElement.GetProperty("grants").GetArrayLength());
            Assert.Equal("octocat", listJson.RootElement.GetProperty("grants")[0].GetProperty("principalLogin").GetString());
        }

        var sharedReadRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/v1/notes/document?workspaceId=default&ownerUserId={ownerUserId}&boardId=company");
        sharedReadRequest.Headers.Add("Cookie", $"{SessionCookieName}={collaboratorToken}");
        var sharedReadResponse = await fixture.Client.SendAsync(sharedReadRequest);
        Assert.Equal(HttpStatusCode.OK, sharedReadResponse.StatusCode);

        var collaboratorListRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/v1/notes/share/grants?workspaceId=default&ownerUserId={ownerUserId}&boardId=company");
        collaboratorListRequest.Headers.Add("Cookie", $"{SessionCookieName}={collaboratorToken}");
        var collaboratorListResponse = await fixture.Client.SendAsync(collaboratorListRequest);
        Assert.Equal(HttpStatusCode.OK, collaboratorListResponse.StatusCode);
        using (var collaboratorListJson =
               JsonDocument.Parse(await collaboratorListResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(ownerUserId, collaboratorListJson.RootElement.GetProperty("ownerUserId").GetInt64());
            Assert.Equal(1, collaboratorListJson.RootElement.GetProperty("grants").GetArrayLength());
            Assert.Equal("octocat",
                collaboratorListJson.RootElement.GetProperty("grants")[0].GetProperty("principalLogin")
                    .GetString());
        }

        var revokeRequest = new HttpRequestMessage(
            HttpMethod.Delete,
            $"/v1/notes/share/grants/{grantId}?workspaceId=default");
        revokeRequest.Headers.Add("Cookie", $"{SessionCookieName}={ownerToken}");
        var revokeResponse = await fixture.Client.SendAsync(revokeRequest);
        Assert.Equal(HttpStatusCode.OK, revokeResponse.StatusCode);

        var readAfterRevokeRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/v1/notes/document?workspaceId=default&ownerUserId={ownerUserId}&boardId=company");
        readAfterRevokeRequest.Headers.Add("Cookie", $"{SessionCookieName}={collaboratorToken}");
        var readAfterRevokeResponse = await fixture.Client.SendAsync(readAfterRevokeRequest);
        Assert.Equal(HttpStatusCode.Forbidden, readAfterRevokeResponse.StatusCode);
    }

    [Fact]
    public async Task ShareGrant_Create_UnknownInviteeLogin_ReturnsNotFound()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Documents.Upsert(
            userId: 9001,
            workspaceId: "default",
            documentJson:
            """
            {
              "version": 1,
              "rootBoard": { "id": "home", "title": "Home", "items": [], "connections": [] },
              "boardPathIds": ["home"],
              "selectedItemIds": []
            }
            """);

        var token = CreateSessionToken(9001, "owner");
        var response = await SendAuthorizedJsonAsync(
            fixture.Client,
            token,
            HttpMethod.Post,
            "/v1/notes/share/grants",
            """
            {
              "workspaceId": "default",
              "scopeRootBoardId": "home",
              "role": "viewer",
              "inviteeLogin": "missing-user"
            }
            """);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invitee_not_found", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ShareGrant_Create_InvalidScopeRootBoardId_ReturnsBadRequest()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.UserLookup.AddUser(new NotesPublicUserSuggestion(
            UserId: 9002,
            Login: "octocat",
            AvatarUrl: null,
            ProfileUrl: "https://github.com/octocat"));
        fixture.Documents.Upsert(
            userId: 9001,
            workspaceId: "default",
            documentJson:
            """
            {
              "version": 1,
              "rootBoard": { "id": "home", "title": "Home", "items": [], "connections": [] },
              "boardPathIds": ["home"],
              "selectedItemIds": []
            }
            """);

        var token = CreateSessionToken(9001, "owner");
        var response = await SendAuthorizedJsonAsync(
            fixture.Client,
            token,
            HttpMethod.Post,
            "/v1/notes/share/grants",
            """
            {
              "workspaceId": "default",
              "scopeRootBoardId": "company",
              "role": "viewer",
              "inviteeLogin": "octocat"
            }
            """);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_scope_root_board_id", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ShareGrant_List_WithoutSessionCookie_ReturnsUnauthorized()
    {
        await using var fixture = await CreateFixtureAsync();
        var response = await fixture.Client.GetAsync("/v1/notes/share/grants?workspaceId=default&boardId=home");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ShareGrant_List_ForExternalOwnerWithoutScopeGrant_ReturnsForbidden()
    {
        await using var fixture = await CreateFixtureAsync();
        const long ownerUserId = 9101;
        const long collaboratorUserId = 9102;
        fixture.Documents.Upsert(
            userId: ownerUserId,
            workspaceId: "default",
            documentJson:
            """
            {
              "version": 1,
              "rootBoard": {
                "id": "home",
                "items": [
                  {
                    "id": "group-company",
                    "type": "group",
                    "board": { "id": "company", "items": [], "connections": [] }
                  }
                ],
                "connections": []
              },
              "boardPathIds": ["home"],
              "selectedItemIds": []
            }
            """);

        var collaboratorToken = CreateSessionToken(collaboratorUserId, "collaborator");
        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/v1/notes/share/grants?workspaceId=default&ownerUserId={ownerUserId}&boardId=company");
        request.Headers.Add("Cookie", $"{SessionCookieName}={collaboratorToken}");
        var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("forbidden", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ShareGrant_Create_WithOwnerUserIdQuery_DoesNotEscalateToAnotherOwner()
    {
        await using var fixture = await CreateFixtureAsync();
        const long ownerUserId = 9201;
        const long actorUserId = 9202;
        fixture.UserLookup.AddUser(new NotesPublicUserSuggestion(
            UserId: 9203,
            Login: "invitee-user",
            AvatarUrl: null,
            ProfileUrl: "https://github.com/invitee-user"));
        fixture.Documents.Upsert(
            userId: ownerUserId,
            workspaceId: "default",
            documentJson:
            """
            {
              "version": 1,
              "rootBoard": {
                "id": "home",
                "items": [
                  {
                    "id": "group-company",
                    "type": "group",
                    "board": { "id": "company", "items": [], "connections": [] }
                  }
                ],
                "connections": []
              },
              "boardPathIds": ["home"],
              "selectedItemIds": []
            }
            """);

        var actorToken = CreateSessionToken(actorUserId, "actor");
        var createResponse = await SendAuthorizedJsonAsync(
            fixture.Client,
            actorToken,
            HttpMethod.Post,
            $"/v1/notes/share/grants?ownerUserId={ownerUserId}",
            """
            {
              "workspaceId": "default",
              "scopeRootBoardId": "company",
              "role": "viewer",
              "inviteeLogin": "invitee-user"
            }
            """);

        Assert.Equal(HttpStatusCode.Conflict, createResponse.StatusCode);
        using (var createJson = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal("document_not_initialized", createJson.RootElement.GetProperty("error").GetString());
        }

        var ownerToken = CreateSessionToken(ownerUserId, "owner");
        var ownerListRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "/v1/notes/share/grants?workspaceId=default&boardId=company");
        ownerListRequest.Headers.Add("Cookie", $"{SessionCookieName}={ownerToken}");
        var ownerListResponse = await fixture.Client.SendAsync(ownerListRequest);

        Assert.Equal(HttpStatusCode.OK, ownerListResponse.StatusCode);
        using var ownerListJson = JsonDocument.Parse(await ownerListResponse.Content.ReadAsStringAsync());
        Assert.Equal(0, ownerListJson.RootElement.GetProperty("grants").GetArrayLength());
    }

    [Fact]
    public async Task ShareGrant_Revoke_WithOwnerUserIdQuery_DoesNotEscalateToAnotherOwner()
    {
        await using var fixture = await CreateFixtureAsync();
        const long ownerUserId = 9301;
        const long collaboratorUserId = 9302;
        const long attackerUserId = 9303;
        fixture.UserLookup.AddUser(new NotesPublicUserSuggestion(
            UserId: collaboratorUserId,
            Login: "octocat",
            AvatarUrl: "https://avatars.githubusercontent.com/u/9302",
            ProfileUrl: "https://github.com/octocat"));
        fixture.Documents.Upsert(
            userId: ownerUserId,
            workspaceId: "default",
            documentJson:
            """
            {
              "version": 1,
              "rootBoard": {
                "id": "home",
                "items": [
                  {
                    "id": "group-company",
                    "type": "group",
                    "board": { "id": "company", "items": [], "connections": [] }
                  }
                ],
                "connections": []
              },
              "boardPathIds": ["home"],
              "selectedItemIds": []
            }
            """);

        var ownerToken = CreateSessionToken(ownerUserId, "owner");
        var createResponse = await SendAuthorizedJsonAsync(
            fixture.Client,
            ownerToken,
            HttpMethod.Post,
            "/v1/notes/share/grants",
            """
            {
              "workspaceId": "default",
              "scopeRootBoardId": "company",
              "role": "viewer",
              "inviteeLogin": "octocat"
            }
            """);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);

        string grantId;
        using (var createJson = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync()))
        {
            grantId = createJson.RootElement.GetProperty("grant").GetProperty("grantId").GetString()
                ?? string.Empty;
        }
        Assert.NotEqual(string.Empty, grantId);

        var attackerToken = CreateSessionToken(attackerUserId, "attacker");
        var revokeRequest = new HttpRequestMessage(
            HttpMethod.Delete,
            $"/v1/notes/share/grants/{grantId}?workspaceId=default&ownerUserId={ownerUserId}");
        revokeRequest.Headers.Add("Cookie", $"{SessionCookieName}={attackerToken}");
        var revokeResponse = await fixture.Client.SendAsync(revokeRequest);

        Assert.Equal(HttpStatusCode.NotFound, revokeResponse.StatusCode);
        using (var revokeJson = JsonDocument.Parse(await revokeResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal("share_grant_not_found", revokeJson.RootElement.GetProperty("error").GetString());
        }

        var ownerListRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "/v1/notes/share/grants?workspaceId=default&boardId=company");
        ownerListRequest.Headers.Add("Cookie", $"{SessionCookieName}={ownerToken}");
        var ownerListResponse = await fixture.Client.SendAsync(ownerListRequest);

        Assert.Equal(HttpStatusCode.OK, ownerListResponse.StatusCode);
        using var ownerListJson = JsonDocument.Parse(await ownerListResponse.Content.ReadAsStringAsync());
        Assert.Equal(1, ownerListJson.RootElement.GetProperty("grants").GetArrayLength());
    }

    private static async Task<HttpResponseMessage> SendAuthorizedJsonAsync(
        HttpClient client,
        string sessionToken,
        HttpMethod method,
        string requestUri,
        string bodyJson)
    {
        using var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Add("Cookie", $"{SessionCookieName}={sessionToken}");
        request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task<TestFixture> CreateFixtureAsync(
        INotesDocumentRepository? documentRepository = null,
        INotesShareGrantRepository? grantRepository = null,
        INotesCollaboratorRepository? collaboratorRepository = null,
        NotesAssetOptions? assetOptions = null,
        INotesAssetRepository? assetRepository = null,
        INotesAssetObjectStore? assetStore = null,
        INotesShareEmailNotifier? emailNotifier = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        var documents = new InMemoryNotesDocumentRepository();
        var grants = new InMemoryNotesShareGrantRepository();
        var lookup = new FakeNotesPublicUserLookupClient();

        builder.Services.AddCors(options =>
        {
            options.AddPolicy(NotesDocumentApi.NotesCorsPolicyName, policy =>
            {
                policy.WithOrigins(NotesDocumentApi.AllowedOrigins)
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .AllowCredentials();
            });
        });
        builder.Services.AddSingleton<ISessionCookieAuthenticator>(
            new SessionCookieAuthenticator(new SessionCookieAuthOptions(SessionCookieName, SessionSecret)));
        builder.Services.AddSingleton<INotesDocumentRepository>(documentRepository ?? documents);
        builder.Services.AddSingleton<INotesDocumentService, NotesDocumentService>();
        builder.Services.AddSingleton<INotesShareGrantRepository>(grantRepository ?? grants);
        builder.Services.AddSingleton<INotesCollaboratorRepository>(
            collaboratorRepository ?? new InMemoryNotesCollaboratorRepository(documents, grants));
        builder.Services.AddSingleton<INotesAuthorizationResolver, NotesAuthorizationResolver>();
        builder.Services.AddSingleton<INotesPublicUserLookupClient>(lookup);
        builder.Services.AddSingleton<INotesShareEmailNotifier>(emailNotifier ?? new TestShareEmailNotifier());
        if (assetOptions is not null)
        {
            assetOptions.ValidateLimits();
            builder.Services.AddSingleton(assetOptions);
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<INotesAssetRepository>(assetRepository ?? new TestAssetRepository());
            builder.Services.AddSingleton<INotesAssetObjectStore>(assetStore ?? new TestAssetStore());
            builder.Services.AddSingleton<NotesAssetAuthorization>();
            builder.Services.AddSingleton<NotesAssetWorkLimiter>();
            builder.Services.AddSingleton<NotesAssetService>();
            builder.Services.AddSingleton<INotesAssetReferenceValidator, NotesAssetReferenceValidator>();
        }

        var app = builder.Build();
        app.UseCors();
        NotesDocumentApi.Configure(app);
        NotesShareGrantsApi.Configure(app);
        if (assetOptions is not null) NotesAssetsApi.Configure(app);
        await app.StartAsync();

        return new TestFixture(app, app.GetTestClient(), documents, lookup);
    }

    private static string CreateSessionToken(long userId, string login)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payloadJson = JsonSerializer.Serialize(new
        {
            iat = now,
            exp = now + 3600,
            user = new
            {
                id = userId,
                login,
                name = (string?)null,
                email = (string?)null,
                avatarUrl = (string?)null
            }
        });

        var encodedPayload = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(SessionSecret));
        var signature = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(encodedPayload)));
        return $"{encodedPayload}.{signature}";
    }

    private static string Base64UrlEncode(byte[] value) =>
        Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private sealed class TestFixture : IAsyncDisposable
    {
        public TestFixture(
            WebApplication app,
            HttpClient client,
            InMemoryNotesDocumentRepository documents,
            FakeNotesPublicUserLookupClient userLookup)
        {
            App = app;
            Client = client;
            Documents = documents;
            UserLookup = userLookup;
        }

        public WebApplication App { get; }
        public HttpClient Client { get; }
        public InMemoryNotesDocumentRepository Documents { get; }
        public FakeNotesPublicUserLookupClient UserLookup { get; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private sealed class InMemoryNotesDocumentRepository : INotesDocumentRepository
    {
        private readonly object _lock = new();
        private readonly Dictionary<(long UserId, string WorkspaceId), NotesDocumentSnapshot> _documents = new();

        public Task<NotesDocumentSnapshot?> GetAsync(
            long userId,
            string workspaceId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                _documents.TryGetValue((userId, workspaceId), out var snapshot);
                return Task.FromResult(snapshot);
            }
        }

        public Task<NotesDocumentSnapshot?> InsertInitialAsync(
            long userId,
            string workspaceId,
            string documentJson,
            CancellationToken cancellationToken,
            NotesDocumentSaveIdentity? saveIdentity = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var key = (userId, workspaceId);
                if (_documents.ContainsKey(key))
                {
                    return Task.FromResult<NotesDocumentSnapshot?>(null);
                }

                var snapshot = new NotesDocumentSnapshot(
                    workspaceId,
                    Version: 1,
                    DocumentJson: documentJson,
                    UpdatedAt: DateTimeOffset.UtcNow);
                _documents[key] = snapshot;
                return Task.FromResult<NotesDocumentSnapshot?>(snapshot);
            }
        }

        public Task<NotesDocumentSnapshot?> UpdateIfVersionMatchesAsync(
            long userId,
            string workspaceId,
            long expectedVersion,
            string documentJson,
            CancellationToken cancellationToken,
            NotesDocumentSaveIdentity? saveIdentity = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var key = (userId, workspaceId);
                if (!_documents.TryGetValue(key, out var existing) || existing.Version != expectedVersion)
                {
                    return Task.FromResult<NotesDocumentSnapshot?>(null);
                }

                var updated = existing with
                {
                    Version = existing.Version + 1,
                    DocumentJson = documentJson,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                _documents[key] = updated;
                return Task.FromResult<NotesDocumentSnapshot?>(updated);
            }
        }

        public void Upsert(long userId, string workspaceId, string documentJson)
        {
            lock (_lock)
            {
                _documents[(userId, workspaceId)] = new NotesDocumentSnapshot(
                    WorkspaceId: workspaceId,
                    Version: 1,
                    DocumentJson: documentJson,
                    UpdatedAt: DateTimeOffset.UtcNow);
            }
        }
    }

    private sealed class InMemoryNotesShareGrantRepository : INotesShareGrantRepository
    {
        private readonly object _lock = new();
        private readonly List<NotesShareGrantRecord> _grantRecords = [];
        private long _nextGrantId = 1;
        public bool RejectUpserts { get; init; }

        public Task<IReadOnlyList<NotesShareGrantContext>> ListForPrincipalAsync(
            long ownerUserId,
            string workspaceId,
            long principalUserId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var matching = _grantRecords
                    .Where(grant =>
                        grant.OwnerUserId == ownerUserId &&
                        string.Equals(grant.WorkspaceId, workspaceId, StringComparison.Ordinal) &&
                        grant.PrincipalUserId == principalUserId &&
                        grant.RevokedAt is null)
                    .Select(grant => new NotesShareGrantContext(
                        OwnerUserId: grant.OwnerUserId,
                        WorkspaceId: grant.WorkspaceId,
                        ScopeRootBoardId: grant.ScopeRootBoardId,
                        PrincipalUserId: grant.PrincipalUserId,
                        Role: grant.Role,
                        RevokedAt: grant.RevokedAt,
                        InvitationStatus: NotesInvitationStatus.Accepted))
                    .ToArray();
                return Task.FromResult<IReadOnlyList<NotesShareGrantContext>>(matching);
            }
        }

        public Task<NotesShareGrantUpsertResult> UpsertActiveGrantAsync(
            UpsertNotesShareGrantRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (RejectUpserts) throw new NotesRepositoryUnavailableException("Test grant storage unavailable.");
            lock (_lock)
            {
                var existingIndex = _grantRecords.FindIndex(grant =>
                    grant.OwnerUserId == request.OwnerUserId &&
                    string.Equals(grant.WorkspaceId, request.WorkspaceId, StringComparison.Ordinal) &&
                    string.Equals(grant.ScopeRootBoardId, request.ScopeRootBoardId, StringComparison.Ordinal) &&
                    grant.PrincipalUserId == request.PrincipalUserId &&
                    grant.RevokedAt is null);

                var now = DateTimeOffset.UtcNow;
                if (existingIndex >= 0)
                {
                    var existing = _grantRecords[existingIndex];
                    var updated = existing with
                    {
                        PrincipalLogin = request.PrincipalLogin,
                        PrincipalAvatarUrl = request.PrincipalAvatarUrl,
                        Role = request.Role,
                        SourceInvitationId = request.SourceInvitationId ?? existing.SourceInvitationId,
                        GrantedByUserId = request.GrantedByUserId,
                        UpdatedAt = now,
                        RevokedAt = null,
                        RevokedByUserId = null
                    };
                    _grantRecords[existingIndex] = updated;
                    return Task.FromResult(new NotesShareGrantUpsertResult(updated, false));
                }

                var created = new NotesShareGrantRecord(
                    GrantId: _nextGrantId++,
                    OwnerUserId: request.OwnerUserId,
                    WorkspaceId: request.WorkspaceId,
                    ScopeRootBoardId: request.ScopeRootBoardId,
                    PrincipalUserId: request.PrincipalUserId,
                    PrincipalLogin: request.PrincipalLogin,
                    PrincipalAvatarUrl: request.PrincipalAvatarUrl,
                    Role: request.Role,
                    SourceInvitationId: request.SourceInvitationId,
                    GrantedByUserId: request.GrantedByUserId,
                    CreatedAt: now,
                    UpdatedAt: now,
                    RevokedAt: null,
                    RevokedByUserId: null);
                _grantRecords.Add(created);
                return Task.FromResult(new NotesShareGrantUpsertResult(created, true));
            }
        }

        public Task<IReadOnlyList<NotesShareGrantRecord>> ListActiveForScopeAsync(
            long ownerUserId,
            string workspaceId,
            string scopeRootBoardId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var matching = _grantRecords
                    .Where(grant =>
                        grant.OwnerUserId == ownerUserId &&
                        string.Equals(grant.WorkspaceId, workspaceId, StringComparison.Ordinal) &&
                        string.Equals(grant.ScopeRootBoardId, scopeRootBoardId, StringComparison.Ordinal) &&
                        grant.RevokedAt is null)
                    .OrderBy(grant => grant.PrincipalLogin, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(grant => grant.PrincipalUserId)
                    .ToArray();
                return Task.FromResult<IReadOnlyList<NotesShareGrantRecord>>(matching);
            }
        }

        public Task<NotesShareGrantRecord?> RevokeActiveGrantAsync(
            long ownerUserId,
            string workspaceId,
            long grantId,
            long revokedByUserId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var index = _grantRecords.FindIndex(grant =>
                    grant.GrantId == grantId &&
                    grant.OwnerUserId == ownerUserId &&
                    string.Equals(grant.WorkspaceId, workspaceId, StringComparison.Ordinal) &&
                    grant.RevokedAt is null);
                if (index < 0)
                {
                    return Task.FromResult<NotesShareGrantRecord?>(null);
                }

                var now = DateTimeOffset.UtcNow;
                var revoked = _grantRecords[index] with
                {
                    RevokedAt = now,
                    RevokedByUserId = revokedByUserId,
                    UpdatedAt = now
                };
                _grantRecords[index] = revoked;
                return Task.FromResult<NotesShareGrantRecord?>(revoked);
            }
        }
    }

    private sealed class FakeNotesPublicUserLookupClient : INotesPublicUserLookupClient
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, NotesPublicUserSuggestion> _usersByLogin =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<NotesPublicUserSuggestion>> SearchGitHubUsersAsync(
            string query,
            int limit,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var results = _usersByLogin.Values
                    .Where(user => user.Login.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(user => user.Login, StringComparer.OrdinalIgnoreCase)
                    .Take(Math.Clamp(limit, 1, 10))
                    .ToArray();
                return Task.FromResult<IReadOnlyList<NotesPublicUserSuggestion>>(results);
            }
        }

        public void AddUser(NotesPublicUserSuggestion user)
        {
            lock (_lock)
            {
                _usersByLogin[user.Login] = user;
            }
        }
    }
}
