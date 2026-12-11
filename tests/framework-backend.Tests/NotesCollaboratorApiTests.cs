using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesShareGrantsApiTests
{
    [Theory]
    [InlineData("")]
    [InlineData("effective-v2")]
    [InlineData("effective-v1&view=direct")]
    public async Task ShareGrantList_RejectsUnsupportedViewWithoutReadingStorage(string view)
    {
        await using var fixture = await CreateFixtureAsync(collaboratorRepository: new UnavailableCollaboratorRepository());
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/v1/notes/share/grants?boardId=home&view={view}");
        request.Headers.Add("Cookie", $"{SessionCookieName}={CreateSessionToken(8101, "owner")}");
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_collaborator_view", body.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ShareGrantList_IndexFailureIsExplicit_NotADocumentFallback()
    {
        await using var fixture = await CreateFixtureAsync(collaboratorRepository: new UnavailableCollaboratorRepository());
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "/v1/notes/share/grants?boardId=home&view=effective-v1");
        request.Headers.Add("Cookie", $"{SessionCookieName}={CreateSessionToken(8101, "owner")}");
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var wireFixtures = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "notes-effective-collaborators.v1.json")))!;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(JsonNode.DeepEquals(wireFixtures["storageUnavailable"], JsonNode.Parse(body)));
        Assert.Equal("storage_unavailable", JsonSerializer.Deserialize<NotesSharingErrorResponseDto>(body)!.Error);
    }

    private sealed class UnavailableCollaboratorRepository : INotesCollaboratorRepository
    {
        public Task<NotesCollaboratorListing> GetForBoardAsync(
            long ownerUserId, string workspaceId, string boardId, long actorUserId, CancellationToken cancellationToken) =>
            throw new NotesRepositoryUnavailableException("Test-only unavailable index.");
    }

    private sealed class InMemoryNotesCollaboratorRepository(
        InMemoryNotesDocumentRepository documents,
        InMemoryNotesShareGrantRepository grants) : INotesCollaboratorRepository
    {
        public async Task<NotesCollaboratorListing> GetForBoardAsync(
            long ownerUserId, string workspaceId, string boardId, long actorUserId, CancellationToken cancellationToken)
        {
            var snapshot = await documents.GetAsync(ownerUserId, workspaceId, cancellationToken);
            if (snapshot is null) return new(false, false, false, []);
            if (!NotesDocumentScope.TryParseDocumentNode(snapshot.DocumentJson, out var document) || document is null ||
                !NotesDocumentScope.TryProjectScopedDocument(document, boardId, out _, out var ancestry))
                return new(true, false, false, []);

            var actorGrants = await grants.ListForPrincipalAsync(ownerUserId, workspaceId, actorUserId, cancellationToken);
            using var parsed = JsonDocument.Parse(snapshot.DocumentJson);
            var resolver = new NotesAuthorizationResolver();
            bool CanRead(string scope) => resolver.ResolveAccess(new NotesAccessRequest(
                ownerUserId, actorUserId, workspaceId, scope, parsed.RootElement, actorGrants)).CanRead;
            if (!CanRead(boardId)) return new(true, true, false, []);
            var results = new List<NotesCollaboratorGrant>();
            foreach (var scope in ancestry)
            {
                var scopeGrants = await grants.ListActiveForScopeAsync(ownerUserId, workspaceId, scope, cancellationToken);
                NotesDocumentScope.TryProjectScopedDocument(document, scope, out var scoped, out _);
                var title = CanRead(scope) ? scoped?["rootBoard"]?["title"]?.GetValue<string>() ?? scope : null;
                results.AddRange(scopeGrants.Select(grant => new NotesCollaboratorGrant(
                    grant.GrantId, grant.ScopeRootBoardId, grant.PrincipalUserId, grant.PrincipalLogin,
                    grant.PrincipalAvatarUrl, grant.Role, grant.CreatedAt, grant.UpdatedAt, title)));
            }
            return new(true, true, true, results.OrderBy(grant => grant.PrincipalLogin, StringComparer.OrdinalIgnoreCase)
                .ThenBy(grant => grant.PrincipalUserId).ToArray());
        }
    }
}
