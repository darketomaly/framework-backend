using Npgsql;

namespace framework_backend;

public interface INotesShareGrantRepository
{
    Task<IReadOnlyList<NotesShareGrantContext>> ListForPrincipalAsync(
        long ownerUserId,
        string workspaceId,
        long principalUserId,
        CancellationToken cancellationToken);

    Task<NotesShareGrantUpsertResult> UpsertActiveGrantAsync(
        UpsertNotesShareGrantRequest request,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<NotesShareGrantRecord>> ListActiveForScopeAsync(
        long ownerUserId,
        string workspaceId,
        string scopeRootBoardId,
        CancellationToken cancellationToken);

    Task<NotesShareGrantRecord?> RevokeActiveGrantAsync(
        long ownerUserId,
        string workspaceId,
        long grantId,
        long revokedByUserId,
        CancellationToken cancellationToken);
}

public sealed record UpsertNotesShareGrantRequest(
    long OwnerUserId,
    string WorkspaceId,
    string ScopeRootBoardId,
    long PrincipalUserId,
    string PrincipalLogin,
    string? PrincipalAvatarUrl,
    string Role,
    long GrantedByUserId,
    long? SourceInvitationId = null);

public sealed record NotesShareGrantUpsertResult(NotesShareGrantRecord Grant, bool Created);

public sealed record NotesShareGrantRecord(
    long GrantId,
    long OwnerUserId,
    string WorkspaceId,
    string ScopeRootBoardId,
    long PrincipalUserId,
    string PrincipalLogin,
    string? PrincipalAvatarUrl,
    string Role,
    long? SourceInvitationId,
    long? GrantedByUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? RevokedAt,
    long? RevokedByUserId);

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

    public async Task<NotesShareGrantUpsertResult> UpsertActiveGrantAsync(
        UpsertNotesShareGrantRequest request,
        CancellationToken cancellationToken)
    {
        await using var database = await OpenDatabaseConnectionOrThrow(cancellationToken);

        try
        {
            // Compare against the normal sequence allocation, not timestamps or PostgreSQL tuple internals.
            await using var command = new NpgsqlCommand(
                """
                WITH candidate AS MATERIALIZED (
                    SELECT nextval(pg_get_serial_sequence('notes_share_grants', 'id')) AS id
                )
                INSERT INTO notes_share_grants (
                    id,
                    owner_user_id,
                    workspace_id,
                    scope_root_board_id,
                    principal_user_id,
                    principal_login,
                    principal_avatar_url,
                    role,
                    source_invitation_id,
                    granted_by_user_id,
                    updated_at,
                    revoked_at,
                    revoked_by_user_id
                )
                SELECT
                    candidate.id,
                    @ownerUserId,
                    @workspaceId,
                    @scopeRootBoardId,
                    @principalUserId,
                    @principalLogin,
                    @principalAvatarUrl,
                    @role,
                    @sourceInvitationId,
                    @grantedByUserId,
                    NOW(),
                    NULL,
                    NULL
                FROM candidate
                WHERE TRUE
                ON CONFLICT (
                    owner_user_id,
                    workspace_id,
                    scope_root_board_id,
                    principal_user_id
                )
                WHERE revoked_at IS NULL
                DO UPDATE
                SET role = EXCLUDED.role,
                    principal_login = EXCLUDED.principal_login,
                    principal_avatar_url = EXCLUDED.principal_avatar_url,
                    source_invitation_id = COALESCE(EXCLUDED.source_invitation_id, notes_share_grants.source_invitation_id),
                    granted_by_user_id = EXCLUDED.granted_by_user_id,
                    updated_at = NOW(),
                    revoked_at = NULL,
                    revoked_by_user_id = NULL
                RETURNING
                    id,
                    owner_user_id,
                    workspace_id,
                    scope_root_board_id,
                    principal_user_id,
                    principal_login,
                    principal_avatar_url,
                    role,
                    source_invitation_id,
                    granted_by_user_id,
                    created_at,
                    updated_at,
                    revoked_at,
                    revoked_by_user_id,
                    id = (SELECT id FROM candidate) AS was_created
                """,
                database);

            command.Parameters.AddWithValue("ownerUserId", request.OwnerUserId);
            command.Parameters.AddWithValue("workspaceId", request.WorkspaceId);
            command.Parameters.AddWithValue("scopeRootBoardId", request.ScopeRootBoardId);
            command.Parameters.AddWithValue("principalUserId", request.PrincipalUserId);
            command.Parameters.AddWithValue("principalLogin", request.PrincipalLogin);
            command.Parameters.AddWithValue(
                "principalAvatarUrl",
                (object?)request.PrincipalAvatarUrl ?? DBNull.Value);
            command.Parameters.AddWithValue("role", request.Role);
            command.Parameters.AddWithValue(
                "sourceInvitationId",
                (object?)request.SourceInvitationId ?? DBNull.Value);
            command.Parameters.AddWithValue("grantedByUserId", request.GrantedByUserId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new NotesRepositoryUnavailableException(
                    "Failed to upsert notes sharing grant in PostgreSQL.");
            }

            return new NotesShareGrantUpsertResult(ReadShareGrant(reader), reader.GetBoolean(14));
        }
        catch (NpgsqlException exception)
        {
            throw new NotesRepositoryUnavailableException(
                "Failed to upsert notes sharing grant in PostgreSQL.",
                exception);
        }
    }

