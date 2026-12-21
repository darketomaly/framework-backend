using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace framework_backend;

public enum SessionAuthenticationStatus
{
    Authenticated,
    MissingSession,
    InvalidSession,
    Misconfigured
}

public sealed record AuthenticatedSessionUser(
    long Id,
    string Login,
    string? Name,
    string? Email,
    string? AvatarUrl,
    VerifiedNotificationContact? NotificationContact = null,
    DateTimeOffset? IssuedAt = null);

public sealed record VerifiedNotificationContact(string? Email, DateTimeOffset CheckedAt);

public sealed record SessionAuthenticationResult(
    SessionAuthenticationStatus Status,
    AuthenticatedSessionUser? User,
    string? Message = null)
{
    public static SessionAuthenticationResult Authenticated(AuthenticatedSessionUser user) =>
        new(SessionAuthenticationStatus.Authenticated, user);

    public static SessionAuthenticationResult MissingSession() =>
        new(SessionAuthenticationStatus.MissingSession, null);

    public static SessionAuthenticationResult InvalidSession() =>
        new(SessionAuthenticationStatus.InvalidSession, null);

    public static SessionAuthenticationResult Misconfigured(string message) =>
        new(SessionAuthenticationStatus.Misconfigured, null, message);
}

public interface ISessionCookieAuthenticator
{
    SessionAuthenticationResult Authenticate(HttpRequest request);
}

public sealed record SessionCookieAuthOptions(string CookieName, string SessionSecret, int SessionVersion = 1);

public static class SessionCookieAuthOptionsResolver
{
    private const string DefaultCookieName = "darketomaly_session";

    public static SessionCookieAuthOptions? ResolveFromEnvironment(out string? errorMessage)
    {
        var sessionSecret = Environment.GetEnvironmentVariable("AUTH_SESSION_SECRET")?.Trim();
        if (string.IsNullOrWhiteSpace(sessionSecret))
        {
            errorMessage = "AUTH_SESSION_SECRET must be configured for notes API authentication.";
            return null;
        }

        if (sessionSecret.Length < 32)
        {
            errorMessage = "AUTH_SESSION_SECRET must be at least 32 characters.";
            return null;
        }

        var cookieName = Environment.GetEnvironmentVariable("SESSION_COOKIE_NAME")?.Trim();
        if (string.IsNullOrWhiteSpace(cookieName))
        {
            cookieName = DefaultCookieName;
        }

        errorMessage = null;
        var versionValue = Environment.GetEnvironmentVariable("AUTH_SESSION_VERSION")?.Trim();
        var sessionVersion = 1;
        if (!string.IsNullOrEmpty(versionValue) &&
            (!int.TryParse(versionValue, NumberStyles.None, CultureInfo.InvariantCulture, out sessionVersion) ||
             sessionVersion < 1 ||
             versionValue[0] == '0'))
        {
            errorMessage = "AUTH_SESSION_VERSION must be an integer between 1 and 2147483647.";
            return null;
        }

        return new SessionCookieAuthOptions(cookieName, sessionSecret, sessionVersion);
    }
}

public sealed class SessionCookieAuthenticator : ISessionCookieAuthenticator
{
    private readonly SessionCookieAuthOptions? _options;
    private readonly string? _configurationError;

    public SessionCookieAuthenticator(SessionCookieAuthOptions? options, string? configurationError = null)
    {
        _options = options;
        _configurationError = configurationError;
    }

    public static SessionCookieAuthenticator CreateFromEnvironment()
    {
        var options = SessionCookieAuthOptionsResolver.ResolveFromEnvironment(out var errorMessage);
        return new SessionCookieAuthenticator(options, errorMessage);
    }

    public SessionAuthenticationResult Authenticate(HttpRequest request)
    {
        if (_options is null)
        {
            return SessionAuthenticationResult.Misconfigured(
                _configurationError ?? "Session auth configuration is missing.");
        }

        if (!request.Cookies.TryGetValue(_options.CookieName, out var token) ||
            string.IsNullOrWhiteSpace(token))
        {
            return SessionAuthenticationResult.MissingSession();
        }

        if (!TryReadSessionToken(token, _options, out var user))
        {
            return SessionAuthenticationResult.InvalidSession();
        }

        return SessionAuthenticationResult.Authenticated(user);
    }

