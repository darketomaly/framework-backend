using Npgsql;

namespace framework_backend;

public interface INotesAssetRepository
{
    Task<NotesAsset?> GetAsync(Guid id, CancellationToken token);
    Task<NotesAsset> ReserveAsync(NotesAsset asset, long maxOwnerBytes, int maxPending, CancellationToken token);
    Task<NotesAsset> SetUploadedAsync(Guid id, int width, int height, CancellationToken token);
    Task<NotesAsset> FinalizeAsync(Guid id, CancellationToken token);
}

public sealed class PostgresNotesAssetRepository : INotesAssetRepository
{
    private const string Columns = "asset_id, owner_user_id, workspace_id, created_by_user_id, upload_board_id, " +
        "content_type, byte_length, sha256, state, width, height, created_at, expires_at";
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _ready;

    public async Task<NotesAsset?> GetAsync(Guid id, CancellationToken token)
    {
        await EnsureSchemaAsync(token);
        await using var db = await ConnectAsync(token);
        try { return await GetAsync(db, null, id, token); }
        catch (NpgsqlException exception) { throw Unavailable(exception); }
    }

    public async Task<NotesAsset> ReserveAsync(NotesAsset asset, long maxOwnerBytes, int maxPending, CancellationToken token)
    {
        await EnsureSchemaAsync(token);
        await using var db = await ConnectAsync(token);
        try
        {
            await using var transaction = await db.BeginTransactionAsync(token);
            await using (var gate = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended(@workspace, @owner))", db, transaction))
            {
                gate.Parameters.AddWithValue("workspace", asset.WorkspaceId);
                gate.Parameters.AddWithValue("owner", asset.OwnerUserId);
                await gate.ExecuteNonQueryAsync(token);
            }
            var existing = await GetAsync(db, transaction, asset.Id, token);
            if (existing is not null)
            {
                CheckIdentity(existing, asset);
                await transaction.CommitAsync(token);
                return existing;
            }
            await using (var quota = new NpgsqlCommand(
                """
                SELECT COALESCE(SUM(byte_length), 0)::bigint,
                    COUNT(*) FILTER (WHERE created_by_user_id = @actor AND state <> 'finalized' AND expires_at > NOW())
                FROM notes_assets WHERE owner_user_id = @owner AND workspace_id = @workspace
                """, db, transaction))
            {
                quota.Parameters.AddWithValue("owner", asset.OwnerUserId);
                quota.Parameters.AddWithValue("workspace", asset.WorkspaceId);
                quota.Parameters.AddWithValue("actor", asset.CreatedByUserId);
                await using var reader = await quota.ExecuteReaderAsync(token);
                await reader.ReadAsync(token);
                if (reader.GetInt64(0) > maxOwnerBytes - asset.ByteLength || reader.GetInt64(1) >= maxPending)
                    throw new NotesAssetException("asset_quota_exceeded", "Retained asset or pending-upload quota is exceeded.", 409);
            }
            await using var insert = new NpgsqlCommand(
                $"""
                INSERT INTO notes_assets ({Columns})
                VALUES (@id, @owner, @workspace, @actor, @board, @type, @length, @sha, 'pending', NULL, NULL, @created, @expires)
                ON CONFLICT (asset_id) DO NOTHING
                """, db, transaction);
            insert.Parameters.AddWithValue("id", asset.Id);
            insert.Parameters.AddWithValue("owner", asset.OwnerUserId);
            insert.Parameters.AddWithValue("workspace", asset.WorkspaceId);
            insert.Parameters.AddWithValue("actor", asset.CreatedByUserId);
            insert.Parameters.AddWithValue("board", asset.UploadBoardId);
            insert.Parameters.AddWithValue("type", asset.ContentType);
            insert.Parameters.AddWithValue("length", asset.ByteLength);
            insert.Parameters.AddWithValue("sha", asset.Sha256);
            insert.Parameters.AddWithValue("created", asset.CreatedAt);
            insert.Parameters.AddWithValue("expires", asset.ExpiresAt);
            await insert.ExecuteNonQueryAsync(token);
            var result = await GetAsync(db, transaction, asset.Id, token)
                ?? throw new NotesAssetException("asset_metadata_unavailable", "Asset reservation did not persist.", 503);
            CheckIdentity(result, asset);
            await transaction.CommitAsync(token);
            return result;
        }
        catch (NpgsqlException exception) { throw Unavailable(exception); }
    }

