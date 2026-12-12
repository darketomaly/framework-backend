namespace framework_backend;

public sealed class NotesAssetService(
    NotesAssetOptions options, INotesAssetRepository repository, INotesAssetObjectStore storage,
    NotesAssetAuthorization authorization, NotesAssetWorkLimiter limiter, TimeProvider clock)
{
    public int DeadlineSeconds => options.DeadlineSeconds;
    public int MaxBytes => options.MaxBytes;
    public IDisposable Enter(long actor, bool write)
    {
        EnsureConfigured();
        return limiter.Enter(actor, write);
    }

    public void EnsureConfigured()
    {
        if (!options.Enabled || !storage.IsConfigured)
            throw new NotesAssetException("asset_storage_not_configured", "Private asset storage has not been enabled and configured.", 503);
    }

    public async Task<NotesAsset> CreateAsync(CreateNotesAssetRequest request, long actor, CancellationToken token)
    {
        if (request.AssetId == Guid.Empty || request.OwnerUserId is <= 0)
            throw new NotesAssetException("invalid_asset_identity", "assetId must be a nonempty UUID and ownerUserId must be positive.");
        if (!NotesDocumentContracts.TryNormalizeWorkspaceId(request.WorkspaceId, out var workspace, out var workspaceError))
            throw new NotesAssetException("invalid_workspace_id", workspaceError);
        if (!NotesSharingContracts.TryNormalizeScopeRootBoardId(request.BoardId, out var board, out var boardError))
            throw new NotesAssetException("invalid_board_id", boardError);
        var type = request.ContentType?.Trim().ToLowerInvariant();
        if (type is null || !options.ContentTypes.Contains(type, StringComparer.Ordinal))
            throw new NotesAssetException("invalid_asset_type", "Only configured PNG, JPEG, WebP or GIF raster images are accepted.", 415);
        if (request.ByteLength < 1 || request.ByteLength > options.MaxBytes)
            throw new NotesAssetException("invalid_asset_length", $"Asset size must be between 1 and {options.MaxBytes} bytes.", 413);
        if (request.Sha256 is null || request.Sha256.Length != 64 || !request.Sha256.All(Uri.IsHexDigit))
            throw new NotesAssetException("invalid_asset_sha256", "sha256 must contain 64 hexadecimal characters.");
        var now = clock.GetUtcNow();
        var candidate = new NotesAsset(request.AssetId, request.OwnerUserId ?? actor, workspace, actor,
            board, type, request.ByteLength, request.Sha256.ToLowerInvariant(), "pending", null, null,
            now, now.AddHours(options.UploadLifetimeHours));
        await authorization.RequireUploadAsync(candidate, actor, token);
        var asset = await repository.ReserveAsync(candidate, options.MaxOwnerBytes, options.MaxPendingPerActor, token);
        EnsureNotExpired(asset);
        return asset;
    }

    public async Task<NotesAsset> UploadAsync(Guid id, long actor, string? type, long? length, Stream body, CancellationToken token)
    {
        var asset = await GetAsync(id, token);
        await authorization.RequireUploadAsync(asset, actor, token);
        EnsureNotExpired(asset);
        if (type?.Split(';')[0].Trim().ToLowerInvariant() != asset.ContentType)
            throw new NotesAssetException("invalid_asset_type", "Upload Content-Type must match the reserved image type.", 415);
        if (length.HasValue && length.Value != asset.ByteLength)
            throw new NotesAssetException("invalid_asset_length", "Upload Content-Length must match the reserved size.");
        var bytes = await NotesAssetValidation.ReadBoundedAsync(body, asset.ByteLength, token);
        var dimensions = await NotesAssetValidation.ValidateImageAsync(asset, bytes, options, token);
        if (asset.State == "finalized") return asset;
        await storage.PutAsync(asset, bytes, token);
        await authorization.RequireUploadAsync(asset, actor, token);
        return await repository.SetUploadedAsync(id, dimensions.Width, dimensions.Height, token);
    }

    public async Task<NotesAsset> FinalizeAsync(Guid id, long actor, CancellationToken token)
    {
        var asset = await GetAsync(id, token);
        await authorization.RequireUploadAsync(asset, actor, token);
        EnsureNotExpired(asset);
        if (asset.State == "finalized") return asset;
        if (asset.State != "uploaded")
            throw new NotesAssetException("asset_upload_incomplete", "Upload must complete before finalization.", 409);
        var bytes = await storage.ReadAsync(asset, token);
        VerifyStoredIdentity(asset, bytes);
        await NotesAssetValidation.ValidateImageAsync(asset, bytes, options, token);
        await authorization.RequireUploadAsync(asset, actor, token);
        var finalized = await repository.FinalizeAsync(id, token);
        if (finalized.State != "finalized")
            throw new NotesAssetException("asset_upload_incomplete", "Asset finalization did not commit.", 409);
        return finalized;
    }

    public async Task<NotesAsset> MetadataAsync(Guid id, long actor, string? boardId, CancellationToken token)
    {
        var asset = await GetAsync(id, token);
        if (asset.CreatedByUserId == actor && string.IsNullOrWhiteSpace(boardId))
        {
            await authorization.RequireUploadAsync(asset, actor, token);
            EnsureNotExpired(asset);
        }
        else await authorization.RequireReadAsync(asset, actor, NormalizeBoardId(boardId), token);
        return asset;
    }

    public async Task<(NotesAsset Asset, byte[] Bytes)> ReadAsync(Guid id, long actor, string? boardId, CancellationToken token)
    {
        var asset = await GetAsync(id, token);
        if (asset.State != "finalized")
            throw new NotesAssetException("asset_not_ready", "Only finalized assets can be read.", 409);
        await authorization.RequireReadAsync(asset, actor, NormalizeBoardId(boardId), token);
        var bytes = await storage.ReadAsync(asset, token);
        VerifyStoredIdentity(asset, bytes);
        await authorization.RequireReadAsync(asset, actor, NormalizeBoardId(boardId), token);
        return (asset, bytes);
    }

    private async Task<NotesAsset> GetAsync(Guid id, CancellationToken token) =>
        await repository.GetAsync(id, token)
        ?? throw new NotesAssetException("asset_not_found", "Asset does not exist.", 404);

    private void EnsureNotExpired(NotesAsset asset)
    {
        if (asset.State != "finalized" && asset.ExpiresAt <= clock.GetUtcNow())
            throw new NotesAssetException("asset_upload_expired", "Upload reservation has expired. Create a new asset identity.", 410);
    }

    private static void VerifyStoredIdentity(NotesAsset asset, byte[] bytes)
    {
        try { NotesAssetValidation.VerifyIdentity(asset, bytes); }
        catch (NotesAssetException exception) when (exception.Code == "asset_identity_mismatch")
        {
            throw new NotesAssetException("asset_integrity_error", "Retained object bytes do not match the asset identity.", 503, exception);
        }
    }

    private static string NormalizeBoardId(string? value) =>
        NotesSharingContracts.TryNormalizeScopeRootBoardId(value, out var board, out var error)
            ? board : throw new NotesAssetException("invalid_board_id", error);
}
