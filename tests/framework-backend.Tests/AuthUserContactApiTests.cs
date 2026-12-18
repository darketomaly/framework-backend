using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace framework_backend.Tests;

public sealed class AuthUserContactApiTests
{
    private const string SessionSecret = "test-session-secret-that-is-at-least-32-characters";

    [Fact]
    public async Task Store_UsesTheSignedIdentityAndNeverReturnsTheAddress()
    {
        var checkedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await using var fixture = await CreateFixtureAsync(new VerifiedNotificationContact("verified@example.test", checkedAt));
        var response = await fixture.Client.PostAsJsonAsync("/v1/auth/contact", new
        {
            userId = 999,
            email = "attacker@example.test"
        });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(new AuthUserContact(777, "verified@example.test", checkedAt), fixture.Repository.Saved);
        Assert.Equal("", await response.Content.ReadAsStringAsync());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Store_ConfirmedAbsenceCanClearTheAddress()
    {
        await using var fixture = await CreateFixtureAsync(new VerifiedNotificationContact(null, DateTimeOffset.UtcNow));
        var response = await fixture.Client.PostAsync("/v1/auth/contact", null);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.NotNull(fixture.Repository.Saved);
        Assert.Null(fixture.Repository.Saved.Email);
    }

    [Fact]
    public async Task Store_LegacySessionEmailIsNotVerificationProof()
    {
        await using var fixture = await CreateFixtureAsync(null);
        var response = await fixture.Client.PostAsync("/v1/auth/contact", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Null(fixture.Repository.Saved);
    }

    [Fact]
    public async Task Store_RejectsUnauthenticatedRequests()
    {
        await using var fixture = await CreateFixtureAsync(null, authenticated: false);
        var response = await fixture.Client.PostAsJsonAsync("/v1/auth/contact", new { email = "injected@example.test" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(fixture.Repository.Saved);
    }

    [Fact]
    public async Task Store_RejectsOldSessionVersionsEvenWithSignedContactProof()
    {
        var contact = new VerifiedNotificationContact("verified@example.test", DateTimeOffset.UtcNow);
        await using var fixture = await CreateFixtureAsync(null, authenticated: false);
        fixture.Client.DefaultRequestHeaders.Add("Cookie", $"darketomaly_session={CreateToken(contact, version: 1)}");
        var response = await fixture.Client.PostAsync("/v1/auth/contact", null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(fixture.Repository.Saved);
    }

    [Fact]
    public async Task SessionProbe_DoesNotStoreOrExposeTheSignedNotificationClaim()
    {
        await using var fixture = await CreateFixtureAsync(new VerifiedNotificationContact("verified@example.test", DateTimeOffset.UtcNow));
        var response = await fixture.Client.GetAsync("/v1/auth/session");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"authenticated\":true", body);
        Assert.DoesNotContain("notificationContact", body);
        Assert.DoesNotContain("verified@example.test", body);
        Assert.Null(fixture.Repository.Saved);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("test@example.test\r\nBcc: other@example.test")]
    [InlineData(" test@example.test")]
    public async Task Store_RejectsInvalidContactAddresses(string email)
    {
        await using var fixture = await CreateFixtureAsync(new VerifiedNotificationContact(email, DateTimeOffset.UtcNow));
        var response = await fixture.Client.PostAsync("/v1/auth/contact", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(fixture.Repository.Saved);
    }

    [Fact]
    public async Task Store_StorageFailureIsExplicitAndContainsNoAddress()
    {
        await using var fixture = await CreateFixtureAsync(new VerifiedNotificationContact("verified@example.test", DateTimeOffset.UtcNow));
        fixture.Repository.Unavailable = true;
        var response = await fixture.Client.PostAsync("/v1/auth/contact", null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("contact_storage_unavailable", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain("verified@example.test", await response.Content.ReadAsStringAsync());
    }

    private static async Task<Fixture> CreateFixtureAsync(VerifiedNotificationContact? contact, bool authenticated = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddCors(options => options.AddPolicy(
            NotesDocumentApi.NotesCorsPolicyName, policy => policy.WithOrigins("https://darketomaly.com").AllowCredentials()));
        var repository = new FakeRepository();
        builder.Services.AddSingleton<IAuthUserContactRepository>(repository);
        builder.Services.AddSingleton<ISessionCookieAuthenticator>(new SessionCookieAuthenticator(
            new SessionCookieAuthOptions("darketomaly_session", SessionSecret, SessionVersion: 2)));
        var app = builder.Build();
        app.UseCors();
        AuthUserContactApi.Configure(app);
        SessionAuthApi.Configure(app);
        await app.StartAsync();
        var client = app.GetTestClient();
        if (authenticated) client.DefaultRequestHeaders.Add("Cookie", $"darketomaly_session={CreateToken(contact)}");
        return new Fixture(app, client, repository);
    }

    private sealed record Fixture(WebApplication App, HttpClient Client, FakeRepository Repository) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private static string CreateToken(VerifiedNotificationContact? contact, int version = 2)
    {
        var payload = new Dictionary<string, object?>
        {
            ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
            ["version"] = version,
            ["user"] = new { id = 777, login = "test-user", email = "profile@example.test" }
        };
        if (contact is not null)
            payload["notificationContact"] = new { email = contact.Email, checkedAt = contact.CheckedAt.ToUnixTimeMilliseconds() };
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(SessionSecret));
        var signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(encoded)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{encoded}.{signature}";
    }

    private sealed class FakeRepository : IAuthUserContactRepository
    {
        public AuthUserContact? Saved { get; private set; }
        public bool Unavailable { get; set; }

        public Task UpsertAsync(AuthUserContact contact, CancellationToken cancellationToken)
        {
            if (Unavailable) throw new AuthContactStorageException("Unavailable");
            Saved = contact;
            return Task.CompletedTask;
        }

        public Task<AuthUserContact?> GetAsync(long gitHubUserId, CancellationToken cancellationToken) =>
            Task.FromResult(Saved);
    }
}
