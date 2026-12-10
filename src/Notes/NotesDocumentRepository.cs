using Npgsql;

namespace framework_backend;

public sealed class NotesRepositoryUnavailableException : Exception
{
    public NotesRepositoryUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed record NotesDocumentSnapshot(
    string WorkspaceId,
    long Version,
    string DocumentJson,
    DateTimeOffset UpdatedAt,
    NotesDocumentSaveIdentity? SaveIdentity = null);

public sealed record NotesDocumentSaveIdentity(Guid SaveId, long ActorUserId, string Fingerprint);

public interface INotesDocumentRepository
{
    Task<NotesDocumentSnapshot?> GetAsync(long userId, string workspaceId, CancellationToken cancellationToken);
    Task<NotesDocumentSnapshot?> InsertInitialAsync(
        long userId,
        string workspaceId,
        string documentJson,
        CancellationToken cancellationToken,
        NotesDocumentSaveIdentity? saveIdentity = null);
    Task<NotesDocumentSnapshot?> UpdateIfVersionMatchesAsync(
        long userId,
        string workspaceId,
        long expectedVersion,
        string documentJson,
        CancellationToken cancellationToken,
        NotesDocumentSaveIdentity? saveIdentity = null);
}

public sealed class PostgresNotesDocumentRepository : INotesDocumentRepository
{
    private const string TableName = "notes_documents";
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _isSchemaEnsured;

