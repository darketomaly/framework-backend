using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesShareGrantsApiTests
{
    [LocalPostgresFact]
    public async Task PostgresBoardIndex_ContentAndGeometryChangeZeroIndexRows()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await PrepareBoardIndexProbeAsync(database);
        var repository = new PostgresNotesDocumentRepository();
        var document = await ReadBoardIndexDocumentAsync(repository);
        var before = await ReadBoardIndexRowsAsync(database);
        var root = document["rootBoard"]!.AsObject();
        var note = root["items"]!.AsArray().First(item => item!["type"]!.GetValue<string>() == "note")!;

        note["text"] = "<p>Changed <strong>content</strong></p>";
        await SaveBoardIndexDocumentAsync(repository, document);
        await AssertBoardIndexChangesAsync(database);
        Assert.Equal(before, await ReadBoardIndexRowsAsync(database));

        note["x"] = 123;
        note["y"] = 456;
        note["width"] = 250;
        note["height"] = 120;
        await SaveBoardIndexDocumentAsync(repository, document);
        await AssertBoardIndexChangesAsync(database);
        Assert.Equal(before, await ReadBoardIndexRowsAsync(database));

        root["items"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "organizer-new", ["type"] = "organizer", ["title"] = "Organizer"
        });
        root["items"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "image-new", ["type"] = "image", ["assetId"] = Guid.NewGuid().ToString()
        });
        root["connections"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "connection-new", ["fromId"] = note["id"]!.GetValue<string>(), ["toId"] = "image-new"
        });
        document["selectedItemIds"] = new JsonArray("image-new");
        document["camera"] = new JsonObject { ["x"] = 100, ["y"] = 200, ["zoom"] = 2 };
        var saved = await SaveBoardIndexDocumentAsync(repository, document);
        await AssertBoardIndexChangesAsync(database);
        Assert.Equal(before, await ReadBoardIndexRowsAsync(database));

        var link = Assert.Single(await new PostgresNotesBoardLinkRepository().ListByBoardIdAsync("board-49", default));
        Assert.Equal(saved.UpdatedAt, link.SourceDocumentUpdatedAt);
    }

    [LocalPostgresFact]
    public async Task PostgresBoardIndex_StructuralChangesUpdateOnlyAffectedBoardsAndAccess()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await PrepareBoardIndexProbeAsync(database);
        await ExecuteSharingSqlAsync(database,
            """
            INSERT INTO notes_share_grants
                (owner_user_id, workspace_id, scope_root_board_id, principal_user_id, principal_login, role)
            VALUES
                (98101, 'sharing-test', 'board-24', 98310, 'old-parent', 'viewer'),
                (98101, 'sharing-test', 'board-1', 98311, 'new-parent', 'viewer'),
                (98101, 'sharing-test', 'board-49', 98312, 'subtree-reader', 'viewer');
            """);
        var repository = new PostgresNotesDocumentRepository();
        var collaborators = new PostgresNotesCollaboratorRepository();
        var links = new PostgresNotesBoardLinkRepository();
        var document = await ReadBoardIndexDocumentAsync(repository);
        var root = document["rootBoard"]!.AsObject();
        var original = await ReadBoardIndexRowsAsync(database);
        var movedBoard = FindIndexedBoard(root, "board-49");
        movedBoard["title"] = "Renamed subtree";
        await SaveBoardIndexDocumentAsync(repository, document);
        await AssertBoardIndexChangesAsync(database, "UPDATE:board-49");
        Assert.Equal("Renamed subtree", Assert.Single(await links.ListByBoardIdAsync("board-49", default)).BoardTitle);
        var renamed = await collaborators.GetForBoardAsync(98101, "sharing-test", "board-99", 98312, default);
        Assert.True(renamed.CanRead);
        Assert.Equal("Renamed subtree", renamed.Grants.Single(grant => grant.PrincipalUserId == 98312).ReadableScopeTitle);

        Assert.True((await collaborators.GetForBoardAsync(98101, "sharing-test", "board-99", 98310, default)).CanRead);
        Assert.False((await collaborators.GetForBoardAsync(98101, "sharing-test", "board-99", 98311, default)).CanRead);
        MoveIndexedBoard(root, "board-49", "board-24", "board-1");
        document["changeKind"] = "content-only";
        await SaveBoardIndexDocumentAsync(repository, document);
        await AssertBoardIndexChangesAsync(database, "UPDATE:board-49", "UPDATE:board-99");
        Assert.False((await collaborators.GetForBoardAsync(98101, "sharing-test", "board-99", 98310, default)).CanRead);
        Assert.True((await collaborators.GetForBoardAsync(98101, "sharing-test", "board-99", 98311, default)).CanRead);
        Assert.True((await collaborators.GetForBoardAsync(98101, "sharing-test", "board-99", 98312, default)).CanRead);
        await AssertIndexedAncestryAsync(database, "board-49", ["board-0", "board-1"]);
        await AssertIndexedAncestryAsync(database, "board-99", ["board-0", "board-1", "board-49"]);

        RemoveIndexedBoard(root, "board-49", "board-1");
        await SaveBoardIndexDocumentAsync(repository, document);
        await AssertBoardIndexChangesAsync(database, "DELETE:board-49", "DELETE:board-99");
        Assert.Empty(await links.ListByBoardIdAsync("board-99", default));
        var deleted = await collaborators.GetForBoardAsync(98101, "sharing-test", "board-99", 98101, default);
        Assert.False(deleted.BoardExists);
        Assert.False(deleted.CanRead);

        root["items"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "group-new", ["type"] = "group", ["board"] = new JsonObject
            {
                ["id"] = "board-new", ["title"] = "New board", ["items"] = new JsonArray(new JsonObject
                {
                    ["id"] = "group-new-child", ["type"] = "group", ["board"] = new JsonObject
                    {
                        ["id"] = "board-new-child", ["title"] = "New child", ["items"] = new JsonArray()
                    }
                })
            }
        });
        await SaveBoardIndexDocumentAsync(repository, document);
        await AssertBoardIndexChangesAsync(database, "INSERT:board-new", "INSERT:board-new-child");
        await AssertIndexedAncestryAsync(database, "board-new-child", ["board-0", "board-new"]);
        Assert.Equal("New child", Assert.Single(await links.ListByBoardIdAsync("board-new-child", default)).BoardTitle);
        Assert.True((await collaborators.GetForBoardAsync(98101, "sharing-test", "board-new-child", 98102, default)).CanRead);

        var after = await ReadBoardIndexRowsAsync(database);
        foreach (var row in original.Where(row => row.Key is not ("board-49" or "board-99")))
            Assert.Equal(row.Value, after[row.Key]);
    }

    [LocalPostgresFact]
    public async Task PostgresBoardIndex_RollbackAndRacingCasCannotExposePartialOrLosingChanges()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await PrepareBoardIndexProbeAsync(database);
        await ExecuteSharingSqlAsync(database,
            """
            INSERT INTO notes_share_grants
                (owner_user_id, workspace_id, scope_root_board_id, principal_user_id, principal_login, role)
            VALUES (98101, 'sharing-test', 'board-24', 98310, 'old-parent', 'viewer');
            """);
        var repository = new PostgresNotesDocumentRepository();
        var document = await ReadBoardIndexDocumentAsync(repository);
        var before = await ReadBoardIndexRowsAsync(database);
        var root = document["rootBoard"]!.AsObject();
        FindIndexedBoard(root, "board-49")["title"] = "Uncommitted";
        MoveIndexedBoard(root, "board-49", "board-24", "board-1");
        await using (var transaction = await database.BeginTransactionAsync())
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE notes_documents SET document = CAST(@document AS jsonb), version = version + 1, updated_at = NOW()
                WHERE user_id = 98101 AND workspace_id = 'sharing-test'
                """, database, transaction);
            update.Parameters.AddWithValue("document", document.ToJsonString());
            await update.ExecuteNonQueryAsync();
            await AssertIndexedAncestryAsync(database, "board-99", ["board-0", "board-1", "board-49"]);
            var link = Assert.Single(await new PostgresNotesBoardLinkRepository().ListByBoardIdAsync("board-49", default));
            Assert.Equal("Board 49", link.BoardTitle);
            Assert.Equal(1, (await repository.GetAsync(98101, "sharing-test", default))!.Version);
            var oldParent = await new PostgresNotesCollaboratorRepository()
                .GetForBoardAsync(98101, "sharing-test", "board-99", 98310, default);
            Assert.True(oldParent.CanRead);
            await transaction.RollbackAsync();
        }
        Assert.Equal(before, await ReadBoardIndexRowsAsync(database));
        await AssertBoardIndexChangesAsync(database);

        var invalid = await ReadBoardIndexDocumentAsync(repository);
        invalid["rootBoard"]!["id"] = "invalid/board";
        var exception = await Assert.ThrowsAsync<NotesRepositoryUnavailableException>(
            () => SaveBoardIndexDocumentAsync(repository, invalid));
        Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(exception.InnerException).SqlState);
        Assert.Equal(before, await ReadBoardIndexRowsAsync(database));
        Assert.Equal(1, (await repository.GetAsync(98101, "sharing-test", default))!.Version);
        await AssertBoardIndexChangesAsync(database);

        var rename = await ReadBoardIndexDocumentAsync(repository);
        FindIndexedBoard(rename["rootBoard"]!.AsObject(), "board-49")["title"] = "CAS winner";
        var move = await ReadBoardIndexDocumentAsync(repository);
        MoveIndexedBoard(move["rootBoard"]!.AsObject(), "board-49", "board-24", "board-1");
        var results = await Task.WhenAll(
            repository.UpdateIfVersionMatchesAsync(98101, "sharing-test", 1, rename.ToJsonString(), default),
            repository.UpdateIfVersionMatchesAsync(98101, "sharing-test", 1, move.ToJsonString(), default));
        var committed = Assert.Single(results.OfType<NotesDocumentSnapshot>());
        Assert.Single(results, result => result is null);
        Assert.Equal(2, committed.Version);
        Assert.Equal(committed.DocumentJson, (await repository.GetAsync(98101, "sharing-test", default))!.DocumentJson);
        var committedBoard = FindIndexedBoard(JsonNode.Parse(committed.DocumentJson)!["rootBoard"]!.AsObject(), "board-49");
        if (committedBoard["title"]!.GetValue<string>() == "CAS winner")
        {
            await AssertBoardIndexChangesAsync(database, "UPDATE:board-49");
            await AssertIndexedAncestryAsync(database, "board-99", ["board-0", "board-2", "board-5", "board-11", "board-24", "board-49"]);
        }
        else
        {
            await AssertBoardIndexChangesAsync(database, "UPDATE:board-49", "UPDATE:board-99");
            await AssertIndexedAncestryAsync(database, "board-99", ["board-0", "board-1", "board-49"]);
        }
    }

    [LocalPostgresFact]
    public async Task PostgresBoardIndex_OwnerWorkspaceIsolationAndCurrentLinkOrderingSurviveContentSaves()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await PrepareBoardIndexProbeAsync(database);
        var repository = new PostgresNotesDocumentRepository();
        const string otherDocument = """{"rootBoard":{"id":"board-99","title":"Other document","items":[]}}""";
        Assert.NotNull(await repository.InsertInitialAsync(98101, "board-index-other", otherDocument, default));
        Assert.NotNull(await repository.InsertInitialAsync(98109, "sharing-test", otherDocument, default));
        var otherWorkspace = await ReadBoardIndexRowsAsync(database, 98101, "board-index-other");
        var otherOwner = await ReadBoardIndexRowsAsync(database, 98109);
        var document = await ReadBoardIndexDocumentAsync(repository);
        FindIndexedBoard(document["rootBoard"]!.AsObject(), "board-99")["items"]!.AsArray()
            .Add(new JsonObject { ["id"] = "note-latest", ["type"] = "note", ["text"] = "Latest edit" });
        var saved = await SaveBoardIndexDocumentAsync(repository, document);
        await AssertBoardIndexChangesAsync(database);
        var statements = new ConcurrentQueue<string>();
        IReadOnlyList<NotesBoardLinkIndexRecord> links;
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
            links = await new PostgresNotesBoardLinkRepository().ListByBoardIdAsync("board-99", default);
        }
        var linkSql = Assert.Single(statements);
        Assert.Equal(2, links.Count);
        Assert.Equal((98101L, "sharing-test", saved.UpdatedAt),
            (links[0].OwnerUserId, links[0].WorkspaceId, links[0].SourceDocumentUpdatedAt));
        Assert.Equal(otherWorkspace, await ReadBoardIndexRowsAsync(database, 98101, "board-index-other"));
        Assert.Equal(otherOwner, await ReadBoardIndexRowsAsync(database, 98109));
        await using (var transaction = await database.BeginTransactionAsync())
        {
            try
            {
                await ExecuteSharingSqlAsync(database,
                    """
                    CREATE ROLE notes_board_link_probe NOLOGIN;
                    GRANT SELECT (user_id, workspace_id, updated_at) ON notes_documents TO notes_board_link_probe;
                    GRANT SELECT ON notes_board_index TO notes_board_link_probe;
                    SET LOCAL ROLE notes_board_link_probe;
                    """);
                await using var probe = new NpgsqlCommand(linkSql, database, transaction);
                probe.Parameters.AddWithValue("boardId", "board-99");
                Assert.NotNull(await probe.ExecuteScalarAsync());
                await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + linkSql, database, transaction);
                explain.Parameters.AddWithValue("boardId", "board-99");
                _output.WriteLine($"boardLinkQueryCount={statements.Count}; documentBodyReads=0; plan={await explain.ExecuteScalarAsync()}");
                var denial = await Assert.ThrowsAsync<PostgresException>(
                    () => ExecuteSharingSqlAsync(database, "SELECT document FROM notes_documents LIMIT 1"));
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denial.SqlState);
            }
            finally
            {
                await transaction.RollbackAsync();
            }
        }

        RemoveIndexedBoard(document["rootBoard"]!.AsObject(), "board-49", "board-24");
        await SaveBoardIndexDocumentAsync(repository, document);
        await AssertBoardIndexChangesAsync(database, "DELETE:board-49", "DELETE:board-99");
        Assert.Equal(otherWorkspace, await ReadBoardIndexRowsAsync(database, 98101, "board-index-other"));
        Assert.Equal(otherOwner, await ReadBoardIndexRowsAsync(database, 98109));
        var remaining = await new PostgresNotesBoardLinkRepository().ListByBoardIdAsync("board-99", default);
        Assert.Equal(2, remaining.Count);
        Assert.DoesNotContain(remaining, link => link.OwnerUserId == 98101 && link.WorkspaceId == "sharing-test");
        Assert.False((await new PostgresNotesCollaboratorRepository()
            .GetForBoardAsync(98101, "sharing-test", "board-99", 98101, default)).BoardExists);
    }

    [LocalPostgresFact]
    public async Task PostgresBoardIndex_ReapplicationRepairsMissingMetadataWithoutRewritingDocuments()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await PrepareBoardIndexProbeAsync(database);
        await using var documentState = new NpgsqlCommand(
            "SELECT jsonb_agg(to_jsonb(d) || jsonb_build_object('xmin', xmin::text) ORDER BY user_id, workspace_id)::text FROM notes_documents d",
            database);
        var before = (string)(await documentState.ExecuteScalarAsync())!;
        var originalIndex = await ReadBoardIndexRowsAsync(database);
        var migration = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Database", "Migrations", "20261207_notes_board_index_foundation.sql"));
        await ExecuteSharingSqlAsync(database, migration);
        await AssertBoardIndexChangesAsync(database);
        Assert.Equal(originalIndex, await ReadBoardIndexRowsAsync(database));
        Assert.Equal(before, (string)(await documentState.ExecuteScalarAsync())!);

        await ExecuteSharingSqlAsync(database,
            """
            DELETE FROM notes_board_index WHERE owner_user_id = 98101 AND workspace_id = 'sharing-test' AND board_id = 'board-99';
            UPDATE notes_board_index SET board_title = 'Stale title'
            WHERE owner_user_id = 98101 AND workspace_id = 'sharing-test' AND board_id = 'board-49';
            TRUNCATE notes_board_index_test_changes;
            """);
        await ExecuteSharingSqlAsync(database, migration);
        await AssertBoardIndexChangesAsync(database, "INSERT:board-99", "UPDATE:board-49");
        Assert.Equal(before, (string)(await documentState.ExecuteScalarAsync())!);
        await AssertIndexedAncestryAsync(database, "board-99", ["board-0", "board-2", "board-5", "board-11", "board-24", "board-49"]);
        Assert.Equal("Board 49", Assert.Single(await new PostgresNotesBoardLinkRepository().ListByBoardIdAsync("board-49", default)).BoardTitle);
    }

    private static async Task PrepareBoardIndexProbeAsync(NpgsqlConnection database)
    {
        await SeedSharingDatabaseAsync(database);
        await ExecuteSharingSqlAsync(database, "DELETE FROM notes_documents WHERE workspace_id = 'board-index-other'");
        await ExecuteSharingSqlAsync(database,
            """
            CREATE TABLE IF NOT EXISTS notes_board_index_test_changes (operation TEXT, board_id TEXT);
            TRUNCATE notes_board_index_test_changes;
            CREATE OR REPLACE FUNCTION notes_board_index_test_change() RETURNS TRIGGER LANGUAGE plpgsql AS $$
            DECLARE
                changed_row notes_board_index%ROWTYPE;
            BEGIN
                IF TG_OP = 'DELETE' THEN changed_row = OLD; ELSE changed_row = NEW; END IF;
                IF changed_row.owner_user_id = 98101 AND changed_row.workspace_id = 'sharing-test' THEN
                    INSERT INTO notes_board_index_test_changes VALUES (TG_OP, changed_row.board_id);
                END IF;
                RETURN NULL;
            END $$;
            DROP TRIGGER IF EXISTS notes_board_index_test_change ON notes_board_index;
            CREATE TRIGGER notes_board_index_test_change AFTER INSERT OR UPDATE OR DELETE ON notes_board_index
            FOR EACH ROW EXECUTE FUNCTION notes_board_index_test_change();
            """);
    }

    private async Task AssertBoardIndexChangesAsync(NpgsqlConnection database, params string[] expected)
    {
        await using var command = new NpgsqlCommand(
            "SELECT operation || ':' || board_id FROM notes_board_index_test_changes ORDER BY operation, board_id", database);
        var changes = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) changes.Add(reader.GetString(0));
        _output.WriteLine(JsonSerializer.Serialize(new { changedRows = changes.Count, changes }));
        Assert.Equal(expected.Order(StringComparer.Ordinal), changes);
        await ExecuteSharingSqlAsync(database, "TRUNCATE notes_board_index_test_changes");
    }

    private static async Task<SortedDictionary<string, string>> ReadBoardIndexRowsAsync(
        NpgsqlConnection database, long owner = 98101, string workspace = "sharing-test")
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT board_id, (to_jsonb(i) || jsonb_build_object('xmin', xmin::text))::text FROM notes_board_index i
            WHERE owner_user_id = @owner AND workspace_id = @workspace ORDER BY board_id
            """, database);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("workspace", workspace);
        var rows = new SortedDictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0), reader.GetString(1));
        return rows;
    }

    private static async Task<JsonObject> ReadBoardIndexDocumentAsync(INotesDocumentRepository repository)
    {
        var snapshot = await repository.GetAsync(98101, "sharing-test", default);
        Assert.NotNull(snapshot);
        return JsonNode.Parse(snapshot.DocumentJson)!.AsObject();
    }

    private static async Task<NotesDocumentSnapshot> SaveBoardIndexDocumentAsync(
        INotesDocumentRepository repository, JsonObject document)
    {
        var current = await repository.GetAsync(98101, "sharing-test", default);
        Assert.NotNull(current);
        var saved = await repository.UpdateIfVersionMatchesAsync(98101, "sharing-test", current.Version, document.ToJsonString(), default);
        Assert.NotNull(saved);
        return saved;
    }

    private static JsonObject FindIndexedBoard(JsonObject board, string id) =>
        FindIndexedBoardOrNull(board, id) ?? throw new InvalidOperationException($"Fixture board {id} does not exist.");

    private static JsonObject? FindIndexedBoardOrNull(JsonObject board, string id)
    {
        if (board["id"]!.GetValue<string>() == id) return board;
        foreach (var item in board["items"]!.AsArray().Where(item => item!["type"]!.GetValue<string>() == "group"))
        {
            var found = FindIndexedBoardOrNull(item!["board"]!.AsObject(), id);
            if (found is not null) return found;
        }
        return null;
    }

    private static JsonNode RemoveIndexedBoard(JsonObject root, string id, string parent)
    {
        var items = FindIndexedBoard(root, parent)["items"]!.AsArray();
        var item = items.Single(item => item!["type"]!.GetValue<string>() == "group"
            && item["board"]!["id"]!.GetValue<string>() == id)!;
        items.Remove(item);
        return item;
    }

    private static void MoveIndexedBoard(JsonObject root, string id, string parent, string destination) =>
        FindIndexedBoard(root, destination)["items"]!.AsArray().Add(RemoveIndexedBoard(root, id, parent));

    private static async Task AssertIndexedAncestryAsync(NpgsqlConnection database, string board, string[] expected)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT ancestry_board_ids, depth FROM notes_board_index
            WHERE owner_user_id = 98101 AND workspace_id = 'sharing-test' AND board_id = @board
            """, database);
        command.Parameters.AddWithValue("board", board);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(expected, reader.GetFieldValue<string[]>(0));
        Assert.Equal(expected.Length, reader.GetInt32(1));
        Assert.False(await reader.ReadAsync());
    }
}
