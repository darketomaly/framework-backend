using Npgsql;
using Xunit;

namespace framework_backend.Tests;

public sealed class AuthUserContactPostgresTests
{
    [LocalPostgresFact]
    public async Task Contacts_PersistIsolatedVerifiedAddressesAndRejectStaleSignIns()
    {
        var connectionString = Environment.GetEnvironmentVariable("NOTES_TEST_DATABASE_URL")!;
        var configuration = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.Equal("127.0.0.1", configuration.Host);
        Assert.StartsWith("notes_save_test_", configuration.Database);
        Assert.Equal(connectionString, Environment.GetEnvironmentVariable("DATABASE_URL"));
        await using var database = new NpgsqlConnection(connectionString);
        await database.OpenAsync();
        var migration = await File.ReadAllTextAsync(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Database", "Migrations",
            "20261218_auth_user_contacts.sql"));
        async Task Migrate()
        {
            await using var command = new NpgsqlCommand(migration, database);
            await command.ExecuteNonQueryAsync();
        }

        await Migrate();
        var repository = new PostgresAuthUserContactRepository();
        var firstCheck = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var first = new AuthUserContact(99101, "first@example.test", firstCheck);
        Assert.Null(await repository.GetAsync(first.GitHubUserId, default));
        await repository.UpsertAsync(first, default);
        Assert.Equal(first, await new PostgresAuthUserContactRepository().GetAsync(first.GitHubUserId, default));
        await Migrate();
        Assert.Equal(first, await repository.GetAsync(first.GitHubUserId, default));

        var other = new AuthUserContact(99102, "other@example.test", firstCheck);
        await repository.UpsertAsync(other, default);
        var newer = first with { Email = "newer@example.test", EmailCheckedAt = firstCheck.AddSeconds(1) };
        await repository.UpsertAsync(newer, default);
        await repository.UpsertAsync(first, default);
        await repository.UpsertAsync(first with { Email = null }, default);
        Assert.Equal(newer, await repository.GetAsync(first.GitHubUserId, default));
        Assert.Equal(other, await repository.GetAsync(other.GitHubUserId, default));

        await Task.WhenAll(Enumerable.Range(2, 8).Reverse().Select(index => repository.UpsertAsync(
            first with { Email = $"concurrent-{index}@example.test", EmailCheckedAt = firstCheck.AddSeconds(index) },
            default)));
        Assert.Equal("concurrent-9@example.test", (await repository.GetAsync(first.GitHubUserId, default))!.Email);

        var cleared = first with { Email = null, EmailCheckedAt = firstCheck.AddSeconds(10) };
        await repository.UpsertAsync(cleared, default);
        await repository.UpsertAsync(newer, default);
        Assert.Equal(cleared, await repository.GetAsync(first.GitHubUserId, default));
    }
}
