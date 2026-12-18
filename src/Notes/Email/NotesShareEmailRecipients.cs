using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Mail;
using System.Text.Json;

namespace framework_backend;

public sealed record NotesShareEmailRecipient(string? Email, string? UnavailableReason = null);

public sealed class NotesShareEmailRecipients(
    IAuthUserContactRepository contacts,
    IHttpClientFactory clients,
    NotesShareEmailOptions options,
    ILogger<NotesShareEmailRecipients> logger)
{
    public async Task<NotesShareEmailRecipient> ResolveAsync(long userId, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.RecipientTimeout);
        try
        {
            var stored = await contacts.GetAsync(userId, deadline.Token);
            var storedEmail = stored?.Email;
            if (IsDeliverable(storedEmail)) return new(storedEmail);
            if (storedEmail is not null)
                logger.LogWarning("Stored notification address is not deliverable for user {UserId}; checking public profile.", userId);

            if (string.IsNullOrWhiteSpace(options.GitHubToken))
            {
                logger.LogWarning("GitHub public-email fallback is not configured for user {UserId}.", userId);
                return new(null, "github_not_configured");
            }
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"https://api.github.com/user/{userId.ToString(CultureInfo.InvariantCulture)}");
            request.Headers.UserAgent.ParseAdd("darketomaly-notes/1.0");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", options.GitHubToken);
            using var response = await clients.CreateClient(nameof(NotesShareEmailRecipients)).SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return new(null, "no_email");
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("GitHub public-email lookup failed for user {UserId} with HTTP {StatusCode}.", userId, (int)response.StatusCode);
                return new(null, "recipient_lookup_failed");
            }
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: deadline.Token);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
                !id.TryGetInt64(out var actualUserId) || actualUserId != userId ||
                !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "User" ||
                !root.TryGetProperty("email", out var email) || email.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                logger.LogWarning("GitHub public-email lookup returned an invalid identity for user {UserId}.", userId);
                return new(null, "recipient_lookup_failed");
            }
            var publicEmail = email.GetString();
            return IsDeliverable(publicEmail) ? new(publicEmail) : new(null, "no_email");
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Notification recipient lookup was interrupted for user {UserId}.", userId);
            return new(null, "recipient_lookup_failed");
        }
        catch (Exception exception) when (exception is AuthContactStorageException or HttpRequestException or IOException or JsonException)
        {
            logger.LogWarning("Notification recipient lookup failed for user {UserId} ({FailureType}).", userId, exception.GetType().Name);
            return new(null, "recipient_lookup_failed");
        }
    }

    private static bool IsDeliverable([NotNullWhen(true)] string? email) =>
        !string.IsNullOrWhiteSpace(email) && email.Length <= 320 && !email.Any(char.IsControl) &&
        MailAddress.TryCreate(email, out var address) && address.DisplayName.Length == 0 &&
        address.Address == email &&
        !address.Host.Equals("users.noreply.github.com", StringComparison.OrdinalIgnoreCase) &&
        !address.Host.Equals("noreply.github.com", StringComparison.OrdinalIgnoreCase);
}
