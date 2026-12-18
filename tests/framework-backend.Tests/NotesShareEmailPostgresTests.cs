using System.Net;
using System.Text.Json;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesShareGrantsApiTests
{
    [LocalPostgresFact]
    public async Task PostgresShareEmail_ConcurrentAddsNotifyOnlyOnceAndOnlyAfterCommit()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await SeedSharingDatabaseAsync(database);
        var documents = new PostgresNotesDocumentRepository();
        await documents.GetAsync(98101, "sharing-test", default);
        var grants = new PostgresNotesShareGrantRepository();
        var notifier = new TestShareEmailNotifier();
        notifier.BeforeNotify = async grant =>
        {
            var visible = await grants.ListActiveForScopeAsync(98101, "sharing-test", "board-49", default);
            Assert.Equal(grant.GrantId, Assert.Single(visible).GrantId);
        };
        await using var fixture = await CreateFixtureAsync(
            documents, grants, new PostgresNotesCollaboratorRepository(), emailNotifier: notifier);
        fixture.UserLookup.AddUser(new NotesPublicUserSuggestion(98222, "octocat", null, null));
        var token = CreateSessionToken(98101, "owner");
        string Body(string role) => JsonSerializer.Serialize(new
        {
            workspaceId = "sharing-test", scopeRootBoardId = "board-49", role, inviteeLogin = "octocat"
        });
        async Task<string?> AddAsync(string role)
        {
            using var response = await SendAuthorizedJsonAsync(
                fixture.Client, token, HttpMethod.Post, "/v1/notes/share/grants", Body(role));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("notification").GetProperty("status").GetString();
        }

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => AddAsync("editor")));
        Assert.Single(outcomes, status => status == "accepted");
        Assert.Equal(7, outcomes.Count(status => status == "not_requested"));
        var initial = Assert.Single(notifier.Calls);
        Assert.Equal("Board 49", initial.Title);
        Assert.Equal("not_requested", await AddAsync("viewer"));
        Assert.Equal("viewer", Assert.Single(await grants.ListActiveForScopeAsync(
            98101, "sharing-test", "board-49", default)).Role);
        Assert.Single(notifier.Calls);

        Assert.NotNull(await grants.RevokeActiveGrantAsync(
            98101, "sharing-test", initial.Grant.GrantId, 98101, default));
        Assert.Equal("accepted", await AddAsync("editor"));
        Assert.Equal(2, notifier.Calls.Count);
        Assert.Equal(2, notifier.Calls.Select(call => call.Grant.GrantId).Distinct().Count());
    }
}
