using System.Text.Json;

namespace framework_backend;

public interface INotesAssetReferenceValidator
{
    Task ValidateAsync(long owner, string workspace, long actor, string? currentJson,
        string incomingJson, CancellationToken token);
}

public sealed class NotesAssetReferenceValidator(
    NotesAssetOptions options, INotesAssetRepository repository, INotesAssetObjectStore storage,
    INotesDocumentService documents, INotesShareGrantRepository grants, NotesAssetAuthorization authorization)
    : INotesAssetReferenceValidator
{
    public async Task ValidateAsync(long owner, string workspace, long actor, string? currentJson,
        string incomingJson, CancellationToken token)
    {
        using var incoming = JsonDocument.Parse(incomingJson);
        if (!NotesAssetReferences.HasReferenceFields(incoming.RootElement)) return;
        var next = NotesAssetReferences.Read(incoming.RootElement);
        if (next.Count == 0) return;
        currentJson ??= (await documents.GetCurrentAsync(owner, workspace, token))?.DocumentJson;
        using var current = currentJson is null ? null : NotesAssetAuthorization.Parse(currentJson);
        var previous = current is null ? [] : NotesAssetReferences.Read(current.RootElement);
        var additions = next.Except(previous).ToArray();
        if (additions.Length == 0) return;
        if (!options.Enabled || !storage.IsConfigured)
            throw new NotesAssetException("asset_storage_not_configured", "Asset references require enabled private storage.", 503);
        var principalGrants = actor == owner ? [] : await grants.ListForPrincipalAsync(owner, workspace, actor, token);
        var assets = new Dictionary<Guid, NotesAsset>();
        foreach (var reference in additions)
        {
            if (!authorization.CanAccess(incoming.RootElement, principalGrants, owner, workspace, actor, reference.BoardId).CanEdit)
                throw new NotesAssetException("forbidden", "Asset destination is not editable.", 403);
            if (!assets.TryGetValue(reference.AssetId, out var asset))
            {
                asset = await repository.GetAsync(reference.AssetId, token)
                    ?? throw new NotesAssetException("invalid_asset_reference", "Referenced asset does not exist.");
                if (asset.OwnerUserId != owner || asset.WorkspaceId != workspace || asset.State != "finalized")
                    throw new NotesAssetException("invalid_asset_reference", "Asset must be finalized in this owner/workspace.");
                if (actor != owner)
                {
                    var readableSource = current is not null && previous.Any(source => source.AssetId == asset.Id &&
                        authorization.CanAccess(current.RootElement, principalGrants, owner, workspace, actor, source.BoardId).CanRead);
                    if (!readableSource)
                    {
                        if (previous.Any(source => source.AssetId == asset.Id))
                            throw new NotesAssetException("forbidden", "Existing asset references are not currently readable.", 403);
                        await authorization.RequireUploadAsync(asset, actor, token);
                    }
                }
                assets.Add(reference.AssetId, asset);
            }
        }
    }
}
