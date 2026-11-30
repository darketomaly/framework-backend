using Npgsql;

namespace framework_backend;

public interface INotesShareGrantRepository
{
    Task<IReadOnlyList<NotesShareGrantContext>> ListForPrincipalAsync(
        long ownerUserId,
        string workspaceId,
        long principalUserId,
        CancellationToken cancellationToken);
}

public sealed class PostgresNotesShareGrantRepository : INotesShareGrantRepository
{
    public async Task<IReadOnlyList<NotesShareGrantContext>> ListForPrincipalAsync(
        long ownerUserId,
        string workspaceId,
        long principalUserId,
        CancellationToken cancellationToken)
    {
        await using var database = await OpenDatabaseConnectionOrThrow(cancellationToken);

        try
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT g.scope_root_board_id,
                       g.role,
                       g.revoked_at,
                       i.status
                FROM notes_share_grants AS g
                LEFT JOIN notes_share_invitations AS i
                    ON i.id = g.source_invitation_id
                WHERE g.owner_user_id = @ownerUserId
                  AND g.workspace_id = @workspaceId
                  AND g.principal_user_id = @principalUserId
                """,
                database);
            command.Parameters.AddWithValue("ownerUserId", ownerUserId);
            command.Parameters.AddWithValue("workspaceId", workspaceId);
            command.Parameters.AddWithValue("principalUserId", principalUserId);

            var results = new List<NotesShareGrantContext>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var scopeRootBoardId = reader.GetString(0);
                var role = reader.GetString(1);
                var revokedAt = reader.IsDBNull(2)
                    ? (DateTimeOffset?)null
                    : reader.GetFieldValue<DateTimeOffset>(2);
                var invitationStatus = reader.IsDBNull(3) ? null : reader.GetString(3);

                results.Add(new NotesShareGrantContext(
                    OwnerUserId: ownerUserId,
                    WorkspaceId: workspaceId,
                    ScopeRootBoardId: scopeRootBoardId,
                    PrincipalUserId: principalUserId,
                    Role: role,
                    RevokedAt: revokedAt,
                    InvitationStatus: invitationStatus));
            }

            return results;
        }
        catch (NpgsqlException exception)
        {
            throw new NotesRepositoryUnavailableException(
                "Failed to load notes sharing grants from PostgreSQL.",
                exception);
        }
    }

    private static async Task<NpgsqlConnection> OpenDatabaseConnectionOrThrow(CancellationToken cancellationToken)
    {
        var database = await PostgresConnectionFactory.ConnectAsync(cancellationToken);
        if (database is not null)
        {
            return database;
        }

        throw new NotesRepositoryUnavailableException(
            "PostgreSQL is unavailable. Ensure DATABASE_URL is configured and reachable.");
    }
}
