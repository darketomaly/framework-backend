using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesShareGrantsApiTests
{
    [LocalPostgresFact]
    public async Task PostgresBoardListing_OwnershipInheritedRolesAndInvitationLifecycleAreIsolated()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await SeedSharingDatabaseAsync(database);
        var documents = new PostgresNotesDocumentRepository();
        Assert.NotNull(await documents.InsertInitialAsync(98420, "own-alpha",
            """{"rootBoard":{"id":"same-id","title":"My home","items":[{"type":"group","board":{"id":"own-child","title":"My child","items":[]}}]}}""", default));
        Assert.NotNull(await documents.InsertInitialAsync(98420, "own-beta",
            """{"rootBoard":{"id":"same-id","title":"Work home","items":[]}}""", default));
        Assert.NotNull(await documents.InsertInitialAsync(98421, "sharing-test",
            """{"rootBoard":{"id":"board-49","title":"Company","items":[]}}""", default));
        Assert.NotNull(await documents.InsertInitialAsync(98101, "boards-other-workspace",
            """{"rootBoard":{"id":"board-99","title":"Private other workspace","items":[]}}""", default));
        await ExecuteSharingSqlAsync(database,
            """
            INSERT INTO notes_share_grants
                (owner_user_id, workspace_id, scope_root_board_id, principal_user_id, role)
            VALUES
                (98101, 'sharing-test', 'board-49', 98420, 'viewer'),
                (98101, 'sharing-test', 'board-99', 98420, 'editor'),
                (98421, 'sharing-test', 'board-49', 98420, 'viewer'),
                (98101, 'sharing-test', 'board-97', 98422, 'viewer'),
                (98101, 'sharing-test', 'missing-board', 98420, 'editor');
            INSERT INTO notes_share_grants
                (owner_user_id, workspace_id, scope_root_board_id, principal_user_id, role, revoked_at)
            VALUES (98101, 'sharing-test', 'board-92', 98420, 'editor', NOW());
            WITH invitations AS (
                INSERT INTO notes_share_invitations
                    (owner_user_id, workspace_id, scope_root_board_id, role, status, inviter_user_id, invitee_user_id)
                VALUES
                    (98101, 'sharing-test', 'board-96', 'viewer', 'accepted', 98101, 98420),
                    (98101, 'sharing-test', 'board-95', 'editor', 'pending', 98101, 98420),
                    (98101, 'sharing-test', 'board-94', 'editor', 'expired', 98101, 98420),
                    (98101, 'sharing-test', 'board-93', 'editor', 'revoked', 98101, 98420)
                RETURNING id, scope_root_board_id, role
            )
            INSERT INTO notes_share_grants
                (owner_user_id, workspace_id, scope_root_board_id, principal_user_id, role, source_invitation_id)
            SELECT 98101, 'sharing-test', scope_root_board_id, 98420, role, id FROM invitations;
            """);

        var repository = new PostgresNotesBoardListingRepository();
        var page = await repository.ListAccessibleAsync(98420, new("", 50, null), default);
        Assert.False(page.HasMore);
        Assert.Equal(7, page.Boards.Count);
        Assert.Equal(3, page.Boards.Count(board => board.EffectiveRole == "owner"));
        Assert.Equal(2, page.Boards.Count(board => board.BoardId == "same-id"));
        Assert.Equal(2, page.Boards.Count(board => board.BoardId == "board-49"));
        Assert.Equal("editor", page.Boards.Single(board => board.OwnerUserId == 98101 && board.BoardId == "board-99").EffectiveRole);
        Assert.Equal(["board-49", "board-96", "board-99"], page.Boards.Where(board => board.OwnerUserId == 98101)
            .Select(board => board.BoardId).ToArray());
        Assert.Equal([new NotesAccessibleBoardAncestorDto("same-id", "My home", "owner")],
            page.Boards.Single(board => board.BoardId == "own-child").Ancestors);
        Assert.Empty(page.Boards.Single(board => board.OwnerUserId == 98101 && board.BoardId == "board-49").Ancestors!);
        Assert.Equal([new NotesAccessibleBoardAncestorDto("board-49", "Board 49", "viewer")],
            page.Boards.Single(board => board.OwnerUserId == 98101 && board.BoardId == "board-99").Ancestors);
        Assert.DoesNotContain("board-0", JsonSerializer.Serialize(page.Boards), StringComparison.Ordinal);
        Assert.All(page.Boards.Where(board => board.BoardId == "board-49"), board => Assert.Empty(board.Ancestors!));
        Assert.DoesNotContain(page.Boards, board => board.BoardTitle is "Board 0" or "Private other workspace");
        var otherActor = await repository.ListAccessibleAsync(98422, new("", 50, null), default);
        Assert.Equal("board-97", Assert.Single(otherActor.Boards).BoardId);
        Assert.Empty((await repository.ListAccessibleAsync(98423, new("", 50, null), default)).Boards);

        await ExecuteSharingSqlAsync(database,
            """
            UPDATE notes_share_grants SET revoked_at = NOW()
            WHERE owner_user_id = 98101 AND workspace_id = 'sharing-test'
              AND principal_user_id = 98420 AND scope_root_board_id = 'board-49';
            UPDATE notes_share_invitations SET status = 'revoked'
            WHERE owner_user_id = 98101 AND workspace_id = 'sharing-test'
              AND invitee_user_id = 98420 AND scope_root_board_id = 'board-96';
            UPDATE notes_share_invitations SET status = 'accepted'
            WHERE owner_user_id = 98101 AND workspace_id = 'sharing-test'
              AND invitee_user_id = 98420 AND scope_root_board_id = 'board-95';
            """);
        var refreshed = await repository.ListAccessibleAsync(98420, new("", 50, null), default);
        Assert.Equal(["board-95", "board-99"], refreshed.Boards.Where(board => board.OwnerUserId == 98101)
            .Select(board => board.BoardId).ToArray());
        Assert.Equal("editor", refreshed.Boards.Single(board => board.OwnerUserId == 98101 && board.BoardId == "board-99").EffectiveRole);
        Assert.Empty(refreshed.Boards.Single(board => board.OwnerUserId == 98101 && board.BoardId == "board-99").Ancestors!);
        Assert.Contains(refreshed.Boards, board => board.OwnerUserId == 98421 && board.BoardId == "board-49");
    }

    [LocalPostgresFact]
    public async Task PostgresBoardListing_PagesWithoutDuplicatesAndSearchesLiteralCurrentTitles()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await SeedSharingDatabaseAsync(database);
        var documents = new PostgresNotesDocumentRepository();
        Assert.NotNull(await documents.InsertInitialAsync(98102, "boards-own",
            """{"rootBoard":{"id":"own-home","title":"Home","items":[]}}""", default));
        var repository = new PostgresNotesBoardListingRepository();
        var all = new List<NotesAccessibleBoardDto>();
        string? cursor = null;
        var pages = 0;
        do
        {
            Assert.True(NotesBoardListingContracts.TryParseRequest(98102, null, "7", cursor, out var request, out var error));
            Assert.Null(error);
            var page = await repository.ListAccessibleAsync(98102, request, default);
            Assert.InRange(page.Boards.Count, 1, 7);
            all.AddRange(page.Boards);
            cursor = page.HasMore ? NotesBoardListingContracts.CreateCursor(98102, "", page.Boards[^1]) : null;
            Assert.True(++pages <= 15, "Pagination did not finish within the expected page count.");
        } while (cursor is not null);
        Assert.Equal(15, pages);
        Assert.Equal(101, all.Count);
        Assert.Equal("owner", all[0].EffectiveRole);
        Assert.Equal(101, all.Select(board => (board.OwnerUserId, board.WorkspaceId, board.BoardId)).Distinct().Count());
        Assert.Equal(all.Skip(1).Select(board => board.BoardId).Order(StringComparer.Ordinal),
            all.Skip(1).Select(board => board.BoardId));

        var document = await ReadBoardIndexDocumentAsync(documents);
        FindIndexedBoard(document["rootBoard"]!.AsObject(), "board-49")["title"] = "Roadmap 100%_ready";
        await SaveBoardIndexDocumentAsync(documents, document);
        Assert.Equal("board-49", Assert.Single((await repository.ListAccessibleAsync(98102,
            new("100%_", 50, null), default)).Boards).BoardId);
        Assert.Equal("board-49", Assert.Single((await repository.ListAccessibleAsync(98102,
            new("roadMAP", 50, null), default)).Boards).BoardId);
        var childSearch = Assert.Single((await repository.ListAccessibleAsync(98102, new("Board 99", 1, null), default)).Boards);
        var childAncestors = childSearch.Ancestors;
        Assert.NotNull(childAncestors);
        Assert.Equal(["board-0", "board-2", "board-5", "board-11", "board-24", "board-49"],
            childAncestors.Select(ancestor => ancestor.BoardId).ToArray());
        Assert.Equal("Roadmap 100%_ready", childAncestors[^1].BoardTitle);
        Assert.All(childAncestors, ancestor => Assert.Equal("viewer", ancestor.EffectiveRole));
        Assert.Empty((await repository.ListAccessibleAsync(98102, new("100%_missing", 50, null), default)).Boards);

        await ExecuteSharingSqlAsync(database,
            """
            INSERT INTO notes_share_grants
                (owner_user_id, workspace_id, scope_root_board_id, principal_user_id, role)
            VALUES (98101, 'sharing-test', 'board-49', 98450, 'viewer');
            """);
        Assert.Equal(2, (await repository.ListAccessibleAsync(98450, new("", 50, null), default)).Boards.Count);
        MoveIndexedBoard(document["rootBoard"]!.AsObject(), "board-99", "board-49", "board-1");
        await SaveBoardIndexDocumentAsync(documents, document);
        Assert.Equal("board-49", Assert.Single((await repository.ListAccessibleAsync(98450, new("", 50, null), default)).Boards).BoardId);
        RemoveIndexedBoard(document["rootBoard"]!.AsObject(), "board-49", "board-24");
        await SaveBoardIndexDocumentAsync(documents, document);
        Assert.Empty((await repository.ListAccessibleAsync(98450, new("", 50, null), default)).Boards);
    }

    [LocalPostgresFact]
    public async Task PostgresBoardListing_OneIndexedStatementCannotReadDocumentBodies()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await SeedSharingDatabaseAsync(database);
        foreach (var actor in new long[] { 98101, 98102 })
        {
            var statements = new ConcurrentQueue<string>();
            NotesBoardListPage page;
            using (var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.GetTagItem("db.statement") is string sql) statements.Enqueue(sql);
                }
            })
            {
                ActivitySource.AddActivityListener(listener);
                page = await new PostgresNotesBoardListingRepository().ListAccessibleAsync(actor, new("", 50, null), default);
            }
            Assert.Equal(50, page.Boards.Count);
            Assert.True(page.HasMore);
            var sql = Assert.Single(statements);
            Assert.DoesNotContain("notes_documents", sql, StringComparison.OrdinalIgnoreCase);
            var parameters = new Dictionary<string, object>
            {
                ["actorUserId"] = actor, ["query"] = "", ["hasCursor"] = false,
                ["actorLogin"] = DBNull.Value, ["actorIssuedAt"] = DateTimeOffset.UnixEpoch,
                ["afterSortGroup"] = 1, ["afterOwnerUserId"] = 0L,
                ["afterWorkspaceId"] = "", ["afterBoardId"] = "", ["fetchLimit"] = 51
            };
            await AssertSharingQueryCannotReadBodiesAsync(database, sql, parameters);
            await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, database);
            foreach (var parameter in parameters)
                if (parameter.Value is DBNull) explain.Parameters.AddWithValue(parameter.Key, NpgsqlTypes.NpgsqlDbType.Text, DBNull.Value);
                else explain.Parameters.AddWithValue(parameter.Key, parameter.Value);
            var plan = (string)(await explain.ExecuteScalarAsync())!;
            var indexes = Regex.Matches(plan, "\"Index Name\":\\s*\"([^\"]+)\"")
                .Select(match => match.Groups[1].Value).Distinct().ToArray();
            using var parsedPlan = JsonDocument.Parse(plan);
            _output.WriteLine(JsonSerializer.Serialize(new
            {
                actor, queryCount = 1, documentBodyReads = 0, returnedBoards = 50, indexes,
                executionMilliseconds = parsedPlan.RootElement[0].GetProperty("Execution Time").GetDouble()
            }));
            Assert.Contains(indexes, index => index is "idx_notes_share_grants_active_principal_lookup"
                or "idx_notes_share_grants_active_owner_scope" or "uq_notes_share_grants_active_scope_principal");
        }
    }

    [LocalPostgresFact]
    public async Task PostgresBoardListing_ProfilesReuseKnownNamesAndExistingSessionsWithoutChangingDocuments()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await SeedSharingDatabaseAsync(database);
        var documents = new PostgresNotesDocumentRepository();
        foreach (var owner in new long[] { 98510, 98512 })
            Assert.NotNull(await documents.InsertInitialAsync(owner, "profiles",
                """{"rootBoard":{"id":"profile-home","title":"Profile home","items":[]}}""", default));
        await ExecuteSharingSqlAsync(database,
            """
            INSERT INTO notes_share_grants
                (owner_user_id, workspace_id, scope_root_board_id, principal_user_id, principal_login, role)
            VALUES
                (98101, 'sharing-test', 'board-0', 98510, 'known-owner', 'viewer'),
                (98101, 'sharing-test', 'board-0', 98512, NULL, 'viewer'),
                (98510, 'profiles', 'profile-home', 98511, NULL, 'viewer'),
                (98512, 'profiles', 'profile-home', 98511, NULL, 'viewer');
            """);
        var migration = await File.ReadAllTextAsync(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Database", "Migrations", "20261221_notes_board_owner_profiles.sql"));
        await ExecuteSharingSqlAsync(database, migration);
        var repository = new PostgresNotesBoardListingRepository();
        var first = await repository.ListAccessibleAsync(98511, new("", 50, null), default);
        Assert.Equal("known-owner", first.Boards.Single(board => board.OwnerUserId == 98510).OwnerLogin);
        Assert.Null(first.Boards.Single(board => board.OwnerUserId == 98512).OwnerLogin);
        var original = await documents.GetAsync(98510, "profiles", default);
        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeSeconds());
        var ownerPage = await repository.ListAccessibleAsync(98510, new("Profile", 50, null), default,
            new("signed-owner", issuedAt));
        Assert.Equal("signed-owner", Assert.Single(ownerPage.Boards).OwnerLogin);
        await using var tuple = new NpgsqlCommand(
            "SELECT xmin::text FROM notes_board_owner_profiles WHERE github_user_id = 98510", database);
        var unchangedTuple = await tuple.ExecuteScalarAsync();
        await repository.ListAccessibleAsync(98510, new("", 50, null), default, new("signed-owner", issuedAt));
        await repository.ListAccessibleAsync(98510, new("", 50, null), default, new("stale-owner", issuedAt.AddDays(-1)));
        await repository.ListAccessibleAsync(98510, new("", 50, null), default, new("legacy-owner", DateTimeOffset.UnixEpoch));
        Assert.Equal(unchangedTuple, await tuple.ExecuteScalarAsync());
        var renamed = await repository.ListAccessibleAsync(98510, new("", 50, null), default,
            new("renamed-owner", issuedAt.AddDays(1)));
        Assert.Equal("renamed-owner", renamed.Boards.Single(board => board.OwnerUserId == 98510).OwnerLogin);
        await ExecuteSharingSqlAsync(database, migration);
        var viewer = await repository.ListAccessibleAsync(98511, new("", 50, null), default,
            new("viewer-login", issuedAt.AddDays(2)));
        Assert.Equal("renamed-owner", viewer.Boards.Single(board => board.OwnerUserId == 98510).OwnerLogin);
        Assert.Null(viewer.Boards.Single(board => board.OwnerUserId == 98512).OwnerLogin);
        Assert.All(viewer.Boards, board => Assert.Equal("viewer", board.EffectiveRole));
        Assert.Equal(original, await documents.GetAsync(98510, "profiles", default));
    }
}
