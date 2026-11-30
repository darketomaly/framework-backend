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

public sealed class NotesDocumentApiTests
{
    private const string SessionSecret = "test-session-secret-that-is-at-least-32-characters";
    private const string SessionCookieName = "darketomaly_session";

    [Fact]
    public async Task GetDocument_WithoutSessionCookie_ReturnsUnauthorized()
    {
        await using var fixture = await CreateFixtureAsync();

        var response = await fixture.Client.GetAsync("/v1/notes/document");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task PutDocument_FirstSaveAndReadBack_Succeeds()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 1001);

        var saveResponse = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": { "version": 1, "title": "first-save" }
            }
            """);

        Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);
        using (var saveJson = JsonDocument.Parse(await saveResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(1, saveJson.RootElement.GetProperty("version").GetInt64());
            Assert.Equal("default", saveJson.RootElement.GetProperty("workspaceId").GetString());
            Assert.Equal("first-save", saveJson.RootElement.GetProperty("document").GetProperty("title").GetString());
        }

        var getRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/document?workspaceId=default");
        getRequest.Headers.Add("Cookie", $"{SessionCookieName}={token}");
        var getResponse = await fixture.Client.SendAsync(getRequest);

        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        using var getJson = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        Assert.Equal(1, getJson.RootElement.GetProperty("version").GetInt64());
        Assert.Equal("first-save", getJson.RootElement.GetProperty("document").GetProperty("title").GetString());
    }

    [Fact]
    public async Task PutDocument_WithStaleBaseVersion_ReturnsConflictWithCurrentSnapshot()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 2002);

        var firstSave = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": { "version": 1, "title": "v1" }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, firstSave.StatusCode);

        var secondSave = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "default",
              "baseVersion": 1,
              "document": { "version": 1, "title": "v2" }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, secondSave.StatusCode);

        var staleSave = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "default",
              "baseVersion": 1,
              "document": { "version": 1, "title": "stale-write" }
            }
            """);

        Assert.Equal(HttpStatusCode.Conflict, staleSave.StatusCode);
        using var json = JsonDocument.Parse(await staleSave.Content.ReadAsStringAsync());
        Assert.Equal("version_conflict", json.RootElement.GetProperty("error").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("current").GetProperty("version").GetInt64());
        Assert.Equal("v2", json.RootElement.GetProperty("current").GetProperty("document").GetProperty("title").GetString());
    }

    [Fact]
    public async Task PutDocument_WithMalformedPayload_ReturnsBadRequest()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 3003);

        var response = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": "invalid"
            }
            """);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_document", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task CorsPreflight_ForAllowedOrigin_ReturnsCredentialedCorsHeaders()
    {
        await using var fixture = await CreateFixtureAsync();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/v1/notes/document");
        request.Headers.Add("Origin", "https://notes.darketomaly.com");
        request.Headers.Add("Access-Control-Request-Method", "PUT");

        var response = await fixture.Client.SendAsync(request);

        Assert.True(response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.OK);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var origins));
        Assert.Equal("https://notes.darketomaly.com", origins.Single());
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Credentials", out var credentials));
        Assert.Equal("true", credentials.Single());
    }

    private static async Task<HttpResponseMessage> SendPutDocumentAsync(
        HttpClient client,
        string sessionToken,
        string bodyJson)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/v1/notes/document");
        request.Headers.Add("Cookie", $"{SessionCookieName}={sessionToken}");
        request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task<TestFixture> CreateFixtureAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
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
        builder.Services.AddSingleton<INotesDocumentRepository, InMemoryNotesDocumentRepository>();
        builder.Services.AddSingleton<INotesDocumentService, NotesDocumentService>();

        var app = builder.Build();
        app.UseCors();
        NotesDocumentApi.Configure(app);
        await app.StartAsync();

        return new TestFixture(app, app.GetTestClient());
    }

    private static string CreateSessionToken(long userId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payloadJson = JsonSerializer.Serialize(new
        {
            iat = now,
            exp = now + 3600,
            user = new
            {
                id = userId,
                login = "test-user",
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
        public TestFixture(WebApplication app, HttpClient client)
        {
            App = app;
            Client = client;
        }

        public WebApplication App { get; }
        public HttpClient Client { get; }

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
            CancellationToken cancellationToken)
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
            CancellationToken cancellationToken)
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
    }
}
