using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesDocumentApiTests
{
    private const string SessionSecret = "test-session-secret-that-is-at-least-32-characters";
    private const string SessionCookieName = "darketomaly_session";

    [Fact]
    public async Task GetDocument_WithoutSessionCookie_ReturnsUnauthorized()
    {
        await using var fixture = await CreateFixtureAsync();

        var response = await fixture.Client.GetAsync("/v1/notes/document");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetDocument_WithAuthenticatedSessionAndNoStoredDocument_ReturnsEmptyEnvelope()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 9001);

        var getRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/document");
        getRequest.Headers.Add("Cookie", $"{SessionCookieName}={token}");

        var response = await fixture.Client.SendAsync(getRequest);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("default", json.RootElement.GetProperty("workspaceId").GetString());
        Assert.Equal(0, json.RootElement.GetProperty("version").GetInt64());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("updatedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("document").ValueKind);
    }

    [Fact]
    public async Task PutDocument_FirstSaveAndReadBack_Succeeds()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 1001);

        var saveResponse = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": { "version": 1, "title": "first-save" }
            }
            """);

        Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);
        using (var saveJson = JsonDocument.Parse(await saveResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(1, saveJson.RootElement.GetProperty("version").GetInt64());
            Assert.Equal("default", saveJson.RootElement.GetProperty("workspaceId").GetString());
            Assert.Equal("first-save", saveJson.RootElement.GetProperty("document").GetProperty("title").GetString());
        }

        var getRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/document?workspaceId=default");
        getRequest.Headers.Add("Cookie", $"{SessionCookieName}={token}");
        var getResponse = await fixture.Client.SendAsync(getRequest);

        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        using var getJson = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        Assert.Equal(1, getJson.RootElement.GetProperty("version").GetInt64());
        Assert.Equal("first-save", getJson.RootElement.GetProperty("document").GetProperty("title").GetString());
    }

    [Fact]
    public async Task PutDocument_WithoutWorkspaceId_UsesDefaultWorkspace()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 4444);

        var saveResponse = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "baseVersion": 0,
              "document": { "version": 1, "title": "implicit-default" }
            }
            """);

        Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);
        using (var saveJson = JsonDocument.Parse(await saveResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal("default", saveJson.RootElement.GetProperty("workspaceId").GetString());
            Assert.Equal("implicit-default", saveJson.RootElement.GetProperty("document").GetProperty("title").GetString());
        }

        var getRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/document");
        getRequest.Headers.Add("Cookie", $"{SessionCookieName}={token}");
        var getResponse = await fixture.Client.SendAsync(getRequest);

        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        using var getJson = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        Assert.Equal("default", getJson.RootElement.GetProperty("workspaceId").GetString());
        Assert.Equal("implicit-default", getJson.RootElement.GetProperty("document").GetProperty("title").GetString());
    }

    [Fact]
    public async Task Documents_AreIsolatedPerUserWithinSameWorkspace()
    {
        await using var fixture = await CreateFixtureAsync();
        var userOneToken = CreateSessionToken(userId: 5101);
        var userTwoToken = CreateSessionToken(userId: 5102);

        var userOneSave = await SendPutDocumentAsync(
            fixture.Client,
            userOneToken,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": { "version": 1, "title": "user-one-doc" }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, userOneSave.StatusCode);

        var userTwoGetRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/document?workspaceId=default");
        userTwoGetRequest.Headers.Add("Cookie", $"{SessionCookieName}={userTwoToken}");
        var userTwoGetResponse = await fixture.Client.SendAsync(userTwoGetRequest);

        Assert.Equal(HttpStatusCode.OK, userTwoGetResponse.StatusCode);
        using (var userTwoGetJson = JsonDocument.Parse(await userTwoGetResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, userTwoGetJson.RootElement.GetProperty("version").GetInt64());
            Assert.Equal(JsonValueKind.Null, userTwoGetJson.RootElement.GetProperty("document").ValueKind);
        }

        var userTwoSave = await SendPutDocumentAsync(
            fixture.Client,
            userTwoToken,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": { "version": 1, "title": "user-two-doc" }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, userTwoSave.StatusCode);

        var userOneGetRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/document?workspaceId=default");
        userOneGetRequest.Headers.Add("Cookie", $"{SessionCookieName}={userOneToken}");
        var userOneGetResponse = await fixture.Client.SendAsync(userOneGetRequest);

        Assert.Equal(HttpStatusCode.OK, userOneGetResponse.StatusCode);
        using var userOneGetJson = JsonDocument.Parse(await userOneGetResponse.Content.ReadAsStringAsync());
        Assert.Equal(1, userOneGetJson.RootElement.GetProperty("version").GetInt64());
        Assert.Equal("user-one-doc", userOneGetJson.RootElement.GetProperty("document").GetProperty("title").GetString());
    }

    [Fact]
    public async Task Documents_AreIsolatedPerWorkspaceForSameUser()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 6101);

        var rootWorkspaceSave = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": { "version": 1, "title": "root-workspace" }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, rootWorkspaceSave.StatusCode);

        var companyWorkspaceSave = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "company",
              "baseVersion": 0,
              "document": { "version": 1, "title": "company-workspace" }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, companyWorkspaceSave.StatusCode);

        var rootGetRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/document?workspaceId=default");
        rootGetRequest.Headers.Add("Cookie", $"{SessionCookieName}={token}");
        var rootGetResponse = await fixture.Client.SendAsync(rootGetRequest);

        var companyGetRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/document?workspaceId=company");
        companyGetRequest.Headers.Add("Cookie", $"{SessionCookieName}={token}");
        var companyGetResponse = await fixture.Client.SendAsync(companyGetRequest);

        Assert.Equal(HttpStatusCode.OK, rootGetResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, companyGetResponse.StatusCode);

        using var rootGetJson = JsonDocument.Parse(await rootGetResponse.Content.ReadAsStringAsync());
        using var companyGetJson = JsonDocument.Parse(await companyGetResponse.Content.ReadAsStringAsync());
        Assert.Equal("root-workspace", rootGetJson.RootElement.GetProperty("document").GetProperty("title").GetString());
        Assert.Equal("company-workspace", companyGetJson.RootElement.GetProperty("document").GetProperty("title").GetString());
    }

    [Fact]
    public async Task GetDocument_WithSharedScope_ReturnsOnlyScopedSubtree()
    {
        await using var fixture = await CreateFixtureAsync();
        var ownerToken = CreateSessionToken(userId: 7001);
        var collaboratorToken = CreateSessionToken(userId: 7002);

        var ownerSave = await SendPutDocumentAsync(
            fixture.Client,
            ownerToken,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": {
                "version": 1,
                "rootBoard": {
                  "id": "home",
                  "items": [
                    {
                      "id": "group-company",
                      "type": "group",
                      "board": {
                        "id": "company",
                        "items": [
                          { "id": "note-company", "type": "note", "htmlContent": "company-private" }
                        ],
                        "connections": []
                      }
                    },
                    {
                      "id": "group-personal",
                      "type": "group",
                      "board": {
                        "id": "personal",
                        "items": [
                          { "id": "note-personal", "type": "note", "htmlContent": "personal-private" }
                        ],
                        "connections": []
                      }
                    }
                  ],
                  "connections": []
                },
                "boardPathIds": ["home"],
                "selectedItemIds": [],
                "metadata": { "ownerId": "7001", "workspaceId": "default", "updatedAt": "2026-01-01T00:00:00.000Z" }
              }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, ownerSave.StatusCode);

        fixture.ShareGrantRepository.AddGrant(new NotesShareGrantContext(
            OwnerUserId: 7001,
            WorkspaceId: "default",
            ScopeRootBoardId: "company",
            PrincipalUserId: 7002,
            Role: NotesSharingRole.Viewer,
            InvitationStatus: NotesInvitationStatus.Accepted));

        var getRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "/v1/notes/document?workspaceId=default&ownerUserId=7001&boardId=company");
        getRequest.Headers.Add("Cookie", $"{SessionCookieName}={collaboratorToken}");
        var getResponse = await fixture.Client.SendAsync(getRequest);

        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var payload = await getResponse.Content.ReadAsStringAsync();
        using var getJson = JsonDocument.Parse(payload);
        Assert.Equal("company", getJson.RootElement.GetProperty("document").GetProperty("rootBoard").GetProperty("id").GetString());
        Assert.Equal("company", getJson.RootElement.GetProperty("scope").GetProperty("boardId").GetString());
        Assert.Equal("viewer", getJson.RootElement.GetProperty("access").GetProperty("effectiveRole").GetString());
        Assert.DoesNotContain("personal-private", payload);
    }

    [Fact]
    public async Task GetDocument_WithoutGrantToRequestedScope_ReturnsForbidden()
    {
        await using var fixture = await CreateFixtureAsync();
        var ownerToken = CreateSessionToken(userId: 7101);
        var collaboratorToken = CreateSessionToken(userId: 7102);

        var ownerSave = await SendPutDocumentAsync(
            fixture.Client,
            ownerToken,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": {
                "version": 1,
                "rootBoard": { "id": "home", "items": [], "connections": [] },
                "boardPathIds": ["home"],
                "selectedItemIds": [],
                "metadata": { "ownerId": "7101", "workspaceId": "default", "updatedAt": "2026-01-01T00:00:00.000Z" }
              }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, ownerSave.StatusCode);

        var getRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "/v1/notes/document?workspaceId=default&ownerUserId=7101&boardId=home");
        getRequest.Headers.Add("Cookie", $"{SessionCookieName}={collaboratorToken}");
        var getResponse = await fixture.Client.SendAsync(getRequest);

        Assert.Equal(HttpStatusCode.Forbidden, getResponse.StatusCode);
    }

    [Fact]
    public async Task PutDocument_WithScopedEditorGrant_OnlyMutatesAuthorizedSubtree()
    {
        await using var fixture = await CreateFixtureAsync();
        var ownerToken = CreateSessionToken(userId: 7201);
        var collaboratorToken = CreateSessionToken(userId: 7202);

        var ownerSave = await SendPutDocumentAsync(
            fixture.Client,
            ownerToken,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": {
                "version": 1,
                "rootBoard": {
                  "id": "home",
                  "items": [
                    {
                      "id": "group-company",
                      "type": "group",
                      "board": {
                        "id": "company",
                        "items": [
                          { "id": "note-company", "type": "note", "htmlContent": "company-v1" }
                        ],
                        "connections": []
                      }
                    },
                    {
                      "id": "group-personal",
                      "type": "group",
                      "board": {
                        "id": "personal",
                        "items": [
                          { "id": "note-personal", "type": "note", "htmlContent": "personal-v1" }
                        ],
                        "connections": []
                      }
                    }
                  ],
                  "connections": []
                },
                "boardPathIds": ["home"],
                "selectedItemIds": [],
                "metadata": { "ownerId": "7201", "workspaceId": "default", "updatedAt": "2026-01-01T00:00:00.000Z" }
              }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, ownerSave.StatusCode);

        fixture.ShareGrantRepository.AddGrant(new NotesShareGrantContext(
            OwnerUserId: 7201,
            WorkspaceId: "default",
            ScopeRootBoardId: "company",
            PrincipalUserId: 7202,
            Role: NotesSharingRole.Editor,
            InvitationStatus: NotesInvitationStatus.Accepted));

        var collaboratorWrite = await SendPutDocumentAsync(
            fixture.Client,
            collaboratorToken,
            """
            {
              "workspaceId": "default",
              "ownerUserId": 7201,
              "scopeRootBoardId": "company",
              "baseVersion": 1,
              "document": {
                "version": 1,
                "rootBoard": {
                  "id": "company",
                  "items": [
                    { "id": "note-company", "type": "note", "htmlContent": "company-v2" }
                  ],
                  "connections": []
                },
                "boardPathIds": ["company"],
                "selectedItemIds": [],
                "metadata": { "ownerId": "7201", "workspaceId": "default", "updatedAt": "2026-01-01T00:00:01.000Z" }
              }
            }
            """);

        Assert.Equal(HttpStatusCode.OK, collaboratorWrite.StatusCode);
        using (var writeJson = JsonDocument.Parse(await collaboratorWrite.Content.ReadAsStringAsync()))
        {
            Assert.Equal("company", writeJson.RootElement.GetProperty("document").GetProperty("rootBoard").GetProperty("id").GetString());
            Assert.Equal("editor", writeJson.RootElement.GetProperty("access").GetProperty("effectiveRole").GetString());
        }

        var ownerGetRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/document?workspaceId=default");
        ownerGetRequest.Headers.Add("Cookie", $"{SessionCookieName}={ownerToken}");
        var ownerGetResponse = await fixture.Client.SendAsync(ownerGetRequest);

        Assert.Equal(HttpStatusCode.OK, ownerGetResponse.StatusCode);
        var ownerPayload = await ownerGetResponse.Content.ReadAsStringAsync();
        Assert.Contains("company-v2", ownerPayload);
        Assert.Contains("personal-v1", ownerPayload);
    }

    [Fact]
    public async Task PutDocument_OutsideGrantedScope_ReturnsForbidden()
    {
        await using var fixture = await CreateFixtureAsync();
        var ownerToken = CreateSessionToken(userId: 7301);
        var collaboratorToken = CreateSessionToken(userId: 7302);

        var ownerSave = await SendPutDocumentAsync(
            fixture.Client,
            ownerToken,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": {
                "version": 1,
                "rootBoard": {
                  "id": "home",
                  "items": [
                    {
                      "id": "group-company",
                      "type": "group",
                      "board": { "id": "company", "items": [], "connections": [] }
                    }
                  ],
                  "connections": []
                },
                "boardPathIds": ["home"],
                "selectedItemIds": [],
                "metadata": { "ownerId": "7301", "workspaceId": "default", "updatedAt": "2026-01-01T00:00:00.000Z" }
              }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, ownerSave.StatusCode);

        var collaboratorWrite = await SendPutDocumentAsync(
            fixture.Client,
            collaboratorToken,
            """
            {
              "workspaceId": "default",
              "ownerUserId": 7301,
              "scopeRootBoardId": "company",
              "baseVersion": 1,
              "document": {
                "version": 1,
                "rootBoard": { "id": "company", "items": [], "connections": [] },
                "boardPathIds": ["company"],
                "selectedItemIds": [],
                "metadata": { "ownerId": "7301", "workspaceId": "default", "updatedAt": "2026-01-01T00:00:01.000Z" }
              }
            }
            """);

        Assert.Equal(HttpStatusCode.Forbidden, collaboratorWrite.StatusCode);
    }

    [Fact]
    public async Task PutDocument_WithStaleBaseVersion_ReturnsConflictWithCurrentSnapshot()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 2002);

        var firstSave = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": { "version": 1, "title": "v1" }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, firstSave.StatusCode);

        var secondSave = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "default",
              "baseVersion": 1,
              "document": { "version": 1, "title": "v2" }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, secondSave.StatusCode);

        var staleSave = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "default",
              "baseVersion": 1,
              "document": { "version": 1, "title": "stale-write" }
            }
            """);

        Assert.Equal(HttpStatusCode.Conflict, staleSave.StatusCode);
        using var json = JsonDocument.Parse(await staleSave.Content.ReadAsStringAsync());
        Assert.Equal("version_conflict", json.RootElement.GetProperty("error").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("current").GetProperty("version").GetInt64());
        Assert.Equal("v2", json.RootElement.GetProperty("current").GetProperty("document").GetProperty("title").GetString());
    }

    [Fact]
    public async Task PutDocument_WithMalformedPayload_ReturnsBadRequest()
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(userId: 3003);

        var response = await SendPutDocumentAsync(
            fixture.Client,
            token,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": "invalid"
            }
            """);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_document", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task GetRealtimeSession_AsOwnerWithoutBoardId_ResolvesRootScope()
    {
        await using var fixture = await CreateFixtureAsync();
        var ownerToken = CreateSessionToken(userId: 8101);

        var ownerSave = await SendPutDocumentAsync(
            fixture.Client,
            ownerToken,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": {
                "version": 1,
                "rootBoard": {
                  "id": "home",
                  "items": [
                    {
                      "id": "group-company",
                      "type": "group",
                      "board": { "id": "company", "items": [], "connections": [] }
                    }
                  ],
                  "connections": []
                },
                "boardPathIds": ["home"],
                "selectedItemIds": [],
                "metadata": { "ownerId": "8101", "workspaceId": "default", "updatedAt": "2026-01-01T00:00:00.000Z" }
              }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, ownerSave.StatusCode);

        var request = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/realtime/session?workspaceId=default");
        request.Headers.Add("Cookie", $"{SessionCookieName}={ownerToken}");
        var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("home", json.RootElement.GetProperty("scope").GetProperty("boardId").GetString());
        Assert.Equal("editor", json.RootElement.GetProperty("access").GetProperty("effectiveRole").GetString());
        Assert.True(json.RootElement.GetProperty("access").GetProperty("canEdit").GetBoolean());
        Assert.Equal("notes-realtime.v1", json.RootElement.GetProperty("realtime").GetProperty("protocolVersion").GetString());
        Assert.True(json.RootElement.GetProperty("realtime").GetProperty("capabilities").GetProperty("cursorPresence").GetBoolean());
        Assert.False(json.RootElement.GetProperty("realtime").GetProperty("capabilities").GetProperty("realtimeDocumentOps").GetBoolean());
    }

    [Fact]
    public async Task GetRealtimeSession_WithoutInitializedDocument_ReturnsConflict()
    {
        await using var fixture = await CreateFixtureAsync();
        var ownerToken = CreateSessionToken(userId: 8150);

        var request = new HttpRequestMessage(HttpMethod.Get, "/v1/notes/realtime/session?workspaceId=default");
        request.Headers.Add("Cookie", $"{SessionCookieName}={ownerToken}");
        var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("document_not_initialized", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task GetRealtimeSession_WithSharedViewerScope_ReturnsReadOnlyScopedSession()
    {
        await using var fixture = await CreateFixtureAsync();
        var ownerToken = CreateSessionToken(userId: 8201);
        var collaboratorToken = CreateSessionToken(userId: 8202);

        var ownerSave = await SendPutDocumentAsync(
            fixture.Client,
            ownerToken,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": {
                "version": 1,
                "rootBoard": {
                  "id": "home",
                  "items": [
                    {
                      "id": "group-company",
                      "type": "group",
                      "board": { "id": "company", "items": [], "connections": [] }
                    }
                  ],
                  "connections": []
                },
                "boardPathIds": ["home"],
                "selectedItemIds": [],
                "metadata": { "ownerId": "8201", "workspaceId": "default", "updatedAt": "2026-01-01T00:00:00.000Z" }
              }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, ownerSave.StatusCode);

        fixture.ShareGrantRepository.AddGrant(new NotesShareGrantContext(
            OwnerUserId: 8201,
            WorkspaceId: "default",
            ScopeRootBoardId: "company",
            PrincipalUserId: 8202,
            Role: NotesSharingRole.Viewer,
            InvitationStatus: NotesInvitationStatus.Accepted));

        var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/v1/notes/realtime/session?workspaceId=default&ownerUserId=8201&boardId=company");
        request.Headers.Add("Cookie", $"{SessionCookieName}={collaboratorToken}");
        var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("company", json.RootElement.GetProperty("scope").GetProperty("boardId").GetString());
        Assert.Equal("viewer", json.RootElement.GetProperty("access").GetProperty("effectiveRole").GetString());
        Assert.False(json.RootElement.GetProperty("access").GetProperty("canEdit").GetBoolean());
        Assert.Equal((long)8202, json.RootElement.GetProperty("realtime").GetProperty("actorUserId").GetInt64());
    }

    [Fact]
    public async Task GetRealtimeSession_SharingRequestWithoutBoardScope_ReturnsBadRequest()
    {
        await using var fixture = await CreateFixtureAsync();
        var ownerToken = CreateSessionToken(userId: 8301);
        var collaboratorToken = CreateSessionToken(userId: 8302);

        var ownerSave = await SendPutDocumentAsync(
            fixture.Client,
            ownerToken,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": {
                "version": 1,
                "rootBoard": { "id": "home", "items": [], "connections": [] },
                "boardPathIds": ["home"],
                "selectedItemIds": [],
                "metadata": { "ownerId": "8301", "workspaceId": "default", "updatedAt": "2026-01-01T00:00:00.000Z" }
              }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, ownerSave.StatusCode);

        var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/v1/notes/realtime/session?workspaceId=default&ownerUserId=8301");
        request.Headers.Add("Cookie", $"{SessionCookieName}={collaboratorToken}");
        var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_board_id", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task GetRealtimeSession_WithoutScopeGrant_ReturnsForbidden()
    {
        await using var fixture = await CreateFixtureAsync();
        var ownerToken = CreateSessionToken(userId: 8401);
        var collaboratorToken = CreateSessionToken(userId: 8402);

        var ownerSave = await SendPutDocumentAsync(
            fixture.Client,
            ownerToken,
            """
            {
              "workspaceId": "default",
              "baseVersion": 0,
              "document": {
                "version": 1,
                "rootBoard": { "id": "home", "items": [], "connections": [] },
                "boardPathIds": ["home"],
                "selectedItemIds": [],
                "metadata": { "ownerId": "8401", "workspaceId": "default", "updatedAt": "2026-01-01T00:00:00.000Z" }
              }
            }
            """);
        Assert.Equal(HttpStatusCode.OK, ownerSave.StatusCode);

        var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/v1/notes/realtime/session?workspaceId=default&ownerUserId=8401&boardId=home");
        request.Headers.Add("Cookie", $"{SessionCookieName}={collaboratorToken}");
        var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task CorsPreflight_ForAllowedOrigin_ReturnsCredentialedCorsHeaders()
    {
        await using var fixture = await CreateFixtureAsync();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/v1/notes/document");
        request.Headers.Add("Origin", "https://notes.darketomaly.com");
        request.Headers.Add("Access-Control-Request-Method", "PUT");

        var response = await fixture.Client.SendAsync(request);

        Assert.True(response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.OK);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var origins));
        Assert.Equal("https://notes.darketomaly.com", origins.Single());
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Credentials", out var credentials));
        Assert.Equal("true", credentials.Single());
    }

    private static async Task<HttpResponseMessage> SendPutDocumentAsync(
        HttpClient client,
        string sessionToken,
        string bodyJson)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/v1/notes/document");
        request.Headers.Add("Cookie", $"{SessionCookieName}={sessionToken}");
        request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task<TestFixture> CreateFixtureAsync(INotesDocumentRepository? repository = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var inMemoryNotesRepository = new InMemoryNotesDocumentRepository();
        var inMemoryShareGrantRepository = new InMemoryNotesShareGrantRepository();
        builder.Services.AddCors(options =>
        {
            options.AddPolicy(NotesDocumentApi.NotesCorsPolicyName, policy =>
            {
                policy.WithOrigins(NotesDocumentApi.AllowedOrigins)
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .WithExposedHeaders("Retry-After")
                    .AllowCredentials();
            });
        });
        builder.Services.AddSingleton<ISessionCookieAuthenticator>(
            new SessionCookieAuthenticator(new SessionCookieAuthOptions(SessionCookieName, SessionSecret)));
        builder.Services.AddSingleton<INotesDocumentRepository>(repository ?? inMemoryNotesRepository);
        builder.Services.AddSingleton<INotesDocumentService, NotesDocumentService>();
        builder.Services.AddSingleton<INotesShareGrantRepository>(inMemoryShareGrantRepository);
        builder.Services.AddSingleton<INotesAuthorizationResolver, NotesAuthorizationResolver>();

        var app = builder.Build();
        app.UseCors();
        NotesDocumentApi.Configure(app);
        NotesRealtimeSessionApi.Configure(app);
        await app.StartAsync();

        return new TestFixture(app, app.GetTestClient(), inMemoryShareGrantRepository);
    }

    private static string CreateSessionToken(long userId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payloadJson = JsonSerializer.Serialize(new
        {
            iat = now,
            exp = now + 3600,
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

    private sealed class TestFixture : IAsyncDisposable
    {
        public TestFixture(
            WebApplication app,
            HttpClient client,
            InMemoryNotesShareGrantRepository shareGrantRepository)
        {
            App = app;
            Client = client;
            ShareGrantRepository = shareGrantRepository;
        }

        public WebApplication App { get; }
        public HttpClient Client { get; }
        public InMemoryNotesShareGrantRepository ShareGrantRepository { get; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private sealed class InMemoryNotesDocumentRepository : INotesDocumentRepository
    {
        private readonly object _lock = new();
        private readonly Dictionary<(long UserId, string WorkspaceId), NotesDocumentSnapshot> _documents = new();

        public Task<NotesDocumentSnapshot?> GetAsync(
            long userId,
            string workspaceId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                _documents.TryGetValue((userId, workspaceId), out var snapshot);
                return Task.FromResult(snapshot);
            }
        }

        public Task<NotesDocumentSnapshot?> InsertInitialAsync(
            long userId,
            string workspaceId,
            string documentJson,
            CancellationToken cancellationToken,
            NotesDocumentSaveIdentity? saveIdentity = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var key = (userId, workspaceId);
                if (_documents.ContainsKey(key))
                {
                    return Task.FromResult<NotesDocumentSnapshot?>(null);
                }

                var snapshot = new NotesDocumentSnapshot(
                    workspaceId,
                    Version: 1,
                    DocumentJson: documentJson,
                    UpdatedAt: DateTimeOffset.UtcNow,
                    SaveIdentity: saveIdentity);
                _documents[key] = snapshot;
                return Task.FromResult<NotesDocumentSnapshot?>(snapshot);
            }
        }

        public Task<NotesDocumentSnapshot?> UpdateIfVersionMatchesAsync(
            long userId,
            string workspaceId,
            long expectedVersion,
            string documentJson,
            CancellationToken cancellationToken,
            NotesDocumentSaveIdentity? saveIdentity = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var key = (userId, workspaceId);
                if (!_documents.TryGetValue(key, out var existing) || existing.Version != expectedVersion)
                {
                    return Task.FromResult<NotesDocumentSnapshot?>(null);
                }

                var updated = existing with
                {
                    Version = existing.Version + 1,
                    DocumentJson = documentJson,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    SaveIdentity = saveIdentity
                };
                _documents[key] = updated;
                return Task.FromResult<NotesDocumentSnapshot?>(updated);
            }
        }
    }

    private sealed class InMemoryNotesShareGrantRepository : INotesShareGrantRepository
    {
        private readonly object _lock = new();
        private readonly List<NotesShareGrantContext> _grants = [];
        private readonly List<NotesShareGrantRecord> _grantRecords = [];
        private long _nextGrantId = 1;

        public Task<IReadOnlyList<NotesShareGrantContext>> ListForPrincipalAsync(
            long ownerUserId,
            string workspaceId,
            long principalUserId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var matching = _grants
                    .Where(grant =>
                        grant.OwnerUserId == ownerUserId &&
                        string.Equals(grant.WorkspaceId, workspaceId, StringComparison.Ordinal) &&
                        grant.PrincipalUserId == principalUserId)
                    .Concat(_grantRecords
                        .Where(grant =>
                            grant.OwnerUserId == ownerUserId &&
                            string.Equals(grant.WorkspaceId, workspaceId, StringComparison.Ordinal) &&
                            grant.PrincipalUserId == principalUserId &&
                            grant.RevokedAt is null)
                        .Select(grant => new NotesShareGrantContext(
                            OwnerUserId: grant.OwnerUserId,
                            WorkspaceId: grant.WorkspaceId,
                            ScopeRootBoardId: grant.ScopeRootBoardId,
                            PrincipalUserId: grant.PrincipalUserId,
                            Role: grant.Role,
                            RevokedAt: grant.RevokedAt,
                            InvitationStatus: NotesInvitationStatus.Accepted)))
                    .ToArray();
                return Task.FromResult<IReadOnlyList<NotesShareGrantContext>>(matching);
            }
        }

        public Task<NotesShareGrantUpsertResult> UpsertActiveGrantAsync(
            UpsertNotesShareGrantRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var existingIndex = _grantRecords.FindIndex(grant =>
                    grant.OwnerUserId == request.OwnerUserId &&
                    string.Equals(grant.WorkspaceId, request.WorkspaceId, StringComparison.Ordinal) &&
                    string.Equals(grant.ScopeRootBoardId, request.ScopeRootBoardId, StringComparison.Ordinal) &&
                    grant.PrincipalUserId == request.PrincipalUserId &&
                    grant.RevokedAt is null);

                var now = DateTimeOffset.UtcNow;
                if (existingIndex >= 0)
                {
                    var existing = _grantRecords[existingIndex];
                    var updated = existing with
                    {
                        PrincipalLogin = request.PrincipalLogin,
                        PrincipalAvatarUrl = request.PrincipalAvatarUrl,
                        Role = request.Role,
                        SourceInvitationId = request.SourceInvitationId ?? existing.SourceInvitationId,
                        GrantedByUserId = request.GrantedByUserId,
                        UpdatedAt = now,
                        RevokedAt = null,
                        RevokedByUserId = null
                    };
                    _grantRecords[existingIndex] = updated;
                    return Task.FromResult(new NotesShareGrantUpsertResult(updated, false));
                }

                var created = new NotesShareGrantRecord(
                    GrantId: _nextGrantId++,
                    OwnerUserId: request.OwnerUserId,
                    WorkspaceId: request.WorkspaceId,
                    ScopeRootBoardId: request.ScopeRootBoardId,
                    PrincipalUserId: request.PrincipalUserId,
                    PrincipalLogin: request.PrincipalLogin,
                    PrincipalAvatarUrl: request.PrincipalAvatarUrl,
                    Role: request.Role,
                    SourceInvitationId: request.SourceInvitationId,
                    GrantedByUserId: request.GrantedByUserId,
                    CreatedAt: now,
                    UpdatedAt: now,
                    RevokedAt: null,
                    RevokedByUserId: null);
                _grantRecords.Add(created);
                return Task.FromResult(new NotesShareGrantUpsertResult(created, true));
            }
        }

        public Task<IReadOnlyList<NotesShareGrantRecord>> ListActiveForScopeAsync(
            long ownerUserId,
            string workspaceId,
            string scopeRootBoardId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var matching = _grantRecords
                    .Where(grant =>
                        grant.OwnerUserId == ownerUserId &&
                        string.Equals(grant.WorkspaceId, workspaceId, StringComparison.Ordinal) &&
                        string.Equals(grant.ScopeRootBoardId, scopeRootBoardId, StringComparison.Ordinal) &&
                        grant.RevokedAt is null)
                    .OrderBy(grant => grant.PrincipalLogin, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(grant => grant.PrincipalUserId)
                    .ToArray();
                return Task.FromResult<IReadOnlyList<NotesShareGrantRecord>>(matching);
            }
        }

        public Task<NotesShareGrantRecord?> RevokeActiveGrantAsync(
            long ownerUserId,
            string workspaceId,
            long grantId,
            long revokedByUserId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var index = _grantRecords.FindIndex(grant =>
                    grant.GrantId == grantId &&
                    grant.OwnerUserId == ownerUserId &&
                    string.Equals(grant.WorkspaceId, workspaceId, StringComparison.Ordinal) &&
                    grant.RevokedAt is null);
                if (index < 0)
                {
                    return Task.FromResult<NotesShareGrantRecord?>(null);
                }

                var now = DateTimeOffset.UtcNow;
                var revoked = _grantRecords[index] with
                {
                    RevokedAt = now,
                    RevokedByUserId = revokedByUserId,
                    UpdatedAt = now
                };
                _grantRecords[index] = revoked;
                return Task.FromResult<NotesShareGrantRecord?>(revoked);
            }
        }

        public void AddGrant(NotesShareGrantContext grant)
        {
            lock (_lock)
            {
                _grants.Add(grant);
            }
        }

        public void RemoveGrants(long principalUserId)
        {
            lock (_lock)
            {
                _grants.RemoveAll(grant => grant.PrincipalUserId == principalUserId);
            }
        }
    }
}