    private static bool TryReadSessionToken(
        string token,
        SessionCookieAuthOptions options,
        out AuthenticatedSessionUser user)
    {
        user = default!;
        var tokenParts = token.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (tokenParts.Length != 2)
        {
            return false;
        }

        var encodedPayload = tokenParts[0];
        var providedSignature = tokenParts[1];
        var expectedSignature = SignPayload(encodedPayload, options.SessionSecret);
        if (!FixedTimeEquals(providedSignature, expectedSignature))
        {
            return false;
        }

        if (!TryDecodeBase64Url(encodedPayload, out var payloadJson))
        {
            return false;
        }

        try
        {
            using var payloadDoc = JsonDocument.Parse(payloadJson);
            var root = payloadDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var tokenVersion = 1;
            if (root.TryGetProperty("version", out var versionElement) &&
                (versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out tokenVersion)))
            {
                return false;
            }

            if (tokenVersion != options.SessionVersion)
            {
                return false;
            }

            if (!root.TryGetProperty("exp", out var expElement) ||
                !expElement.TryGetInt64(out var expUnix))
            {
                return false;
            }

            var currentUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (expUnix <= currentUnix)
            {
                return false;
            }

            if (!root.TryGetProperty("user", out var userElement) ||
                userElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!userElement.TryGetProperty("id", out var idElement) ||
                !idElement.TryGetInt64(out var userId))
            {
                return false;
            }

            if (!userElement.TryGetProperty("login", out var loginElement) ||
                loginElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var login = loginElement.GetString();
            if (string.IsNullOrWhiteSpace(login))
            {
                return false;
            }

            var name = TryReadNullableStringProperty(userElement, "name");
            var email = TryReadNullableStringProperty(userElement, "email");
            var avatarUrl = TryReadNullableStringProperty(userElement, "avatarUrl");

            VerifiedNotificationContact? notificationContact = null;
            if (root.TryGetProperty("notificationContact", out var contactElement))
            {
                if (contactElement.ValueKind != JsonValueKind.Object ||
                    !contactElement.TryGetProperty("email", out var contactEmail) ||
                    contactEmail.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                    !contactElement.TryGetProperty("checkedAt", out var checkedAtElement) ||
                    checkedAtElement.ValueKind != JsonValueKind.Number ||
                    !checkedAtElement.TryGetInt64(out var checkedAt) ||
                    checkedAt <= 0 ||
                    checkedAt > DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds())
                {
                    return false;
                }

                notificationContact = new VerifiedNotificationContact(
                    contactEmail.ValueKind == JsonValueKind.String ? contactEmail.GetString() : null,
                    DateTimeOffset.FromUnixTimeMilliseconds(checkedAt));
            }

            DateTimeOffset? issuedAt = null;
            if (root.TryGetProperty("iat", out var issuedAtElement) &&
                issuedAtElement.ValueKind == JsonValueKind.Number &&
                issuedAtElement.TryGetInt64(out var issuedAtUnix) &&
                issuedAtUnix > 0 && issuedAtUnix <= currentUnix + 60 && issuedAtUnix < expUnix)
            {
                issuedAt = DateTimeOffset.FromUnixTimeSeconds(issuedAtUnix);
            }

            user = new AuthenticatedSessionUser(userId, login, name, email, avatarUrl, notificationContact, issuedAt);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? TryReadNullableStringProperty(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }

    private static string SignPayload(string encodedPayload, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(encodedPayload));
        return EncodeBase64Url(hash);
    }

    private static bool TryDecodeBase64Url(string value, out string decodedValue)
    {
        decodedValue = string.Empty;
        var normalized = value.Replace('-', '+').Replace('_', '/');
        var padding = normalized.Length % 4;
        if (padding > 0)
        {
            normalized = normalized.PadRight(normalized.Length + (4 - padding), '=');
        }

        try
        {
            var decodedBytes = Convert.FromBase64String(normalized);
            decodedValue = Encoding.UTF8.GetString(decodedBytes);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);

        if (leftBytes.Length != rightBytes.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static string EncodeBase64Url(byte[] value) =>
        Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}