    public async Task<IReadOnlyList<NotesShareGrantRecord>> ListActiveForScopeAsync(
        long ownerUserId,
        string workspaceId,
        string scopeRootBoardId,
        CancellationToken cancellationToken)
    {
        await using var database = await OpenDatabaseConnectionOrThrow(cancellationToken);

        try
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT
                    id,
                    owner_user_id,
                    workspace_id,
                    scope_root_board_id,
                    principal_user_id,
                    principal_login,
                    principal_avatar_url,
                    role,
                    source_invitation_id,
                    granted_by_user_id,
                    created_at,
                    updated_at,
                    revoked_at,
                    revoked_by_user_id
                FROM notes_share_grants
                WHERE owner_user_id = @ownerUserId
                  AND workspace_id = @workspaceId
                  AND scope_root_board_id = @scopeRootBoardId
                  AND revoked_at IS NULL
                ORDER BY lower(principal_login), principal_user_id
                """,
                database);
            command.Parameters.AddWithValue("ownerUserId", ownerUserId);
            command.Parameters.AddWithValue("workspaceId", workspaceId);
            command.Parameters.AddWithValue("scopeRootBoardId", scopeRootBoardId);

            var results = new List<NotesShareGrantRecord>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                results.Add(ReadShareGrant(reader));
            }

            return results;
        }
        catch (NpgsqlException exception)
        {
            throw new NotesRepositoryUnavailableException(
                "Failed to list notes sharing grants from PostgreSQL.",
                exception);
        }
    }

    public async Task<NotesShareGrantRecord?> RevokeActiveGrantAsync(
        long ownerUserId,
        string workspaceId,
        long grantId,
        long revokedByUserId,
        CancellationToken cancellationToken)
    {
        await using var database = await OpenDatabaseConnectionOrThrow(cancellationToken);

        try
        {
            await using var command = new NpgsqlCommand(
                """
                UPDATE notes_share_grants
                SET revoked_at = NOW(),
                    revoked_by_user_id = @revokedByUserId,
                    updated_at = NOW()
                WHERE id = @grantId
                  AND owner_user_id = @ownerUserId
                  AND workspace_id = @workspaceId
                  AND revoked_at IS NULL
                RETURNING
                    id,
                    owner_user_id,
                    workspace_id,
                    scope_root_board_id,
                    principal_user_id,
                    principal_login,
                    principal_avatar_url,
                    role,
                    source_invitation_id,
                    granted_by_user_id,
                    created_at,
                    updated_at,
                    revoked_at,
                    revoked_by_user_id
                """,
                database);

            command.Parameters.AddWithValue("grantId", grantId);
            command.Parameters.AddWithValue("ownerUserId", ownerUserId);
            command.Parameters.AddWithValue("workspaceId", workspaceId);
            command.Parameters.AddWithValue("revokedByUserId", revokedByUserId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return ReadShareGrant(reader);
        }
        catch (NpgsqlException exception)
        {
            throw new NotesRepositoryUnavailableException(
                "Failed to revoke notes sharing grant in PostgreSQL.",
                exception);
        }
    }

    private static NotesShareGrantRecord ReadShareGrant(NpgsqlDataReader reader)
    {
        return new NotesShareGrantRecord(
            GrantId: reader.GetInt64(0),
            OwnerUserId: reader.GetInt64(1),
            WorkspaceId: reader.GetString(2),
            ScopeRootBoardId: reader.GetString(3),
            PrincipalUserId: reader.GetInt64(4),
            PrincipalLogin: reader.GetString(5),
            PrincipalAvatarUrl: reader.IsDBNull(6) ? null : reader.GetString(6),
            Role: reader.GetString(7),
            SourceInvitationId: reader.IsDBNull(8) ? null : reader.GetInt64(8),
            GrantedByUserId: reader.IsDBNull(9) ? null : reader.GetInt64(9),
            CreatedAt: reader.GetFieldValue<DateTimeOffset>(10),
            UpdatedAt: reader.GetFieldValue<DateTimeOffset>(11),
            RevokedAt: reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
            RevokedByUserId: reader.IsDBNull(13) ? null : reader.GetInt64(13));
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
