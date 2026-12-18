using Npgsql;
using NpgsqlTypes;

namespace framework_backend;

public sealed record AuthUserContact(long GitHubUserId, string? Email, DateTimeOffset EmailCheckedAt);

public interface IAuthUserContactRepository
{
    Task UpsertAsync(AuthUserContact contact, CancellationToken cancellationToken);
    Task<AuthUserContact?> GetAsync(long gitHubUserId, CancellationToken cancellationToken);
}

public sealed class AuthContactStorageException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class PostgresAuthUserContactRepository : IAuthUserContactRepository
{
    public async Task UpsertAsync(AuthUserContact contact, CancellationToken cancellationToken)
    {
        await using var database = await OpenDatabaseAsync(cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO auth_user_contacts (github_user_id, email, email_checked_at)
                VALUES (@userId, @email, @checkedAt)
                ON CONFLICT (github_user_id) DO UPDATE
                SET email = EXCLUDED.email,
                    email_checked_at = EXCLUDED.email_checked_at,
                    updated_at = NOW()
                WHERE EXCLUDED.email_checked_at > auth_user_contacts.email_checked_at
                """, database);
            command.Parameters.AddWithValue("userId", contact.GitHubUserId);
            command.Parameters.AddWithValue("email", NpgsqlDbType.Text, (object?)contact.Email ?? DBNull.Value);
            command.Parameters.AddWithValue("checkedAt", contact.EmailCheckedAt);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (NpgsqlException exception)
        {
            throw new AuthContactStorageException("Could not store the authenticated notification contact.", exception);
        }
    }

    public async Task<AuthUserContact?> GetAsync(long gitHubUserId, CancellationToken cancellationToken)
    {
        await using var database = await OpenDatabaseAsync(cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand(
                "SELECT email, email_checked_at FROM auth_user_contacts WHERE github_user_id = @userId", database);
            command.Parameters.AddWithValue("userId", gitHubUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? new AuthUserContact(
                    gitHubUserId,
                    reader.IsDBNull(0) ? null : reader.GetString(0),
                    reader.GetFieldValue<DateTimeOffset>(1))
                : null;
        }
        catch (NpgsqlException exception)
        {
            throw new AuthContactStorageException("Could not read the authenticated notification contact.", exception);
        }
    }

    private static async Task<NpgsqlConnection> OpenDatabaseAsync(CancellationToken cancellationToken) =>
        await PostgresConnectionFactory.ConnectAsync(cancellationToken)
        ?? throw new AuthContactStorageException("PostgreSQL is unavailable for notification contacts.");
}
