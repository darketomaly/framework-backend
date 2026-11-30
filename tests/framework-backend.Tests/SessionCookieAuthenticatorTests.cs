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

    private static HttpRequest CreateRequestWithCookie(string token)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{SessionCookieName}={token}";
        return context.Request;
    }

    private static string CreateSessionToken(long userId, int expiresInSeconds)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payloadJson = JsonSerializer.Serialize(new
        {
            iat = now,
            exp = now + expiresInSeconds,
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
}
