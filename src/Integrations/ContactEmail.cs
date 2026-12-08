using System.ComponentModel.DataAnnotations;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace framework_backend;

public static class ContactEmail
{
    public static void Configure(WebApplication app)
    {
        app.MapPost("/contact", async (
            HttpRequest request,
            IHttpClientFactory httpClientFactory,
            ILogger<Program> logger) =>
        {
            if (!request.HasFormContentType)
            {
                return Results.BadRequest(new { error = "The request must use a form content type." });
            }

            var form = await request.ReadFormAsync();
            if (!string.IsNullOrWhiteSpace(form["website"]))
            {
                return Results.Ok(new { message = "Message sent." });
            }

            var email = form["email"].ToString().Trim();
            var name = form["name"].ToString().Trim();
            var messageText = form["message"].ToString().Trim();

            if (!IsValidEmail(email) ||
                string.IsNullOrWhiteSpace(messageText) ||
                messageText.Length > 10_000 ||
                name.Length > 200)
            {
                return Results.BadRequest(new { error = "Please provide a valid email address and message." });
            }

            var apiKey = Environment.GetEnvironmentVariable("SMTP2GO_API_KEY");
            var sender = Environment.GetEnvironmentVariable("CONTACT_EMAIL_FROM");
            var recipient = Environment.GetEnvironmentVariable("CONTACT_EMAIL_TO");

            if (string.IsNullOrWhiteSpace(apiKey) ||
                string.IsNullOrWhiteSpace(sender) ||
                string.IsNullOrWhiteSpace(recipient))
            {
                logger.LogError("SMTP2GO API contact email configuration is incomplete.");
                return Results.Problem("Contact email is not configured.", statusCode: 503);
            }

            var displayName = string.IsNullOrWhiteSpace(name) ? "Website visitor" : name;
            var emailRequest = new Smtp2GoEmail(
                sender,
                [recipient],
                $"New message from {displayName}",
                ContactEmailTemplate.Render(
                    displayName,
                    email,
                    messageText,
                    Environment.GetEnvironmentVariable("CONTACT_EMAIL_LOGO_URL")),
                $"Name: {displayName}\nEmail: {email}\n\n{messageText}",
                [new Smtp2GoHeader("Reply-To", email)],
                true);

            try
            {
                var client = httpClientFactory.CreateClient();
                client.DefaultRequestHeaders.Add("X-Smtp2go-Api-Key", apiKey);
                using var response = await client.PostAsJsonAsync(
                    "https://api.smtp2go.com/v3/email/send",
                    emailRequest);

                var responseBody = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogError(
                        "SMTP2GO API rejected a contact email with status {StatusCode}: {Details}",
                        response.StatusCode,
                        responseBody);
                    return Results.Problem("Unable to send the message.", statusCode: 502);
                }

                var apiResponse = System.Text.Json.JsonSerializer.Deserialize<Smtp2GoResponse>(responseBody);
                if (apiResponse?.Data?.Failed > 0)
                {
                    logger.LogError("SMTP2GO failed to send a contact email: {Details}", responseBody);
                    return Results.Problem("Unable to send the message.", statusCode: 502);
                }
            }
            catch (HttpRequestException exception)
            {
                logger.LogError(exception, "Could not reach the SMTP2GO API.");
                return Results.Problem("The email service could not be reached.", statusCode: 502);
            }

            return Results.Ok(new { message = "Message sent." });
        }).RequireCors("Website");
    }

    private static bool IsValidEmail(string email) =>
        email.Length <= 320 &&
        new EmailAddressAttribute().IsValid(email);

    private sealed record Smtp2GoEmail(
        [property: JsonPropertyName("sender")] string Sender,
        [property: JsonPropertyName("to")] string[] To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("html_body")] string HtmlBody,
        [property: JsonPropertyName("text_body")] string TextBody,
        [property: JsonPropertyName("custom_headers")] Smtp2GoHeader[] CustomHeaders,
        [property: JsonPropertyName("fastaccept")] bool FastAccept);

    private sealed record Smtp2GoHeader(
        [property: JsonPropertyName("header")] string Header,
        [property: JsonPropertyName("value")] string Value);

    private sealed record Smtp2GoResponse(
        [property: JsonPropertyName("data")] Smtp2GoResponseData? Data);

    private sealed record Smtp2GoResponseData(
        [property: JsonPropertyName("failed")] int Failed);
}
