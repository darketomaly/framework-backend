using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesShareGrantsApiTests
{
    [LocalPostgresFact]
    public async Task PostgresCollaborators_EffectiveContractPrivacyAndGrantLifecycle()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await SeedSharingDatabaseAsync(database);
        await ExecuteSharingSqlAsync(database,
            """
            DELETE FROM notes_share_grants WHERE workspace_id = 'sharing-test';
            INSERT INTO notes_share_grants
                (id, owner_user_id, workspace_id, scope_root_board_id, principal_user_id,
                 principal_login, principal_avatar_url, role, updated_at)
            VALUES
                (60001, 98101, 'sharing-test', 'board-99', 98102, 'fixture-reader', NULL, 'viewer', '2026-01-04'),
                (60002, 98101, 'sharing-test', 'board-0', 98103, 'old-octocat', NULL, 'editor', '2026-01-01'),
                (60003, 98101, 'sharing-test', 'board-99', 98103, 'octocat', 'https://avatars.githubusercontent.com/u/98103', 'viewer', '2026-01-03'),
                (60004, 98101, 'sharing-test', 'board-49', 98103, 'older-octocat', NULL, 'viewer', '2026-01-02');
            SELECT setval(pg_get_serial_sequence('notes_share_grants', 'id'),
                GREATEST((SELECT max(id) FROM notes_share_grants),
                         nextval(pg_get_serial_sequence('notes_share_grants', 'id'))));
            """);
        await using var fixture = await CreateFixtureAsync(
            new PostgresNotesDocumentRepository(), new PostgresNotesShareGrantRepository(),
            new PostgresNotesCollaboratorRepository());
        var wireFixtures = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "notes-effective-collaborators.v1.json")))!;

        async Task<string> Get(long? actor, string suffix = "", HttpStatusCode status = HttpStatusCode.OK)
        {
            var query = new Dictionary<string, string?>
            {
                ["workspaceId"] = "sharing-test", ["ownerUserId"] = "98101",
                ["boardId"] = "board-99", ["view"] = "effective-v1"
            };
            foreach (var parameter in suffix.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = parameter.Split('=', 2);
                query[pair[0]] = pair[1];
            }
            using var request = new HttpRequestMessage(HttpMethod.Get,
                QueryHelpers.AddQueryString("/v1/notes/share/grants", query));
            if (actor is { } id)
                request.Headers.Add("Cookie", $"{SessionCookieName}={CreateSessionToken(id, "fixture-user")}");
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }
        async Task<ListNotesEffectiveCollaboratorsResponseDto> Effective(long actor = 98101) =>
            JsonSerializer.Deserialize<ListNotesEffectiveCollaboratorsResponseDto>(await Get(actor))!;

        Assert.True(JsonNode.DeepEquals(wireFixtures["owner"], JsonNode.Parse(await Get(98101))));
        Assert.True(JsonNode.DeepEquals(wireFixtures["reader"], JsonNode.Parse(await Get(98102))));
        foreach (var error in wireFixtures["errors"]!.AsArray())
        {
            var actor = error!["actorUserId"]?.GetValue<long>();
            var body = await Get(actor, error["querySuffix"]!.GetValue<string>(),
                (HttpStatusCode)error["statusCode"]!.GetValue<int>());
            Assert.True(JsonNode.DeepEquals(error["response"], JsonNode.Parse(body)));
            Assert.NotNull(JsonSerializer.Deserialize<NotesSharingErrorResponseDto>(body));
        }

        var grants = new PostgresNotesShareGrantRepository();
        await grants.UpsertActiveGrantAsync(new UpsertNotesShareGrantRequest(
            98101, "sharing-test", "board-0", 98103, "octocat",
            "https://avatars.githubusercontent.com/u/98103", "viewer", 98101), default);
        Assert.Equal("viewer", (await Effective()).Collaborators.Single(c => c.PrincipalUserId == 98103).EffectiveRole);
        await RevokeAsync(fixture.Client, 98101, 60003);
        var inheritedOnly = (await Effective()).Collaborators.Single(c => c.PrincipalUserId == 98103);
        Assert.All(inheritedOnly.Grants, grant => Assert.True(grant.IsInherited));
        Assert.Equal(new[] { "60002", "60004" }, inheritedOnly.Grants.Select(grant => grant.GrantId));

        fixture.UserLookup.AddUser(new NotesPublicUserSuggestion(
            98107, "new-collaborator", null, "https://github.com/new-collaborator"));
        using var invite = await SendAuthorizedJsonAsync(fixture.Client, CreateSessionToken(98101, "owner"),
            HttpMethod.Post, "/v1/notes/share/grants",
            """{"workspaceId":"sharing-test","scopeRootBoardId":"board-49","role":"editor","inviteeLogin":"new-collaborator"}""");
        Assert.Equal(HttpStatusCode.OK, invite.StatusCode);
        var invited = (await Effective()).Collaborators.Single(c => c.PrincipalUserId == 98107);
        Assert.Equal("editor", invited.EffectiveRole);
        var source = Assert.Single(invited.Grants);
        Assert.True(source.IsInherited);
        Assert.Equal("board-49", source.GrantingScope!.BoardId);
        await RevokeAsync(fixture.Client, 98101, long.Parse(source.GrantId!));
        Assert.DoesNotContain((await Effective()).Collaborators, c => c.PrincipalUserId == 98107);

        await ExecuteSharingSqlAsync(database,
            """
            INSERT INTO notes_share_invitations
                (id, owner_user_id, workspace_id, scope_root_board_id, role, status, inviter_user_id, invitee_user_id)
            VALUES
                (60001, 98101, 'sharing-test', 'board-0', 'editor', 'pending', 98101, 98201),
                (60002, 98101, 'sharing-test', 'board-0', 'editor', 'expired', 98101, 98202),
                (60003, 98101, 'sharing-test', 'board-0', 'editor', 'revoked', 98101, 98203),
                (60004, 98101, 'sharing-test', 'board-0', 'viewer', 'accepted', 98101, 98204);
            INSERT INTO notes_share_grants
                (owner_user_id, workspace_id, scope_root_board_id, principal_user_id, principal_login,
                 role, source_invitation_id, revoked_at)
            VALUES
                (98101, 'sharing-test', 'board-0', 98201, 'pending-user', 'editor', 60001, NULL),
                (98101, 'sharing-test', 'board-0', 98202, 'expired-user', 'editor', 60002, NULL),
                (98101, 'sharing-test', 'board-0', 98203, 'revoked-invite', 'editor', 60003, NULL),
                (98101, 'sharing-test', 'board-0', 98204, 'accepted-user', 'viewer', 60004, NULL),
                (98101, 'sharing-test', 'board-0', 98205, 'revoked-user', 'editor', NULL, NOW()),
                (98101, 'sharing-test', 'board-0', 98206, NULL, 'viewer', NULL, NULL),
                (98101, 'other-sharing-test', 'board-0', 98999, 'wrong-workspace', 'editor', NULL, NULL),
                (98109, 'sharing-test', 'board-99', 98999, 'wrong-owner', 'editor', NULL, NULL);
            """);
        foreach (var deniedActor in new long[] { 98201, 98202, 98203, 98205 })
            await Get(deniedActor, status: HttpStatusCode.Forbidden);
        await Get(98999, status: HttpStatusCode.Forbidden);
        var effective = await Effective(98204);
        Assert.DoesNotContain(effective.Collaborators, c => new long[] { 98201, 98202, 98203, 98205 }.Contains(c.PrincipalUserId));
        Assert.Null(effective.Collaborators.Single(c => c.PrincipalUserId == 98206).PrincipalLogin);
        Assert.All(effective.Collaborators.SelectMany(c => c.Grants), grant =>
        {
            Assert.False(grant.CanManage);
            Assert.Null(grant.GrantId);
            Assert.NotNull(grant.GrantingScope);
        });

        await grants.UpsertActiveGrantAsync(new UpsertNotesShareGrantRequest(
            98101, "sharing-test", "board-49", 98102, "fixture-reader", null, "viewer", 98101), default);
        await RevokeAsync(fixture.Client, 98101, 60001);
        var partial = (await Effective(98102)).Collaborators.Single(c => c.PrincipalUserId == 98103);
        Assert.Single(partial.Grants.Where(g => g.GrantingScope is null));
        Assert.Equal("board-49", partial.Grants.Single(g => g.GrantingScope is not null).GrantingScope!.BoardId);

        await MoveOrDeleteSharingBoardAsync(database, delete: false);
        await Get(98102, status: HttpStatusCode.Forbidden);
        Assert.DoesNotContain((await Effective()).Collaborators, c => c.PrincipalUserId == 98102);
        await MoveOrDeleteSharingBoardAsync(database, delete: true);
        await Get(98101, status: HttpStatusCode.BadRequest);

        await ExecuteSharingSqlAsync(database,
            """
            UPDATE notes_share_grants SET revoked_at = NOW()
            WHERE owner_user_id = 98101 AND workspace_id = 'sharing-test' AND revoked_at IS NULL;
            """);
        using var emptyRequest = new HttpRequestMessage(HttpMethod.Get,
            "/v1/notes/share/grants?workspaceId=sharing-test&boardId=board-1&view=effective-v1");
        emptyRequest.Headers.Add("Cookie", $"{SessionCookieName}={CreateSessionToken(98101, "owner")}");
        using var emptyResponse = await fixture.Client.SendAsync(emptyRequest);
        Assert.Equal(HttpStatusCode.OK, emptyResponse.StatusCode);
        var empty = await emptyResponse.Content.ReadFromJsonAsync<ListNotesEffectiveCollaboratorsResponseDto>();
        Assert.Empty(empty!.Collaborators);
        Assert.True(JsonNode.DeepEquals(wireFixtures["empty"],
            JsonSerializer.SerializeToNode(empty)));
    }

    private static async Task RevokeAsync(HttpClient client, long actor, long grantId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete,
            $"/v1/notes/share/grants/{grantId}?workspaceId=sharing-test");
        request.Headers.Add("Cookie", $"{SessionCookieName}={CreateSessionToken(actor, "fixture-user")}");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task MoveOrDeleteSharingBoardAsync(NpgsqlConnection database, bool delete)
    {
        await using var read = new NpgsqlCommand(
            "SELECT document::text FROM notes_documents WHERE user_id = 98101 AND workspace_id = 'sharing-test'", database);
        var document = JsonNode.Parse((string)(await read.ExecuteScalarAsync())!)!;
        JsonArray? source = null;
        JsonObject? destination = null;
        JsonNode? moved = null;
        void Find(JsonObject board)
        {
            if (board["id"]!.GetValue<string>() == "board-1") destination = board;
            foreach (var item in board["items"]!.AsArray().ToArray())
            {
                if (item?["type"]?.GetValue<string>() != "group") continue;
                var child = item["board"]!.AsObject();
                if (child["id"]!.GetValue<string>() == "board-99")
                {
                    moved = item;
                    source = board["items"]!.AsArray();
                }
                Find(child);
            }
        }
        Find(document["rootBoard"]!.AsObject());
        Assert.NotNull(source);
        Assert.NotNull(destination);
        source.Remove(moved);
        if (!delete) destination["items"]!.AsArray().Add(moved);
        await using var update = new NpgsqlCommand(
            """
            UPDATE notes_documents SET document = CAST(@document AS jsonb), updated_at = NOW()
            WHERE user_id = 98101 AND workspace_id = 'sharing-test'
            """, database);
        update.Parameters.AddWithValue("document", document.ToJsonString());
        await update.ExecuteNonQueryAsync();
    }
}
