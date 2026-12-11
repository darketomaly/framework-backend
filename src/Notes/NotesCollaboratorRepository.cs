using Npgsql;

namespace framework_backend;

public interface INotesCollaboratorRepository
{
    Task<NotesCollaboratorListing> GetForBoardAsync(
        long ownerUserId, string workspaceId, string boardId, long actorUserId,
        CancellationToken cancellationToken);
}

public sealed record NotesCollaboratorGrant(
    long GrantId,
    string ScopeRootBoardId,
    long PrincipalUserId,
    string? PrincipalLogin,
    string? PrincipalAvatarUrl,
    string Role,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? ReadableScopeTitle);

public sealed record NotesCollaboratorListing(
    bool DocumentExists,
    bool BoardExists,
    bool CanRead,
    IReadOnlyList<NotesCollaboratorGrant> Grants);

public sealed class PostgresNotesCollaboratorRepository : INotesCollaboratorRepository
{
    public async Task<NotesCollaboratorListing> GetForBoardAsync(
        long ownerUserId, string workspaceId, string boardId, long actorUserId,
        CancellationToken cancellationToken)
    {
        await using var database = await PostgresConnectionFactory.ConnectAsync(cancellationToken)
            ?? throw new NotesRepositoryUnavailableException(
                "PostgreSQL is unavailable. Ensure DATABASE_URL is configured and reachable.");
        try
        {
            // One statement keeps ancestry, access and profiles in the same committed snapshot.
            await using var command = new NpgsqlCommand(
                """
                WITH target_board AS MATERIALIZED (
                    SELECT board_id, ancestry_board_ids
                    FROM notes_board_index
                    WHERE owner_user_id = @ownerUserId
                      AND workspace_id = @workspaceId
                      AND board_id = @boardId
                ),
                active_grants AS MATERIALIZED (
                    SELECT g.id, g.scope_root_board_id, g.principal_user_id,
                           g.principal_login, g.principal_avatar_url, g.role,
                           g.created_at, g.updated_at,
                           scope.board_title, scope.depth
                    FROM target_board b
                    JOIN notes_share_grants g
                      ON g.owner_user_id = @ownerUserId
                     AND g.workspace_id = @workspaceId
                     AND g.scope_root_board_id = ANY(b.ancestry_board_ids || b.board_id)
                    JOIN notes_board_index scope
                      ON scope.owner_user_id = g.owner_user_id
                     AND scope.workspace_id = g.workspace_id
                     AND scope.board_id = g.scope_root_board_id
                    LEFT JOIN notes_share_invitations i ON i.id = g.source_invitation_id
                    WHERE g.revoked_at IS NULL
                      AND (g.source_invitation_id IS NULL OR i.status = 'accepted')
                ),
                access AS (
                    SELECT EXISTS (
                               SELECT 1 FROM notes_documents
                               WHERE user_id = @ownerUserId AND workspace_id = @workspaceId
                           ) AS document_exists,
                           EXISTS (SELECT 1 FROM target_board) AS board_exists,
                           EXISTS (SELECT 1 FROM target_board) AND (
                               @actorUserId = @ownerUserId OR EXISTS (
                                   SELECT 1 FROM active_grants WHERE principal_user_id = @actorUserId
                               )
                           ) AS can_read,
                           (SELECT min(depth) FROM active_grants
                            WHERE principal_user_id = @actorUserId) AS readable_depth
                )
                SELECT g.id, g.scope_root_board_id, g.principal_user_id,
                       g.principal_login, g.principal_avatar_url, g.role,
                       g.created_at, g.updated_at,
                       CASE WHEN @actorUserId = @ownerUserId OR g.depth >= a.readable_depth
                            THEN g.board_title END AS readable_scope_title,
                       a.document_exists, a.board_exists, a.can_read
                FROM access a
                LEFT JOIN active_grants g ON a.can_read
                ORDER BY lower(g.principal_login), g.principal_user_id, g.id
                """, database);
            command.Parameters.AddWithValue("ownerUserId", ownerUserId);
            command.Parameters.AddWithValue("workspaceId", workspaceId);
            command.Parameters.AddWithValue("boardId", boardId);
            command.Parameters.AddWithValue("actorUserId", actorUserId);

            var grants = new List<NotesCollaboratorGrant>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new NotesRepositoryUnavailableException("The collaborator query returned no access result.");
            var documentExists = reader.GetBoolean(9);
            var boardExists = reader.GetBoolean(10);
            var canRead = reader.GetBoolean(11);
            do
            {
                if (!reader.IsDBNull(0))
                {
                    grants.Add(new NotesCollaboratorGrant(
                        GrantId: reader.GetInt64(0),
                        ScopeRootBoardId: reader.GetString(1),
                        PrincipalUserId: reader.GetInt64(2),
                        PrincipalLogin: reader.IsDBNull(3) ? null : reader.GetString(3),
                        PrincipalAvatarUrl: reader.IsDBNull(4) ? null : reader.GetString(4),
                        Role: reader.GetString(5),
                        CreatedAt: reader.GetFieldValue<DateTimeOffset>(6),
                        UpdatedAt: reader.GetFieldValue<DateTimeOffset>(7),
                        ReadableScopeTitle: reader.IsDBNull(8) ? null : reader.GetString(8)));
                }
            } while (await reader.ReadAsync(cancellationToken));

            return new NotesCollaboratorListing(documentExists, boardExists, canRead, grants);
        }
        catch (NpgsqlException exception)
        {
            throw new NotesRepositoryUnavailableException(
                "Failed to read indexed notes collaborators from PostgreSQL.", exception);
        }
    }
}
