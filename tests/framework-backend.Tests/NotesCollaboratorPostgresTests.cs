using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace framework_backend.Tests;

public sealed partial class NotesShareGrantsApiTests
{
    private readonly ITestOutputHelper _output;

    public NotesShareGrantsApiTests(ITestOutputHelper output) => _output = output;

    [LocalPostgresFact]
    public async Task PostgresCollaborators_QueryPlansAndAccess()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        await SeedSharingDatabaseAsync(database);
        var documents = new PostgresNotesDocumentRepository();
        await documents.GetAsync(98101, "sharing-test", default);
        await using var fixture = await CreateFixtureAsync(
            documents, new PostgresNotesShareGrantRepository(), new PostgresNotesCollaboratorRepository());

        foreach (var actor in new long[] { 98101, 98102 })
        {
            var statements = new ConcurrentQueue<string>();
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
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    "/v1/notes/share/grants?workspaceId=sharing-test&ownerUserId=98101&boardId=board-99");
                request.Headers.Add("Cookie", $"{SessionCookieName}={CreateSessionToken(actor, "fixture-user")}");
                using var response = await fixture.Client.SendAsync(request);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(5, body.RootElement.GetProperty("grants").GetArrayLength());
            }

            Assert.NotEmpty(statements);
            Assert.Single(statements);
            Assert.DoesNotContain(statements, sql => sql.Contains("document::text", StringComparison.Ordinal));
            var parameters = new Dictionary<string, object>
            {
                ["userId"] = 98101L, ["ownerUserId"] = 98101L, ["workspaceId"] = "sharing-test",
                ["principalUserId"] = actor, ["actorUserId"] = actor,
                ["scopeRootBoardId"] = "board-99", ["boardId"] = "board-99"
            };
            foreach (var sql in statements)
            {
                await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, database);
                foreach (var name in Regex.Matches(sql, @"@(\w+)").Select(match => match.Groups[1].Value).Distinct())
                    explain.Parameters.AddWithValue(name, parameters[name]);
                var plan = (string)(await explain.ExecuteScalarAsync())!;
                _output.WriteLine($"actor={actor}; query={sql}; plan={plan}");
                await AssertSharingQueryCannotReadBodiesAsync(database, sql, parameters);
            }
            await using var bytes = new NpgsqlCommand(
                "SELECT octet_length(document::text) FROM notes_documents WHERE user_id = 98101 AND workspace_id = 'sharing-test'",
                database);
            var documentBytes = (int)(await bytes.ExecuteScalarAsync())!;
            var bodyReads = statements.Count(sql => sql.Contains("document::text", StringComparison.Ordinal));
            _output.WriteLine(JsonSerializer.Serialize(new
            {
                actor, queryCount = statements.Count, documentBodyReads = bodyReads,
                documentBodyBytes = bodyReads * documentBytes
            }));
        }
    }

    private static async Task AssertSharingQueryCannotReadBodiesAsync(
        NpgsqlConnection database, string sql, IReadOnlyDictionary<string, object> parameters)
    {
        await using var transaction = await database.BeginTransactionAsync();
        try
        {
            await ExecuteSharingSqlAsync(database,
                """
                CREATE ROLE notes_collaborator_probe NOLOGIN;
                GRANT SELECT (user_id, workspace_id) ON notes_documents TO notes_collaborator_probe;
                GRANT SELECT ON notes_board_index, notes_share_grants, notes_share_invitations TO notes_collaborator_probe;
                GRANT SELECT, INSERT, UPDATE ON notes_board_owner_profiles TO notes_collaborator_probe;
                SET LOCAL ROLE notes_collaborator_probe;
                """);
            await using var probe = new NpgsqlCommand(sql, database, transaction);
            foreach (var name in Regex.Matches(sql, @"@(\w+)").Select(match => match.Groups[1].Value).Distinct())
                if (parameters[name] is DBNull) probe.Parameters.AddWithValue(name, NpgsqlTypes.NpgsqlDbType.Text, DBNull.Value);
                else probe.Parameters.AddWithValue(name, parameters[name]);
            Assert.NotNull(await probe.ExecuteScalarAsync());
            var denial = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteSharingSqlAsync(database, "SELECT document FROM notes_documents LIMIT 1"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denial.SqlState);
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }

    private static async Task<NpgsqlConnection> OpenSharingTestDatabaseAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("NOTES_TEST_DATABASE_URL")!;
        var configuration = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.Equal("127.0.0.1", configuration.Host);
        Assert.StartsWith("notes_save_test_", configuration.Database);
        Assert.Equal(connectionString, Environment.GetEnvironmentVariable("DATABASE_URL"));
        var database = new NpgsqlConnection(connectionString);
        await database.OpenAsync();
        return database;
    }

    private static async Task ExecuteSharingSqlAsync(NpgsqlConnection database, string sql)
    {
        await using var command = new NpgsqlCommand(sql, database);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SeedSharingDatabaseAsync(NpgsqlConnection database)
    {
        foreach (var migration in new[]
        {
            "20261130_notes_documents.sql", "20261201_notes_sharing_foundation.sql",
            "20261206_notes_sharing_stage3_data_foundation.sql", "20261207_notes_board_index_foundation.sql",
            "20261211_notes_save_identity.sql", "20261221_notes_board_owner_profiles.sql"
        })
        {
            var file = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "src", "Database", "Migrations", migration);
            await ExecuteSharingSqlAsync(database, await File.ReadAllTextAsync(file));
        }

        object Board(int index)
        {
            var items = new List<object>();
            foreach (var child in new[] { index * 2 + 1, index * 2 + 2 }.Where(child => child < 100))
                items.Add(new { id = $"group-{child}", type = "group", title = $"Board {child}", board = Board(child) });
            while (items.Count < 10)
                items.Add(new { id = $"note-{index}-{items.Count}", type = "note", text = new string('n', 2048) });
            return new
            {
                id = $"board-{index}", title = $"Board {index}", items,
                connections = Array.Empty<object>()
            };
        }
        var document = JsonSerializer.Serialize(new
        {
            version = 1, rootBoard = Board(0), boardPathIds = new[] { "board-0" },
            selectedItemIds = Array.Empty<string>()
        });
        await using var insert = new NpgsqlCommand(
            """
            DELETE FROM notes_share_grants WHERE workspace_id = 'sharing-test';
            DELETE FROM notes_share_grants WHERE owner_user_id = 98101 AND workspace_id = 'other-sharing-test';
            DELETE FROM notes_share_invitations WHERE workspace_id = 'sharing-test';
            DELETE FROM notes_documents WHERE workspace_id = 'sharing-test';
            INSERT INTO notes_documents (user_id, workspace_id, version, document)
            VALUES (98101, 'sharing-test', 1, CAST(@document AS jsonb));
            """, database);
        insert.Parameters.AddWithValue("document", document);
        await insert.ExecuteNonQueryAsync();
        await ExecuteSharingSqlAsync(database,
            """
            INSERT INTO notes_share_grants
                (owner_user_id, workspace_id, scope_root_board_id, principal_user_id, principal_login, role)
            SELECT 98101, 'sharing-test', CASE WHEN n < 5 THEN 'board-0' ELSE 'board-99' END,
                   98102 + n, 'fixture-' || n, 'viewer'
            FROM generate_series(0, 9) n;
            INSERT INTO notes_share_grants
                (owner_user_id, workspace_id, scope_root_board_id, principal_user_id, principal_login, role, revoked_at)
            SELECT 98101, 'sharing-test', 'board-0', 98102, 'fixture-0', 'editor', NOW()
            FROM generate_series(1, 5000);
            INSERT INTO notes_share_grants
                (owner_user_id, workspace_id, scope_root_board_id, principal_user_id, principal_login, role)
            SELECT 200000 + n / 100, 'sharing-test', 'unrelated-' || n % 100, 300000 + n, 'unrelated-' || n, 'editor'
            FROM generate_series(1, 20000) n;
            ANALYZE notes_documents;
            ANALYZE notes_board_index;
            ANALYZE notes_share_grants;
            ANALYZE notes_share_invitations;
            """);
    }
}
