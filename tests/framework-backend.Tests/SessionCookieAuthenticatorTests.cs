using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace framework_backend.Tests;

public sealed class SessionCookieAuthenticatorTests
{
    private const string SessionSecret = "test-session-secret-that-is-at-least-32-characters";
    private const string SessionCookieName = "darketomaly_session";

    [Fact]
    public void Authenticate_WithValidCookie_ReturnsAuthenticatedUser()
    {
        var token = CreateSessionToken(userId: 777, expiresInSeconds: 3600);
        var request = CreateRequestWithCookie(token);
        var authenticator = new SessionCookieAuthenticator(
            new SessionCookieAuthOptions(SessionCookieName, SessionSecret));

        var result = authenticator.Authenticate(request);

        Assert.Equal(SessionAuthenticationStatus.Authenticated, result.Status);
        Assert.NotNull(result.User);
        Assert.Equal(777, result.User!.Id);
        Assert.Equal("test-user", result.User.Login);
    }

    [Fact]
    public void Authenticate_WithoutCookie_ReturnsMissingSession()
    {
        var request = new DefaultHttpContext().Request;
        var authenticator = new SessionCookieAuthenticator(
            new SessionCookieAuthOptions(SessionCookieName, SessionSecret));

        var result = authenticator.Authenticate(request);

        Assert.Equal(SessionAuthenticationStatus.MissingSession, result.Status);
        Assert.Null(result.User);
    }

    [Fact]
    public void Authenticate_WithInvalidSignature_ReturnsInvalidSession()
    {
        var token = CreateSessionToken(userId: 777, expiresInSeconds: 3600) + "tampered";
        var request = CreateRequestWithCookie(token);
        var authenticator = new SessionCookieAuthenticator(
            new SessionCookieAuthOptions(SessionCookieName, SessionSecret));

        var result = authenticator.Authenticate(request);

        Assert.Equal(SessionAuthenticationStatus.InvalidSession, result.Status);
        Assert.Null(result.User);
    }

    [Fact]
    public void Authenticate_WithExpiredToken_ReturnsInvalidSession()
    {
        var token = CreateSessionToken(userId: 777, expiresInSeconds: -30);
        var request = CreateRequestWithCookie(token);
        var authenticator = new SessionCookieAuthenticator(
            new SessionCookieAuthOptions(SessionCookieName, SessionSecret));

        var result = authenticator.Authenticate(request);

        Assert.Equal(SessionAuthenticationStatus.InvalidSession, result.Status);
        Assert.Null(result.User);
    }

    [Theory]
    [InlineData(null, 1, true)]
    [InlineData(null, 2, false)]
    [InlineData(1, 2, false)]
    [InlineData(2, 2, true)]
    [InlineData(2, 1, false)]
    public void Authenticate_RequiresTheConfiguredSessionVersion(int? tokenVersion, int requiredVersion, bool accepted)
    {
        var token = CreateSessionToken(777, 3600, tokenVersion);
        var authenticator = new SessionCookieAuthenticator(
            new SessionCookieAuthOptions(SessionCookieName, SessionSecret, requiredVersion));

        var result = authenticator.Authenticate(CreateRequestWithCookie(token));

        Assert.Equal(accepted ? SessionAuthenticationStatus.Authenticated : SessionAuthenticationStatus.InvalidSession, result.Status);
    }

    [Fact]
    public void Authenticate_ReadsVerifiedContactOnlyFromTheSignedClaim()
    {
        var checkedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var token = CreateSessionToken(777, 3600, 2, new { email = "verified@example.test", checkedAt });
        var authenticator = new SessionCookieAuthenticator(
            new SessionCookieAuthOptions(SessionCookieName, SessionSecret, 2));

        var result = authenticator.Authenticate(CreateRequestWithCookie(token));

        Assert.Equal("verified@example.test", result.User?.NotificationContact?.Email);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkedAt), result.User?.NotificationContact?.CheckedAt);
    }

    [Fact]
    public void Authenticate_RejectsMalformedVersionsAndFutureContactObservations()
    {
        var authenticator = new SessionCookieAuthenticator(
            new SessionCookieAuthOptions(SessionCookieName, SessionSecret));
        var malformedVersion = CreateSessionToken(777, 3600, "1");
        var futureContact = CreateSessionToken(777, 3600, 1, new
        {
            email = "verified@example.test",
            checkedAt = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds()
        });

        Assert.Equal(SessionAuthenticationStatus.InvalidSession, authenticator.Authenticate(CreateRequestWithCookie(malformedVersion)).Status);
        Assert.Equal(SessionAuthenticationStatus.InvalidSession, authenticator.Authenticate(CreateRequestWithCookie(futureContact)).Status);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(" 2 ", 2)]
    [InlineData("2147483647", 2147483647)]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("+2", null)]
    [InlineData("01", null)]
    [InlineData("2.0", null)]
    [InlineData("2147483648", null)]
    public void Configuration_RejectsInvalidSessionVersions(string? value, int? expected)
    {
        var previousSecret = Environment.GetEnvironmentVariable("AUTH_SESSION_SECRET");
        var previousVersion = Environment.GetEnvironmentVariable("AUTH_SESSION_VERSION");
        try
        {
            Environment.SetEnvironmentVariable("AUTH_SESSION_SECRET", SessionSecret);
            Environment.SetEnvironmentVariable("AUTH_SESSION_VERSION", value);
            var options = SessionCookieAuthOptionsResolver.ResolveFromEnvironment(out var error);
            Assert.Equal(expected, options?.SessionVersion);
            Assert.Equal(expected is null, error is not null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTH_SESSION_SECRET", previousSecret);
            Environment.SetEnvironmentVariable("AUTH_SESSION_VERSION", previousVersion);
        }
    }

    private static HttpRequest CreateRequestWithCookie(string token)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{SessionCookieName}={token}";
        return context.Request;
    }

    private static string CreateSessionToken(long userId, int expiresInSeconds, object? version = null, object? notificationContact = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = new Dictionary<string, object?>
        {
            ["iat"] = now,
            ["exp"] = now + expiresInSeconds,
            ["user"] = new
            {
                id = userId,
                login = "test-user",
                name = (string?)null,
                email = (string?)null,
                avatarUrl = (string?)null
            }
        };
        if (version is not null) payload["version"] = version;
        if (notificationContact is not null) payload["notificationContact"] = notificationContact;
        var payloadJson = JsonSerializer.Serialize(payload);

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
}
