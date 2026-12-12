using System.Text.Json;

namespace framework_backend;

public sealed class NotesAssetAuthorization(
    INotesDocumentService documents, INotesShareGrantRepository grants, INotesAuthorizationResolver resolver)
{
    public async Task RequireUploadAsync(NotesAsset asset, long actor, CancellationToken token)
    {
        if (asset.CreatedByUserId != actor)
            throw new NotesAssetException("forbidden", "Only the reserving actor can upload or finalize this asset.", 403);
        if (asset.OwnerUserId == actor) return;
        var current = await documents.GetCurrentAsync(asset.OwnerUserId, asset.WorkspaceId, token);
        if (current is null) throw Denied();
        using var document = Parse(current.DocumentJson);
        var principalGrants = await grants.ListForPrincipalAsync(asset.OwnerUserId, asset.WorkspaceId, actor, token);
        if (!CanAccess(document.RootElement, principalGrants, asset.OwnerUserId, asset.WorkspaceId, actor, asset.UploadBoardId).CanEdit)
            throw Denied();
    }

    public async Task RequireReadAsync(NotesAsset asset, long actor, string boardId, CancellationToken token)
    {
        var current = await documents.GetCurrentAsync(asset.OwnerUserId, asset.WorkspaceId, token);
        if (current is null) throw Denied();
        using var document = Parse(current.DocumentJson);
        if (!NotesAssetReferences.Read(document.RootElement).Any(reference =>
            reference.AssetId == asset.Id && reference.BoardId == boardId)) throw Denied();
        var principalGrants = asset.OwnerUserId == actor ? [] :
            await grants.ListForPrincipalAsync(asset.OwnerUserId, asset.WorkspaceId, actor, token);
        if (!CanAccess(document.RootElement, principalGrants, asset.OwnerUserId, asset.WorkspaceId, actor, boardId).CanRead)
            throw Denied();
    }

    public NotesAccessDecision CanAccess(JsonElement document, IReadOnlyList<NotesShareGrantContext> principalGrants,
        long owner, string workspace, long actor, string boardId) =>
        resolver.ResolveAccess(new(owner, actor, workspace, boardId, document, principalGrants));

    public static JsonDocument Parse(string json)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException exception)
        {
            throw new NotesAssetException("invalid_stored_document", "Stored document is not valid JSON.", 500, exception);
        }
    }

    private static NotesAssetException Denied() =>
        new("forbidden", "The asset is not referenced by a currently accessible board.", 403);
}
