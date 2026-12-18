using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace framework_backend.Tests;

public sealed class NotesShareEmailTests
{
    [Theory]
    [InlineData("notes@example.test")]
    [InlineData("Contact Form <notes@example.test>")]
    public async Task StoredVerifiedEmail_WinsWithoutCallingGitHubAndProducesCanonicalContent(string contactSender)
    {
        using var fixture = new Fixture("verified@example.test", from: contactSender);
        var grant = Grant();
        var result = await fixture.Notifier.NotifyAsync(grant, "Roadmap & {{Inviter}} <script>\nNew", "owner", default);

        Assert.Equal("accepted", result.Status);
        var sent = Assert.Single(fixture.Requests);
        Assert.Equal("https://api.smtp2go.com/v3/email/send", sent.Url);
        Assert.Equal("smtp-unit-key", sent.ApiKey);
        using var body = JsonDocument.Parse(sent.Body);
        var root = body.RootElement;
        Assert.Equal("verified@example.test", root.GetProperty("to")[0].GetString());
        var sender = new MailAddress(root.GetProperty("sender").GetString()!);
        Assert.Equal("Darketomaly Notes", sender.DisplayName);
        Assert.Equal("notes@example.test", sender.Address);
        Assert.False(root.GetProperty("fastaccept").GetBoolean());
        Assert.DoesNotContain("\n", root.GetProperty("subject").GetString());
        var html = root.GetProperty("html_body").GetString()!;
        Assert.Contains("Roadmap &amp; {{Inviter}} &lt;script&gt;", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("You can edit this board", root.GetProperty("text_body").GetString());
        Assert.Contains("Open board", html);
        Assert.DoesNotContain("accept invitation", html, StringComparison.OrdinalIgnoreCase);
        var text = root.GetProperty("text_body").GetString()!;
        var link = new Uri(text[(text.LastIndexOf('\n') + 1)..]);
        Assert.Equal("https://darketomaly.com/tools/notes", link.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(link.Query);
        Assert.Equal(2, query.Count);
        Assert.Equal(grant.ScopeRootBoardId, query["board"]);
        Assert.Equal("Roadmap & {{Inviter}} <script>\nNew", query["title"]);
        Assert.Equal(grant.PrincipalUserId, fixture.Contacts.LastUserId);
        Assert.Equal(0, fixture.Contacts.WriteCount);
        Assert.DoesNotContain(fixture.Logs, message => message.Contains("verified@example.test") || message.Contains("smtp-unit-key"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("8102+octocat@users.noreply.github.com")]
    [InlineData("not an email")]
    public async Task UnavailableStoredEmail_FallsBackToTheExactGitHubIdWithoutPersistingThePublicAddress(string? storedEmail)
    {
        using var fixture = new Fixture(storedEmail);
        fixture.PublicEmail = "public@example.test";
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default);

        Assert.Equal("accepted", result.Status);
        Assert.Equal(2, fixture.Requests.Count);
        var lookup = fixture.Requests[0];
        Assert.Equal("https://api.github.com/user/8102", lookup.Url);
        Assert.Equal("Bearer github-unit-key", lookup.Authorization);
        Assert.Equal(0, fixture.Contacts.WriteCount);
        using var body = JsonDocument.Parse(fixture.Requests[1].Body);
        Assert.Equal("public@example.test", body.RootElement.GetProperty("to")[0].GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("8102+octocat@users.noreply.github.com")]
    [InlineData("octocat@noreply.github.com")]
    public async Task MissingAndGitHubNoreplyAddresses_DoNotSend(string? publicEmail)
    {
        using var fixture = new Fixture(null);
        fixture.PublicEmail = publicEmail;
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default);
        Assert.Equal("unavailable", result.Status);
        Assert.Equal("no_email", result.Reason);
        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData("""{"id":999,"type":"User","email":"wrong@example.test"}""")]
    [InlineData("""{"id":8102,"type":false,"email":"wrong@example.test"}""")]
    [InlineData("""{"id":8102,"type":"Organization","email":"wrong@example.test"}""")]
    [InlineData("""{"id":8102,"type":"User"}""")]
    [InlineData("{")]
    public async Task InvalidGitHubProfiles_CannotSelectAnotherRecipient(string json)
    {
        using var fixture = new Fixture(null);
        fixture.GitHubResponse = () => JsonResponse(json);
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default);
        Assert.Equal("unavailable", result.Status);
        Assert.Equal("recipient_lookup_failed", result.Reason);
        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task GitHubRejection_DoesNotSendOrRetry(int status)
    {
        using var fixture = new Fixture(null);
        fixture.GitHubResponse = () => new HttpResponseMessage((HttpStatusCode)status);
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default);
        Assert.Equal("unavailable", result.Status);
        Assert.Equal("recipient_lookup_failed", result.Reason);
        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData(200, """{"data":{"succeeded":1,"failed":0}}""", "accepted")]
    [InlineData(200, """{"data":{"succeeded":1,"failed":0,"failures":[]}}""", "accepted")]
    [InlineData(200, """{"data":{"succeeded":1,"failed":0,"failures":["contradictory"]}}""", "unknown")]
    [InlineData(200, """{"data":{"succeeded":0,"failed":1}}""", "failed")]
    [InlineData(400, """{"data":{"error":"secret-recipient@example.test"}}""", "failed")]
    [InlineData(429, "{}", "failed")]
    [InlineData(408, "{}", "unknown")]
    [InlineData(500, "{}", "unknown")]
    [InlineData(302, "{}", "unknown")]
    [InlineData(200, "{}", "unknown")]
    [InlineData(200, """{"data":{"failed":0}}""", "unknown")]
    [InlineData(200, """{"data":{"succeeded":1,"failed":1}}""", "unknown")]
    [InlineData(200, """{"data":{"succeeded":2,"failed":0}}""", "unknown")]
    [InlineData(200, """{"data":{"error_code":"rejected"}}""", "failed")]
    [InlineData(200, "{", "unknown")]
    public async Task ProviderResponses_NeverClaimUnacknowledgedDeliveryOrRetry(int status, string json, string expected)
    {
        using var fixture = new Fixture("verified@example.test");
        fixture.SmtpResponse = () => JsonResponse(json, (HttpStatusCode)status);
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default);
        Assert.Equal(expected, result.Status);
        Assert.Single(fixture.Requests);
        Assert.DoesNotContain(fixture.Logs, message => message.Contains("secret-recipient@example.test") || message.Contains("verified@example.test"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderDeadline_CoversBothHeadersAndBodyWithoutRetry(bool stallBody)
    {
        using var fixture = new Fixture("verified@example.test", timeout: TimeSpan.FromMilliseconds(30));
        fixture.StallSmtpHeaders = !stallBody;
        if (stallBody) fixture.SmtpResponse = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) };
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("unknown", result.Status);
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task RecipientDeadline_StopsTheLookupWithoutAttemptingDelivery()
    {
        using var fixture = new Fixture(null, timeout: TimeSpan.FromMilliseconds(30));
        fixture.StallGitHub = true;
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("unavailable", result.Status);
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task StorageFailure_IsNotMisreportedAsARecipientOrProviderSuccess()
    {
        using var fixture = new Fixture(null);
        fixture.Contacts.Unavailable = true;
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default);
        Assert.Equal("unavailable", result.Status);
        Assert.Equal("recipient_lookup_failed", result.Reason);
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task NetworkFailure_IsUnknownAndDoesNotLeakRecipientDetailsOrRetry()
    {
        using var fixture = new Fixture("verified@example.test");
        fixture.SmtpResponse = () => throw new HttpRequestException("secret-recipient@example.test");
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default);
        Assert.Equal("unknown", result.Status);
        Assert.Single(fixture.Requests);
        Assert.DoesNotContain(fixture.Logs, message => message.Contains("secret-recipient@example.test"));
    }

    [Fact]
    public async Task MissingGitHubToken_IsExplicitAndCannotMakeAnUnauthenticatedFallback()
    {
        using var fixture = new Fixture(null, githubToken: null);
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default);
        Assert.Equal("unavailable", result.Status);
        Assert.Equal("github_not_configured", result.Reason);
        Assert.Empty(fixture.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid\r\nkey")]
    public async Task MissingOrInvalidProviderKey_CannotThrowAfterGrantCommit(string? apiKey)
    {
        using var fixture = new Fixture("verified@example.test", apiKey: apiKey);
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default);
        Assert.Equal("failed", result.Status);
        Assert.Equal("not_configured", result.Reason);
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task CancelledRequest_DoesNotStartRecipientLookupOrDelivery()
    {
        using var fixture = new Fixture("verified@example.test");
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", new CancellationToken(true));
        Assert.Equal("not_requested", result.Status);
        Assert.Equal("request_cancelled", result.Reason);
        Assert.Empty(fixture.Requests);
        Assert.Null(fixture.Contacts.LastUserId);
    }

    [Theory]
    [InlineData(null, "https://darketomaly.com/tools/notes")]
    [InlineData("notes@example.test", "http://darketomaly.com/tools/notes")]
    [InlineData("notes@example.test", "https://darketomaly.com/tools/notes?ownerUserId=1")]
    [InlineData("notes@example.test\r\nBcc: other@example.test", "https://darketomaly.com/tools/notes")]
    public async Task MissingOrInvalidConfiguration_CannotSend(string? from, string boardUrl)
    {
        using var fixture = new Fixture("verified@example.test", from: from, boardUrl: boardUrl);
        var result = await fixture.Notifier.NotifyAsync(Grant(), "Company", "owner", default);
        Assert.Equal("failed", result.Status);
        Assert.Equal("not_configured", result.Reason);
        Assert.Empty(fixture.Requests);
        Assert.Null(fixture.Contacts.LastUserId);
    }

    private static NotesShareGrantRecord Grant() => new(
        7, 8101, "default", "company", 8102, "octocat", null, "editor", null, 8101,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null);

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class Fixture : IHttpClientFactory, IDisposable
    {
        private readonly HttpClient _client;
        public NotesShareEmailNotifier Notifier { get; }
        public TestContacts Contacts { get; }
        public List<CapturedRequest> Requests { get; } = [];
        public List<string> Logs { get; } = [];
        public string? PublicEmail { get; set; }
        public Func<HttpResponseMessage>? GitHubResponse { get; set; }
        public Func<HttpResponseMessage> SmtpResponse { get; set; } = () => JsonResponse("""{"data":{"succeeded":1,"failed":0}}""");
        public bool StallSmtpHeaders { get; set; }
        public bool StallGitHub { get; set; }

        public Fixture(string? storedEmail, TimeSpan? timeout = null, string? from = "Notes <notes@example.test>",
            string boardUrl = "https://darketomaly.com/tools/notes", string? apiKey = "smtp-unit-key", string? githubToken = "github-unit-key")
        {
            Contacts = new(storedEmail);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SMTP2GO_API_KEY"] = apiKey,
                ["CONTACT_EMAIL_FROM"] = from,
                ["NOTES_SHARE_EMAIL_BOARD_URL"] = boardUrl,
                ["GITHUB_API_TOKEN"] = githubToken
            }).Build();
            var options = NotesShareEmailOptions.Read(configuration) with
            {
                RecipientTimeout = timeout ?? TimeSpan.FromSeconds(5),
                SendTimeout = timeout ?? TimeSpan.FromSeconds(10)
            };
            _client = new HttpClient(new Handler(HandleAsync)) { Timeout = Timeout.InfiniteTimeSpan };
            var recipients = new NotesShareEmailRecipients(Contacts, this, options, new TestLogger<NotesShareEmailRecipients>(Logs));
            var smtp = new Smtp2GoEmailClient(this, new TestLogger<Smtp2GoEmailClient>(Logs));
            Notifier = new(options, recipients, smtp, new TestLogger<NotesShareEmailNotifier>(Logs));
        }

        public HttpClient CreateClient(string name) => _client;
        public void Dispose() => _client.Dispose();

        private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(request.RequestUri!.AbsoluteUri,
                request.Headers.TryGetValues("X-Smtp2go-Api-Key", out var keys) ? keys.Single() : null,
                request.Headers.Authorization?.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            if (request.RequestUri.Host == "api.github.com")
            {
                if (StallGitHub) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return GitHubResponse?.Invoke() ?? JsonResponse(JsonSerializer.Serialize(new { id = 8102, type = "User", email = PublicEmail }));
            }
            Assert.Equal("api.smtp2go.com", request.RequestUri.Host);
            if (StallSmtpHeaders) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return SmtpResponse();
        }
    }

    private sealed record CapturedRequest(string Url, string? ApiKey, string? Authorization, string Body);
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class TestContacts(string? email) : IAuthUserContactRepository
    {
        public long? LastUserId { get; private set; }
        public int WriteCount { get; private set; }
        public bool Unavailable { get; set; }
        public Task<AuthUserContact?> GetAsync(long gitHubUserId, CancellationToken cancellationToken)
        {
            LastUserId = gitHubUserId;
            if (Unavailable) throw new AuthContactStorageException("Unavailable");
            return Task.FromResult<AuthUserContact?>(email is null ? null : new(gitHubUserId, email, DateTimeOffset.UtcNow));
        }
        public Task UpsertAsync(AuthUserContact contact, CancellationToken cancellationToken)
        {
            WriteCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class TestLogger<T>(List<string> messages) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => messages.Add(formatter(state, exception));
    }

    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