    public async Task<NotesDocumentSnapshot?> GetAsync(
        long userId,
        string workspaceId,
        CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var database = await OpenDatabaseConnectionOrThrow(cancellationToken);

        try
        {
            await using var command = new NpgsqlCommand(
                $"""
                 SELECT version, document::text, updated_at, save_id, save_actor_user_id, save_fingerprint
                 FROM {TableName}
                 WHERE user_id = @userId AND workspace_id = @workspaceId
                 LIMIT 1
                 """,
                database);
            command.Parameters.AddWithValue("userId", userId);
            command.Parameters.AddWithValue("workspaceId", workspaceId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return ReadSnapshot(reader, workspaceId);
        }
        catch (NpgsqlException exception)
        {
            throw new NotesRepositoryUnavailableException(
                "Failed to load notes document from PostgreSQL.",
                exception);
        }
    }

    public async Task<NotesDocumentSnapshot?> InsertInitialAsync(
        long userId,
        string workspaceId,
        string documentJson,
        CancellationToken cancellationToken,
        NotesDocumentSaveIdentity? saveIdentity = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var database = await OpenDatabaseConnectionOrThrow(cancellationToken);

        try
        {
            await using var command = new NpgsqlCommand(
                $"""
                 INSERT INTO {TableName} (user_id, workspace_id, version, document, updated_at, created_at,
                     save_id, save_actor_user_id, save_fingerprint)
                 VALUES (@userId, @workspaceId, 1, CAST(@documentJson AS jsonb), NOW(), NOW(),
                     @saveId, @saveActorUserId, @saveFingerprint)
                 ON CONFLICT (user_id, workspace_id) DO NOTHING
                 RETURNING version, document::text, updated_at, save_id, save_actor_user_id, save_fingerprint
                 """,
                database);
            command.Parameters.AddWithValue("userId", userId);
            command.Parameters.AddWithValue("workspaceId", workspaceId);
            command.Parameters.AddWithValue("documentJson", documentJson);
            AddSaveIdentityParameters(command, saveIdentity);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return ReadSnapshot(reader, workspaceId);
        }
        catch (NpgsqlException exception)
        {
            throw new NotesRepositoryUnavailableException(
                "Failed to create notes document in PostgreSQL.",
                exception);
        }
    }

    public async Task<NotesDocumentSnapshot?> UpdateIfVersionMatchesAsync(
        long userId,
        string workspaceId,
        long expectedVersion,
        string documentJson,
        CancellationToken cancellationToken,
        NotesDocumentSaveIdentity? saveIdentity = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var database = await OpenDatabaseConnectionOrThrow(cancellationToken);

        try
        {
            await using var command = new NpgsqlCommand(
                $"""
                 UPDATE {TableName}
                 SET version = version + 1,
                     document = CAST(@documentJson AS jsonb),
                     updated_at = NOW(),
                     save_id = @saveId,
                     save_actor_user_id = @saveActorUserId,
                     save_fingerprint = @saveFingerprint
                 WHERE user_id = @userId
                   AND workspace_id = @workspaceId
                   AND version = @expectedVersion
                 RETURNING version, document::text, updated_at, save_id, save_actor_user_id, save_fingerprint
                 """,
                database);
            command.Parameters.AddWithValue("userId", userId);
            command.Parameters.AddWithValue("workspaceId", workspaceId);
            command.Parameters.AddWithValue("expectedVersion", expectedVersion);
            command.Parameters.AddWithValue("documentJson", documentJson);
            AddSaveIdentityParameters(command, saveIdentity);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return ReadSnapshot(reader, workspaceId);
        }
        catch (NpgsqlException exception)
        {
            throw new NotesRepositoryUnavailableException(
                "Failed to update notes document in PostgreSQL.",
                exception);
        }
    }

    private static NotesDocumentSnapshot ReadSnapshot(
        NpgsqlDataReader reader,
        string workspaceId)
    {
        var version = reader.GetInt64(0);
        var documentJson = reader.GetString(1);
        var updatedAt = reader.GetFieldValue<DateTimeOffset>(2);
        var saveIdentity = reader.IsDBNull(3) || reader.IsDBNull(4) || reader.IsDBNull(5)
            ? null
            : new NotesDocumentSaveIdentity(reader.GetGuid(3), reader.GetInt64(4), reader.GetString(5));
        return new NotesDocumentSnapshot(workspaceId, version, documentJson, updatedAt, saveIdentity);
    }

    private static void AddSaveIdentityParameters(NpgsqlCommand command, NotesDocumentSaveIdentity? identity)
    {
        command.Parameters.AddWithValue("saveId", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)identity?.SaveId ?? DBNull.Value);
        command.Parameters.AddWithValue("saveActorUserId", NpgsqlTypes.NpgsqlDbType.Bigint, (object?)identity?.ActorUserId ?? DBNull.Value);
        command.Parameters.AddWithValue("saveFingerprint", NpgsqlTypes.NpgsqlDbType.Text, (object?)identity?.Fingerprint ?? DBNull.Value);
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_isSchemaEnsured)
        {
            return;
        }

        await _schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (_isSchemaEnsured)
            {
                return;
            }

            await using var database = await OpenDatabaseConnectionOrThrow(cancellationToken);
            await using var command = new NpgsqlCommand(
                $"""
                 CREATE TABLE IF NOT EXISTS {TableName} (
                     user_id BIGINT NOT NULL,
                     workspace_id TEXT NOT NULL,
                     version BIGINT NOT NULL CHECK (version > 0),
                     document JSONB NOT NULL,
                     updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                     created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                     PRIMARY KEY (user_id, workspace_id)
                 );

                 CREATE INDEX IF NOT EXISTS idx_{TableName}_updated_at
                     ON {TableName} (updated_at DESC);

                 ALTER TABLE {TableName} ADD COLUMN IF NOT EXISTS save_id UUID;
                 ALTER TABLE {TableName} ADD COLUMN IF NOT EXISTS save_actor_user_id BIGINT;
                 ALTER TABLE {TableName} ADD COLUMN IF NOT EXISTS save_fingerprint TEXT;
                 """,
                database);
            await command.ExecuteNonQueryAsync(cancellationToken);

            _isSchemaEnsured = true;
        }
        catch (NpgsqlException exception)
        {
            throw new NotesRepositoryUnavailableException(
                "Failed to ensure notes_documents schema.",
                exception);
        }
        finally
        {
            _schemaLock.Release();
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
