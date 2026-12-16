using System.Net;
using System.Text.Json;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesDocumentApiTests
{
    [Theory]
    [InlineData("company", "company,department")]
    [InlineData("project", "")]
    public async Task GetDocument_AncestorsContainOnlyReadableTitles(string grantBoardId, string expectedIds)
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedBreadcrumbDocumentAsync(fixture);
        fixture.ShareGrantRepository.AddGrant(new NotesShareGrantContext(
            7001, "default", grantBoardId, 7002, NotesSharingRole.Viewer));

        var response = await GetBreadcrumbDocumentAsync(fixture.Client, "project");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        var ancestors = json.RootElement.GetProperty("scope").GetProperty("readableAncestors");
        Assert.Equal(expectedIds.Split(',', StringSplitOptions.RemoveEmptyEntries),
            ancestors.EnumerateArray().Select(board => board.GetProperty("boardId").GetString()).ToArray());
        Assert.Equal(grantBoardId == "company" ? new[] { "Company", "Department" } : [],
            ancestors.EnumerateArray().Select(board => board.GetProperty("boardTitle").GetString()).ToArray());
        Assert.Equal("project", json.RootElement.GetProperty("document").GetProperty("rootBoard").GetProperty("id").GetString());
        Assert.DoesNotContain("Hidden owner Home", body);
        Assert.DoesNotContain("ancestor-only content", body);
        Assert.DoesNotContain("private sibling content", body);
    }

    [Fact]
    public async Task PutDocument_AncestorMetadataPreservesScopedBodiesAndMixedRoles()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedBreadcrumbDocumentAsync(fixture);
        fixture.ShareGrantRepository.AddGrant(new NotesShareGrantContext(
            7001, "default", "company", 7002, NotesSharingRole.Viewer));
        fixture.ShareGrantRepository.AddGrant(new NotesShareGrantContext(
            7001, "default", "project", 7002, NotesSharingRole.Editor));

        var parentResponse = await GetBreadcrumbDocumentAsync(fixture.Client, "company");
        using var parent = JsonDocument.Parse(await parentResponse.Content.ReadAsStringAsync());
        Assert.False(parent.RootElement.GetProperty("access").GetProperty("canEdit").GetBoolean());
        var childResponse = await GetBreadcrumbDocumentAsync(fixture.Client, "project");
        using var child = JsonDocument.Parse(await childResponse.Content.ReadAsStringAsync());
        Assert.True(child.RootElement.GetProperty("access").GetProperty("canEdit").GetBoolean());
        var body = JsonSerializer.Serialize(new
        {
            workspaceId = "default", ownerUserId = 7001, scopeRootBoardId = "project", baseVersion = 1,
            document = child.RootElement.GetProperty("document")
        });
        var save = await SendPutDocumentAsync(fixture.Client, CreateSessionToken(7002), body);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        using var saved = JsonDocument.Parse(await save.Content.ReadAsStringAsync());
        AssertBreadcrumbScope(saved.RootElement);

        var conflict = await SendPutDocumentAsync(fixture.Client, CreateSessionToken(7002), body);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var rejected = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync());
        AssertBreadcrumbScope(rejected.RootElement.GetProperty("current"));
    }

    private static void AssertBreadcrumbScope(JsonElement envelope)
    {
        Assert.Equal("project", envelope.GetProperty("document").GetProperty("rootBoard").GetProperty("id").GetString());
        Assert.Equal(new[] { "Company", "Department" },
            envelope.GetProperty("scope").GetProperty("readableAncestors").EnumerateArray()
                .Select(board => board.GetProperty("boardTitle").GetString()).ToArray());
        Assert.DoesNotContain("ancestor-only content", envelope.GetProperty("document").GetRawText());
    }

    private static async Task<HttpResponseMessage> GetBreadcrumbDocumentAsync(HttpClient client, string boardId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/v1/notes/document?workspaceId=default&ownerUserId=7001&boardId={boardId}");
        request.Headers.Add("Cookie", $"{SessionCookieName}={CreateSessionToken(7002)}");
        return await client.SendAsync(request);
    }

    private static async Task SeedBreadcrumbDocumentAsync(TestFixture fixture)
    {
        var response = await SendPutDocumentAsync(fixture.Client, CreateSessionToken(7001),
            """
            {
              "workspaceId": "default", "baseVersion": 0,
              "document": {
                "version": 1,
                "rootBoard": {
                  "id": "home", "title": "Hidden owner Home", "connections": [],
                  "items": [
                    { "id": "company-group", "type": "group", "board": {
                      "id": "company", "title": "Company", "connections": [],
                      "items": [
                        { "id": "parent-note", "type": "note", "htmlContent": "ancestor-only content" },
                        { "id": "department-group", "type": "group", "board": {
                          "id": "department", "title": "Department", "connections": [],
                          "items": [{ "id": "project-group", "type": "group", "board": {
                            "id": "project", "title": "Project", "connections": [],
                            "items": [{ "id": "project-note", "type": "note", "htmlContent": "project content" }]
                          }}]
                        }}
                      ]
                    }},
                    { "id": "private-note", "type": "note", "htmlContent": "private sibling content" }
                  ]
                },
                "boardPathIds": ["home"], "selectedItemIds": []
              }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
