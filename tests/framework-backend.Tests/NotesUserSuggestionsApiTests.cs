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

public sealed class NotesUserSuggestionsApiTests
{
    private const string SessionSecret = "test-session-secret-that-is-at-least-32-characters";
    private const string SessionCookieName = "darketomaly_session";

    [Fact]
    public async Task GetUserSuggestions_WithoutSessionCookie_ReturnsUnauthorized()
    {
        await using var fixture = await CreateFixtureAsync();

        var response = await fixture.Client.GetAsync("/v1/notes/share/user-suggestions?q=dark");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetUserSuggestions_WithShortQuery_ReturnsEmptySuggestionsWithoutLookup()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 9001);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/share/user-suggestions?q=d");
        request.Headers.Add("Cookie", $"{SessionCookieName}={token}");
        var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("d", json.RootElement.GetProperty("query").GetString());
        Assert.Empty(json.RootElement.GetProperty("suggestions").EnumerateArray());
        Assert.Equal(0, fixture.LookupClient.CallCount);
    }

    [Fact]
    public async Task GetUserSuggestions_WithInvalidQuery_ReturnsBadRequest()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 9002);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/share/user-suggestions?q=bad*query");
        request.Headers.Add("Cookie", $"{SessionCookieName}={token}");
        var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_query", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task GetUserSuggestions_WithValidQuery_ReturnsSuggestions()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 9003);
        fixture.LookupClient.SetResults(
        [
            new NotesPublicUserSuggestion(
                UserId: 101,
                Login: "darketomaly",
                AvatarUrl: "https://avatars.githubusercontent.com/u/101?v=4",
                ProfileUrl: "https://github.com/darketomaly")
        ]);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/v1/notes/share/user-suggestions?q=@darketomaly&limit=5");
        request.Headers.Add("Cookie", $"{SessionCookieName}={token}");
        var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("darketomaly", json.RootElement.GetProperty("query").GetString());
        var firstSuggestion = json.RootElement.GetProperty("suggestions").EnumerateArray().Single();
        Assert.Equal(101, firstSuggestion.GetProperty("userId").GetInt64());
        Assert.Equal("darketomaly", firstSuggestion.GetProperty("login").GetString());
        Assert.Equal("https://avatars.githubusercontent.com/u/101?v=4", firstSuggestion.GetProperty("avatarUrl").GetString());
        Assert.Equal("https://github.com/darketomaly", firstSuggestion.GetProperty("profileUrl").GetString());
        Assert.Equal(1, fixture.LookupClient.CallCount);
        Assert.Equal("darketomaly", fixture.LookupClient.LastQuery);
        Assert.Equal(5, fixture.LookupClient.LastLimit);
    }

    [Fact]
    public async Task GetUserSuggestions_WhenLookupFails_ReturnsServiceUnavailable()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 9004);
        fixture.LookupClient.SetThrow(new NotesRepositoryUnavailableException("boom"));

        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/share/user-suggestions?q=dark");
        request.Headers.Add("Cookie", $"{SessionCookieName}={token}");
        var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("lookup_unavailable", json.RootElement.GetProperty("error").GetString());
    }

    private static async Task<TestFixture> CreateFixtureAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var lookupClient = new FakeNotesPublicUserLookupClient();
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
        builder.Services.AddSingleton<INotesPublicUserLookupClient>(lookupClient);

        var app = builder.Build();
        app.UseCors();
        NotesUserSuggestionsApi.Configure(app);
        await app.StartAsync();

        return new TestFixture(app, app.GetTestClient(), lookupClient);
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
        public TestFixture(
            WebApplication app,
            HttpClient client,
            FakeNotesPublicUserLookupClient lookupClient)
        {
            App = app;
            Client = client;
            LookupClient = lookupClient;
        }

        public WebApplication App { get; }
        public HttpClient Client { get; }
        public FakeNotesPublicUserLookupClient LookupClient { get; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private sealed class FakeNotesPublicUserLookupClient : INotesPublicUserLookupClient
    {
        private IReadOnlyList<NotesPublicUserSuggestion> _results = [];
        private Exception? _throwable;

        public int CallCount { get; private set; }
        public string? LastQuery { get; private set; }
        public int LastLimit { get; private set; }

        public Task<IReadOnlyList<NotesPublicUserSuggestion>> SearchGitHubUsersAsync(
            string query,
            int limit,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount += 1;
            LastQuery = query;
            LastLimit = limit;

            if (_throwable is not null)
            {
                throw _throwable;
            }

            return Task.FromResult(_results);
        }

        public void SetResults(IReadOnlyList<NotesPublicUserSuggestion> results)
        {
            _throwable = null;
            _results = results;
        }

        public void SetThrow(Exception throwable)
        {
            _throwable = throwable;
        }
    }
}