    public Task<NotesAsset> SetUploadedAsync(Guid id, int width, int height, CancellationToken token) =>
        UpdateAsync(id, "state = 'uploaded', width = @width, height = @height", "state <> 'finalized'", width, height, token);

    public Task<NotesAsset> FinalizeAsync(Guid id, CancellationToken token) =>
        UpdateAsync(id, "state = 'finalized'", "state = 'uploaded'", 0, 0, token);

    private async Task<NotesAsset> UpdateAsync(Guid id, string assignments, string condition, int width, int height, CancellationToken token)
    {
        await EnsureSchemaAsync(token);
        await using var db = await ConnectAsync(token);
        try
        {
            await using var command = new NpgsqlCommand(
                $"UPDATE notes_assets SET {assignments} WHERE asset_id = @id AND {condition}", db);
            command.Parameters.AddWithValue("id", id);
            if (assignments.Contains("@width", StringComparison.Ordinal))
            {
                command.Parameters.AddWithValue("width", width);
                command.Parameters.AddWithValue("height", height);
            }
            await command.ExecuteNonQueryAsync(token);
            return await GetAsync(db, null, id, token)
                ?? throw new NotesAssetException("asset_not_found", "Asset does not exist.", 404);
        }
        catch (NpgsqlException exception) { throw Unavailable(exception); }
    }

    private static async Task<NotesAsset?> GetAsync(NpgsqlConnection db, NpgsqlTransaction? transaction, Guid id, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM notes_assets WHERE asset_id = @id", db, transaction);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        return new(reader.GetGuid(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt64(3),
            reader.GetString(4), reader.GetString(5), reader.GetInt64(6), reader.GetString(7), reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9), reader.IsDBNull(10) ? null : reader.GetInt32(10),
            reader.GetFieldValue<DateTimeOffset>(11), reader.GetFieldValue<DateTimeOffset>(12));
    }

    private static void CheckIdentity(NotesAsset existing, NotesAsset requested)
    {
        if (!NotesAssetContracts.SameIdentity(existing, requested))
            throw new NotesAssetException("asset_identity_conflict", "Asset ID is already bound to a different upload identity.", 409);
    }

    private async Task EnsureSchemaAsync(CancellationToken token)
    {
        if (_ready) return;
        await _schemaLock.WaitAsync(token);
        try
        {
            if (_ready) return;
            await using var db = await ConnectAsync(token);
            await using var resource = typeof(PostgresNotesAssetRepository).Assembly
                .GetManifestResourceStream("framework_backend.NotesAssetsSchema.sql")
                ?? throw new InvalidOperationException("Embedded asset migration is missing.");
            using var text = new StreamReader(resource);
            await using var command = new NpgsqlCommand(await text.ReadToEndAsync(token), db);
            await command.ExecuteNonQueryAsync(token);
            _ready = true;
        }
        catch (NpgsqlException exception) { throw Unavailable(exception); }
        finally { _schemaLock.Release(); }
    }

    private static async Task<NpgsqlConnection> ConnectAsync(CancellationToken token) =>
        await PostgresConnectionFactory.ConnectAsync(token)
        ?? throw new NotesRepositoryUnavailableException("PostgreSQL is not configured for Notes assets.");

    private static NotesRepositoryUnavailableException Unavailable(Exception exception) =>
        new("Notes asset metadata is unavailable.", exception);
}
