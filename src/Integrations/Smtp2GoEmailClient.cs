using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace framework_backend;

public sealed record Smtp2GoEmail(
    [property: JsonPropertyName("sender")] string Sender,
    [property: JsonPropertyName("to")] string[] To,
    [property: JsonPropertyName("subject")] string Subject,
    [property: JsonPropertyName("html_body")] string HtmlBody,
    [property: JsonPropertyName("text_body")] string TextBody,
    [property: JsonPropertyName("custom_headers")] Smtp2GoHeader[] CustomHeaders,
    [property: JsonPropertyName("fastaccept")] bool FastAccept);

public sealed record Smtp2GoHeader(
    [property: JsonPropertyName("header")] string Header,
    [property: JsonPropertyName("value")] string Value);

public enum Smtp2GoEmailOutcome { Accepted, Rejected, Unknown }

public sealed class Smtp2GoEmailClient(IHttpClientFactory clients, ILogger<Smtp2GoEmailClient> logger)
{
    public async Task<Smtp2GoEmailOutcome> SendAsync(
        Smtp2GoEmail email,
        string apiKey,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.smtp2go.com/v3/email/send")
            {
                Content = JsonContent.Create(email)
            };
            request.Headers.Add("X-Smtp2go-Api-Key", apiKey);
            using var response = await clients.CreateClient(nameof(Smtp2GoEmailClient)).SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                var rejected = (int)response.StatusCode is >= 400 and < 500 && response.StatusCode != HttpStatusCode.RequestTimeout;
                logger.LogWarning("SMTP2GO notification returned HTTP {StatusCode}.", (int)response.StatusCode);
                return rejected ? Smtp2GoEmailOutcome.Rejected : Smtp2GoEmailOutcome.Unknown;
            }

            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: deadline.Token);
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                if (data.TryGetProperty("error_code", out var errorCode) && errorCode.ValueKind == JsonValueKind.String)
                {
                    logger.LogWarning("SMTP2GO explicitly rejected the notification.");
                    return Smtp2GoEmailOutcome.Rejected;
                }
                if (data.TryGetProperty("succeeded", out var succeeded) && succeeded.ValueKind == JsonValueKind.Number &&
                    succeeded.TryGetInt32(out var acceptedCount) &&
                    data.TryGetProperty("failed", out var failed) && failed.ValueKind == JsonValueKind.Number &&
                    failed.TryGetInt32(out var failedCount))
                {
                    var noFailures = !data.TryGetProperty("failures", out var failures) ||
                        (failures.ValueKind == JsonValueKind.Array && failures.GetArrayLength() == 0);
                    if (acceptedCount == 1 && failedCount == 0 && noFailures) return Smtp2GoEmailOutcome.Accepted;
                    if (acceptedCount == 0 && failedCount > 0)
                    {
                        logger.LogWarning("SMTP2GO rejected the notification recipient.");
                        return Smtp2GoEmailOutcome.Rejected;
                    }
                }
            }
            logger.LogWarning("SMTP2GO did not provide a valid single-recipient acknowledgement.");
            return Smtp2GoEmailOutcome.Unknown;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("SMTP2GO notification was interrupted; delivery is unknown and will not be retried.");
            return Smtp2GoEmailOutcome.Unknown;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            logger.LogWarning("SMTP2GO notification could not be confirmed ({FailureType}); it will not be retried.", exception.GetType().Name);
            return Smtp2GoEmailOutcome.Unknown;
        }
    }
}
