using Npgsql;
using NpgsqlTypes;
using System.Text.Json;

namespace framework_backend;

public interface INotesBoardListingRepository
{
    Task<NotesBoardListPage> ListAccessibleAsync(
        long actorUserId, NotesBoardListRequest request, CancellationToken cancellationToken,
        NotesBoardActorProfile? actorProfile = null);
}

public sealed class PostgresNotesBoardListingRepository : INotesBoardListingRepository
{
    public async Task<NotesBoardListPage> ListAccessibleAsync(
        long actorUserId, NotesBoardListRequest request, CancellationToken cancellationToken,
        NotesBoardActorProfile? actorProfile = null)
    {
        await using var database = await PostgresConnectionFactory.ConnectAsync(cancellationToken)
            ?? throw new NotesRepositoryUnavailableException(
                "PostgreSQL is unavailable. Ensure DATABASE_URL is configured and reachable.");
        try
        {
            await using var command = new NpgsqlCommand(
                """
                WITH profile_update AS (
                    INSERT INTO notes_board_owner_profiles (github_user_id, login, session_issued_at)
                    SELECT @actorUserId, @actorLogin, @actorIssuedAt
                    WHERE @actorLogin IS NOT NULL
                    ON CONFLICT (github_user_id) DO UPDATE
                    SET login = EXCLUDED.login,
                        session_issued_at = EXCLUDED.session_issued_at,
                        updated_at = NOW()
                    WHERE EXCLUDED.session_issued_at > notes_board_owner_profiles.session_issued_at
                    RETURNING github_user_id, login
                ),
                active_grants AS MATERIALIZED (
                    SELECT grant_row.owner_user_id, grant_row.workspace_id,
                           grant_row.scope_root_board_id, grant_row.role
                    FROM notes_share_grants grant_row
                    JOIN notes_board_index scope
                      ON scope.owner_user_id = grant_row.owner_user_id
                     AND scope.workspace_id = grant_row.workspace_id
                     AND scope.board_id = grant_row.scope_root_board_id
                    LEFT JOIN notes_share_invitations invitation
                      ON invitation.id = grant_row.source_invitation_id
                    WHERE grant_row.principal_user_id = @actorUserId
                      AND grant_row.owner_user_id <> @actorUserId
                      AND grant_row.revoked_at IS NULL
                      AND (grant_row.source_invitation_id IS NULL OR invitation.status = 'accepted')
                ),
                accessible_boards AS MATERIALIZED (
                    SELECT board.owner_user_id, board.workspace_id, board.board_id, board.board_title,
                           board.ancestry_board_ids, 'owner' AS effective_role, 0 AS sort_group
                    FROM notes_board_index board
                    WHERE board.owner_user_id = @actorUserId

                    UNION ALL

                    SELECT board.owner_user_id, board.workspace_id, board.board_id, board.board_title,
                           board.ancestry_board_ids,
                           CASE WHEN bool_or(grant_row.role = 'editor') THEN 'editor' ELSE 'viewer' END,
                           1 AS sort_group
                    FROM active_grants grant_row
                    JOIN notes_board_index board
                      ON board.owner_user_id = grant_row.owner_user_id
                     AND board.workspace_id = grant_row.workspace_id
                     AND grant_row.scope_root_board_id = ANY(board.ancestry_board_ids || board.board_id)
                    GROUP BY board.owner_user_id, board.workspace_id, board.board_id, board.board_title, board.ancestry_board_ids
                ),
                page AS MATERIALIZED (
                    SELECT *
                    FROM accessible_boards
                    WHERE (@query = '' OR strpos(lower(board_title), lower(@query)) > 0)
                      AND (NOT @hasCursor OR
                           (sort_group, owner_user_id, workspace_id COLLATE "C", board_id COLLATE "C") >
                           (@afterSortGroup, @afterOwnerUserId, @afterWorkspaceId COLLATE "C", @afterBoardId COLLATE "C"))
                    ORDER BY sort_group, owner_user_id, workspace_id COLLATE "C", board_id COLLATE "C"
                    LIMIT @fetchLimit
                )
                SELECT page.owner_user_id, page.workspace_id, page.board_id, page.board_title, page.effective_role,
                       COALESCE((
                           SELECT jsonb_agg(jsonb_build_object(
                               'boardId', ancestor.board_id, 'boardTitle', ancestor.board_title,
                               'effectiveRole', ancestor.effective_role) ORDER BY chain.ordinality)
                           FROM unnest(page.ancestry_board_ids) WITH ORDINALITY AS chain(board_id, ordinality)
                           JOIN accessible_boards ancestor
                             ON ancestor.owner_user_id = page.owner_user_id
                            AND ancestor.workspace_id = page.workspace_id
                            AND ancestor.board_id = chain.board_id
                       ), '[]'::jsonb)::text AS ancestors,
                       COALESCE(profile_update.login, owner_profile.login) AS owner_login
                FROM page
                LEFT JOIN profile_update ON profile_update.github_user_id = page.owner_user_id
                LEFT JOIN notes_board_owner_profiles owner_profile ON owner_profile.github_user_id = page.owner_user_id
                ORDER BY page.sort_group, page.owner_user_id, page.workspace_id COLLATE "C", page.board_id COLLATE "C"
                """, database);
            command.Parameters.AddWithValue("actorUserId", actorUserId);
            command.Parameters.AddWithValue("actorLogin", NpgsqlDbType.Text, (object?)actorProfile?.Login ?? DBNull.Value);
            command.Parameters.AddWithValue("actorIssuedAt", actorProfile?.IssuedAt ?? DateTimeOffset.UnixEpoch);
            command.Parameters.AddWithValue("query", request.Query);
            command.Parameters.AddWithValue("hasCursor", request.After is not null);
            command.Parameters.AddWithValue("afterSortGroup", request.After?.OwnerUserId == actorUserId ? 0 : 1);
            command.Parameters.AddWithValue("afterOwnerUserId", request.After?.OwnerUserId ?? 0);
            command.Parameters.AddWithValue("afterWorkspaceId", request.After?.WorkspaceId ?? string.Empty);
            command.Parameters.AddWithValue("afterBoardId", request.After?.BoardId ?? string.Empty);
            command.Parameters.AddWithValue("fetchLimit", request.Limit + 1);

            var boards = new List<NotesAccessibleBoardDto>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                boards.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4),
                    JsonSerializer.Deserialize<NotesAccessibleBoardAncestorDto[]>(reader.GetString(5))
                        ?? throw new NotesRepositoryUnavailableException("Board ancestry metadata is invalid."),
                    reader.IsDBNull(6) ? null : reader.GetString(6)));
            var hasMore = boards.Count > request.Limit;
            if (hasMore) boards.RemoveAt(boards.Count - 1);
            return new(boards, hasMore);
        }
        catch (NpgsqlException exception)
        {
            throw new NotesRepositoryUnavailableException(
                "Failed to list accessible notes boards from PostgreSQL index.", exception);
        }
    }
}
