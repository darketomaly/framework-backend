using Npgsql;

namespace framework_backend;

public interface INotesBoardLinkRepository
{
    Task<IReadOnlyList<NotesBoardLinkIndexRecord>> ListByBoardIdAsync(
        string boardId,
        CancellationToken cancellationToken);
}

public sealed record NotesBoardLinkIndexRecord(
    long OwnerUserId,
    string WorkspaceId,
    string BoardId,
    string BoardTitle,
    DateTimeOffset SourceDocumentUpdatedAt,
    int Depth);

public sealed class PostgresNotesBoardLinkRepository : INotesBoardLinkRepository
{
    public async Task<IReadOnlyList<NotesBoardLinkIndexRecord>> ListByBoardIdAsync(
        string boardId,
        CancellationToken cancellationToken)
    {
        await using var database = await OpenDatabaseConnectionOrThrow(cancellationToken);

        try
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT owner_user_id,
                       workspace_id,
                       board_id,
                       board_title,
                       source_document_updated_at,
                       depth
                FROM notes_board_index
                WHERE board_id = @boardId
                ORDER BY source_document_updated_at DESC,
                         owner_user_id,
                         workspace_id
                LIMIT 2
                """,
                database);
            command.Parameters.AddWithValue("boardId", boardId);

            var results = new List<NotesBoardLinkIndexRecord>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                results.Add(new NotesBoardLinkIndexRecord(
                    OwnerUserId: reader.GetInt64(0),
                    WorkspaceId: reader.GetString(1),
                    BoardId: reader.GetString(2),
                    BoardTitle: reader.GetString(3),
                    SourceDocumentUpdatedAt: reader.GetFieldValue<DateTimeOffset>(4),
                    Depth: reader.GetInt32(5)));
            }

            return results;
        }
        catch (NpgsqlException exception)
        {
            throw new NotesRepositoryUnavailableException(
                "Failed to resolve notes board link from PostgreSQL index.",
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
