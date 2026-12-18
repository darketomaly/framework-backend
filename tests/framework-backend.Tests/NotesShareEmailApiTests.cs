using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesShareGrantsApiTests
{
    [Theory]
    [InlineData("accepted", null)]
    [InlineData("unavailable", "no_email")]
    [InlineData("failed", "provider_rejected")]
    [InlineData("unknown", "delivery_unconfirmed")]
    public async Task ShareEmail_OutcomeCannotUndoTheCommittedGrant(string status, string? reason)
    {
        var notifier = new TestShareEmailNotifier { Result = new(status, reason) };
        await using var fixture = await CreateFixtureAsync(emailNotifier: notifier);
        SeedEmailBoard(fixture);
        notifier.BeforeNotify = async grant =>
        {
            var stored = await fixture.App.Services.GetRequiredService<INotesShareGrantRepository>()
                .ListActiveForScopeAsync(8101, "default", "company", default);
            Assert.Equal(grant.GrantId, Assert.Single(stored).GrantId);
        };
        using var response = await SendAuthorizedJsonAsync(
            fixture.Client, CreateSessionToken(8101, "owner"), HttpMethod.Post, "/v1/notes/share/grants", EmailGrantBody());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var notification = json.RootElement.GetProperty("notification");
        Assert.Equal(status, notification.GetProperty("status").GetString());
        if (reason is null) Assert.False(notification.TryGetProperty("reason", out _));
        else Assert.Equal(reason, notification.GetProperty("reason").GetString());
        Assert.Equal(8102, json.RootElement.GetProperty("grant").GetProperty("principalUserId").GetInt64());
        Assert.False(json.RootElement.GetProperty("grant").TryGetProperty("email", out _));
        var call = Assert.Single(notifier.Calls);
        Assert.Equal("Company", call.Title);
        Assert.Equal("owner", call.Inviter);
        Assert.Null(call.Grant.SourceInvitationId);
    }

    [Fact]
    public async Task ShareEmail_RepeatedAddsAndRoleChangesDoNotResendButReadditionDoes()
    {
        var notifier = new TestShareEmailNotifier();
        await using var fixture = await CreateFixtureAsync(emailNotifier: notifier);
        SeedEmailBoard(fixture);
        var token = CreateSessionToken(8101, "owner");
        using var first = await SendAuthorizedJsonAsync(fixture.Client, token, HttpMethod.Post, "/v1/notes/share/grants", EmailGrantBody());
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var id = firstJson.RootElement.GetProperty("grant").GetProperty("grantId").GetString();
        foreach (var role in new[] { "editor", "viewer" })
        {
            using var repeat = await SendAuthorizedJsonAsync(fixture.Client, token, HttpMethod.Post, "/v1/notes/share/grants", EmailGrantBody(role));
            Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
            using var json = JsonDocument.Parse(await repeat.Content.ReadAsStringAsync());
            Assert.Equal("not_requested", json.RootElement.GetProperty("notification").GetProperty("status").GetString());
            Assert.Equal("already_shared", json.RootElement.GetProperty("notification").GetProperty("reason").GetString());
            Assert.Equal(role, json.RootElement.GetProperty("grant").GetProperty("role").GetString());
        }
        Assert.Single(notifier.Calls);
        using var revoke = new HttpRequestMessage(HttpMethod.Delete, $"/v1/notes/share/grants/{id}?workspaceId=default");
        revoke.Headers.Add("Cookie", $"{SessionCookieName}={token}");
        using var revoked = await fixture.Client.SendAsync(revoke);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        using var readded = await SendAuthorizedJsonAsync(fixture.Client, token, HttpMethod.Post, "/v1/notes/share/grants", EmailGrantBody());
        Assert.Equal(HttpStatusCode.OK, readded.StatusCode);
        Assert.Equal(2, notifier.Calls.Count);
        Assert.Equal(2, notifier.Calls.Select(call => call.Grant.GrantId).Distinct().Count());
    }

    [Fact]
    public async Task ShareEmail_InvalidScopeAndMissingInviteeCannotNotify()
    {
        var notifier = new TestShareEmailNotifier();
        await using var fixture = await CreateFixtureAsync(emailNotifier: notifier);
        SeedEmailBoard(fixture);
        var token = CreateSessionToken(8101, "owner");
        using var invalid = await SendAuthorizedJsonAsync(fixture.Client, token, HttpMethod.Post, "/v1/notes/share/grants",
            EmailGrantBody().Replace("\"company\"", "\"missing\""));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var missing = await SendAuthorizedJsonAsync(fixture.Client, token, HttpMethod.Post, "/v1/notes/share/grants",
            EmailGrantBody().Replace("\"octocat\"", "\"unknown\""));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        fixture.UserLookup.AddUser(new NotesPublicUserSuggestion(8101, "owner", null, null));
        using var self = await SendAuthorizedJsonAsync(fixture.Client, token, HttpMethod.Post, "/v1/notes/share/grants",
            EmailGrantBody().Replace("\"octocat\"", "\"owner\""));
        Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);
        using var unauthenticated = await SendAuthorizedJsonAsync(
            fixture.Client, "invalid", HttpMethod.Post, "/v1/notes/share/grants", EmailGrantBody());
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Empty(notifier.Calls);
    }

    [Fact]
    public async Task ShareEmail_StorageRejectionCannotTriggerAnEmail()
    {
        var notifier = new TestShareEmailNotifier();
        await using var fixture = await CreateFixtureAsync(
            grantRepository: new InMemoryNotesShareGrantRepository { RejectUpserts = true }, emailNotifier: notifier);
        SeedEmailBoard(fixture);
        using var response = await SendAuthorizedJsonAsync(
            fixture.Client, CreateSessionToken(8101, "owner"), HttpMethod.Post, "/v1/notes/share/grants", EmailGrantBody());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(notifier.Calls);
    }

    private static string EmailGrantBody(string role = "editor") =>
        $$"""{"workspaceId":"default","scopeRootBoardId":"company","role":"{{role}}","inviteeLogin":"octocat"}""";

    private static void SeedEmailBoard(TestFixture fixture)
    {
        fixture.Documents.Upsert(8101, "default",
            """
            {"version":1,"rootBoard":{"id":"home","title":"Home","items":[
              {"id":"group-company","type":"group","board":{"id":"company","title":"Company","items":[],"connections":[]}}
            ],"connections":[]},"metadata":{"ownerId":"8101","workspaceId":"default"}}
            """);
        fixture.UserLookup.AddUser(new NotesPublicUserSuggestion(8102, "octocat", null, null));
    }

    private sealed class TestShareEmailNotifier : INotesShareEmailNotifier
    {
        public ConcurrentQueue<(NotesShareGrantRecord Grant, string Title, string Inviter)> Calls { get; } = new();
        public NotesShareGrantNotificationDto Result { get; init; } = new("accepted");
        public Func<NotesShareGrantRecord, Task>? BeforeNotify { get; set; }

        public async Task<NotesShareGrantNotificationDto> NotifyAsync(
            NotesShareGrantRecord grant, string boardTitle, string inviterLogin, CancellationToken cancellationToken)
        {
            if (BeforeNotify is not null) await BeforeNotify(grant);
            Calls.Enqueue((grant, boardTitle, inviterLogin));
            return Result;
        }
    }
}
