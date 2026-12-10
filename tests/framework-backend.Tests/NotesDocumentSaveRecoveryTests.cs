using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesDocumentApiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PutDocument_ReplayDoesNotDuplicateOrOverwriteLaterWrites(bool newerWrite)
    {
        await using var fixture = await CreateFixtureAsync();
        var token = CreateSessionToken(1001);
        var saveId = Guid.NewGuid();
        var body = JsonSerializer.Serialize(new { saveId, baseVersion = 0, document = new { title = "first" } });
        Assert.Equal(HttpStatusCode.OK, (await SendPutDocumentAsync(fixture.Client, token, body)).StatusCode);
        if (newerWrite)
        {
            var other = JsonSerializer.Serialize(new { saveId = Guid.NewGuid(), baseVersion = 1, document = new { title = "remote" } });
            Assert.Equal(HttpStatusCode.OK, (await SendPutDocumentAsync(fixture.Client, token, other)).StatusCode);
        }
        var replay = await SendPutDocumentAsync(fixture.Client, token, body);
        Assert.Equal(newerWrite ? HttpStatusCode.Conflict : HttpStatusCode.OK, replay.StatusCode);
        using var json = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
        var envelope = newerWrite ? json.RootElement.GetProperty("current") : json.RootElement;
        Assert.Equal(newerWrite ? 2 : 1, envelope.GetProperty("version").GetInt64());
        Assert.Equal(newerWrite ? "remote" : "first", envelope.GetProperty("document").GetProperty("title").GetString());
        if (!newerWrite) Assert.Equal(saveId, envelope.GetProperty("saveId").GetGuid());

        var changed = JsonSerializer.Serialize(new { saveId, baseVersion = 0, document = new { title = "different payload" } });
        Assert.Equal(HttpStatusCode.Conflict, (await SendPutDocumentAsync(fixture.Client, token, changed)).StatusCode);
    }

    [Fact]
    public async Task ScopedReplay_IsActorBoundAndRechecksRevokedAccess()
    {
        await using var fixture = await CreateFixtureAsync();
        var document = new
        {
            version = 1,
            rootBoard = new { id = "home", title = "Home", items = Array.Empty<object>(), connections = Array.Empty<object>() },
            boardPathIds = new[] { "home" }, selectedItemIds = Array.Empty<string>()
        };
        var first = JsonSerializer.Serialize(new { baseVersion = 0, document });
        Assert.Equal(HttpStatusCode.OK, (await SendPutDocumentAsync(fixture.Client, CreateSessionToken(7201), first)).StatusCode);
        foreach (var actor in new long[] { 7202, 7203 })
        {
            fixture.ShareGrantRepository.AddGrant(new NotesShareGrantContext(
                OwnerUserId: 7201, WorkspaceId: "default", ScopeRootBoardId: "home",
                PrincipalUserId: actor, Role: NotesSharingRole.Editor, InvitationStatus: NotesInvitationStatus.Accepted));
        }
        var body = JsonSerializer.Serialize(new
        {
            saveId = Guid.NewGuid(), baseVersion = 1, ownerUserId = 7201, scopeRootBoardId = "home", document
        });
        var token = CreateSessionToken(7202);
        Assert.Equal(HttpStatusCode.OK, (await SendPutDocumentAsync(fixture.Client, token, body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendPutDocumentAsync(fixture.Client, token, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendPutDocumentAsync(fixture.Client, CreateSessionToken(7203), body)).StatusCode);
        fixture.ShareGrantRepository.RemoveGrants(7202);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendPutDocumentAsync(fixture.Client, token, body)).StatusCode);
    }

    [LocalPostgresFact]
    public async Task PostgresSaveIdentity_MigratesLegacyDataAndDeduplicatesRacingRequests()
    {
        var connectionString = Environment.GetEnvironmentVariable("NOTES_TEST_DATABASE_URL")!;
        var configuration = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.Equal("127.0.0.1", configuration.Host);
        Assert.StartsWith("notes_save_test_", configuration.Database);
        Assert.Equal(connectionString, Environment.GetEnvironmentVariable("DATABASE_URL"));
        await using var database = new NpgsqlConnection(connectionString);
        await database.OpenAsync();
        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, database);
            await command.ExecuteNonQueryAsync();
        }
        async Task<string> Migration(string file) => await File.ReadAllTextAsync(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Database", "Migrations", file));
        await Execute(await Migration("20261130_notes_documents.sql"));
        await Execute("""
            INSERT INTO notes_documents (user_id, workspace_id, version, document)
            VALUES (1001, 'default', 1, '{"title":"legacy"}');
            """);
        var migration = await Migration("20261211_notes_save_identity.sql");
        await Execute(migration);
        await Execute(migration);

        var repository = new PostgresNotesDocumentRepository();
        var legacy = await repository.GetAsync(1001, "default", default);
        Assert.Equal(1, legacy!.Version);
        Assert.Contains("legacy", legacy.DocumentJson);
        Assert.Null(legacy.SaveIdentity);
        await using var fixture = await CreateFixtureAsync(repository);
        var token = CreateSessionToken(1001);
        var saveId = Guid.NewGuid();
        var body = JsonSerializer.Serialize(new { saveId, baseVersion = 1, document = new { title = "committed" } });
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SendPutDocumentAsync(fixture.Client, token, body)));
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        var saved = await repository.GetAsync(1001, "default", default);
        Assert.Equal(2, saved!.Version);
        Assert.Equal(saveId, saved.SaveIdentity!.SaveId);
        var newer = JsonSerializer.Serialize(new { saveId = Guid.NewGuid(), baseVersion = 2, document = new { title = "newer" } });
        Assert.Equal(HttpStatusCode.OK, (await SendPutDocumentAsync(fixture.Client, token, newer)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendPutDocumentAsync(fixture.Client, token, body)).StatusCode);
        await Execute(await Migration("20261211_notes_save_identity.rollback.sql"));
        await Execute(migration);
        var restored = await repository.GetAsync(1001, "default", default);
        Assert.Equal(3, restored!.Version);
        Assert.Contains("newer", restored.DocumentJson);
        Assert.Null(restored.SaveIdentity);
    }
}

internal sealed class LocalPostgresFactAttribute : FactAttribute
{
    public LocalPostgresFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("NOTES_TEST_DATABASE_URL") is null)
            Skip = "Requires an explicitly supplied disposable loopback notes_save_test_ database.";
    }
}
