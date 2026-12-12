using System.Text.Json;

namespace framework_backend;

public sealed record NotesAssetReference(Guid AssetId, string BoardId, string ItemId, string Kind);

public static class NotesAssetReferences
{
    public static IReadOnlyList<NotesAssetReference> Read(JsonElement document)
    {
        var references = new List<NotesAssetReference>();
        if (document.ValueKind == JsonValueKind.Object && document.TryGetProperty("rootBoard", out var root))
            Visit(root, references, new HashSet<string>(StringComparer.Ordinal));
        return references;
    }

    private static void Visit(JsonElement board, List<NotesAssetReference> references, HashSet<string> visited)
    {
        if (board.ValueKind != JsonValueKind.Object || !board.TryGetProperty("id", out var id) ||
            id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
            throw new NotesAssetException("invalid_asset_reference", "Asset references require valid board IDs.");
        var boardId = id.GetString()!;
        if (!visited.Add(boardId))
            throw new NotesAssetException("invalid_asset_reference", "Asset references require unique board IDs.");
        if (!board.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out var type)) continue;
            var kind = type.ValueKind == JsonValueKind.String ? type.GetString() : null;
            var field = kind == "image" ? "assetId" : kind == "group" ? "backgroundAssetId" : null;
            if (field is not null && item.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null)
            {
                if (value.ValueKind != JsonValueKind.String || !Guid.TryParseExact(value.GetString(), "D", out var assetId) ||
                    assetId == Guid.Empty || !item.TryGetProperty("id", out var itemId) ||
                    itemId.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(itemId.GetString()))
                    throw new NotesAssetException("invalid_asset_reference", "Image/background references require a stable asset UUID and item ID.");
                references.Add(new(assetId, boardId, itemId.GetString()!, field));
            }
            if (kind == "group" && item.TryGetProperty("board", out var child)) Visit(child, references, visited);
        }
    }

    public static bool HasReferenceFields(JsonElement document) =>
        document.ValueKind == JsonValueKind.Object && document.TryGetProperty("rootBoard", out var root) && HasFields(root);

    private static bool HasFields(JsonElement board)
    {
        if (board.ValueKind != JsonValueKind.Object || !board.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String) continue;
            if ((type.GetString() == "image" && item.TryGetProperty("assetId", out _)) ||
                (type.GetString() == "group" && item.TryGetProperty("backgroundAssetId", out _))) return true;
            if (type.GetString() == "group" && item.TryGetProperty("board", out var child) && HasFields(child)) return true;
        }
        return false;
    }
}
