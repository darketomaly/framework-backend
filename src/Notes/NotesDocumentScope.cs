using System.Text.Json;
using System.Text.Json.Nodes;

namespace framework_backend;

public static class NotesDocumentScope
{
    public static bool TryParseDocumentNode(string documentJson, out JsonObject? document)
    {
        document = null;
        try
        {
            var parsedNode = JsonNode.Parse(documentJson);
            if (parsedNode is not JsonObject parsedObject)
            {
                return false;
            }
            document = parsedObject;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryReadRootBoardId(JsonObject document, out string rootBoardId)
    {
        rootBoardId = string.Empty;
        if (!TryGetRootBoard(document, out var rootBoard) ||
            !TryReadBoardId(rootBoard, out var parsedBoardId))
        {
            return false;
        }

        rootBoardId = parsedBoardId;
        return true;
    }

    public static bool TryProjectScopedDocument(
        JsonObject fullDocument,
        string scopeRootBoardId,
        out JsonObject? scopedDocument,
        out IReadOnlyList<string> ancestryBoardIds)
    {
        scopedDocument = null;
        ancestryBoardIds = [];
        if (!TryGetRootBoard(fullDocument, out var rootBoard))
        {
            return false;
        }

        var path = new List<JsonObject>();
        if (!TryFindBoardPath(rootBoard, scopeRootBoardId, path))
        {
            return false;
        }

        var targetBoard = path[^1].DeepClone() as JsonObject;
        if (targetBoard is null)
        {
            return false;
        }

        var pathIds = path
            .Select(board => TryReadBoardId(board, out var boardId) ? boardId : string.Empty)
            .Where(boardId => !string.IsNullOrEmpty(boardId))
            .ToArray();

        var projected = new JsonObject
        {
            ["version"] = fullDocument["version"]?.DeepClone(),
            ["rootBoard"] = targetBoard,
            ["boardPathIds"] = new JsonArray(scopeRootBoardId),
            ["selectedItemIds"] = new JsonArray(),
            ["metadata"] = fullDocument["metadata"]?.DeepClone()
        };
        if (fullDocument["camera"] is JsonNode cameraNode)
        {
            projected["camera"] = cameraNode.DeepClone();
        }

        scopedDocument = projected;
        ancestryBoardIds = pathIds;
        return true;
    }

    public static IReadOnlyList<NotesReadableBoardAncestor> GetReadableAncestors(
        JsonObject fullDocument,
        string scopeRootBoardId,
        IReadOnlyList<string> effectiveScopeRootBoardIds)
    {
        var path = new List<JsonObject>();
        if (!TryGetRootBoard(fullDocument, out var rootBoard) ||
            !TryFindBoardPath(rootBoard, scopeRootBoardId, path))
        {
            throw new InvalidOperationException("The projected board must exist before resolving its ancestors.");
        }

        var scopes = effectiveScopeRootBoardIds.ToHashSet(StringComparer.Ordinal);
        var readable = false;
        var ancestors = new List<NotesReadableBoardAncestor>();
        foreach (var board in path.Take(path.Count - 1))
        {
            if (!TryReadBoardId(board, out var boardId))
                throw new InvalidOperationException("A projected board ancestor has no identity.");
            readable |= scopes.Contains(boardId);
            if (!readable) continue;
            var title = board["title"] is JsonValue titleNode && titleNode.TryGetValue<string>(out var value)
                ? value.Trim()
                : string.Empty;
            ancestors.Add(new(boardId, string.IsNullOrEmpty(title) ? boardId : title));
        }
        return ancestors;
    }

    public static bool TryMergeScopedDocument(
        JsonObject fullDocument,
        string scopeRootBoardId,
        JsonObject scopedDocument,
        out JsonObject? mergedDocument)
    {
        mergedDocument = null;
        if (scopedDocument["rootBoard"] is not JsonObject scopedRootBoard ||
            !TryReadBoardId(scopedRootBoard, out var scopedRootBoardId) ||
            !string.Equals(scopedRootBoardId, scopeRootBoardId, StringComparison.Ordinal))
        {
            return false;
        }

        if (fullDocument.DeepClone() is not JsonObject merged)
        {
            return false;
        }

        if (!TryGetRootBoard(merged, out var mergedRootBoard))
        {
            return false;
        }

        if (!TryReadBoardId(mergedRootBoard, out var mergedRootBoardId))
        {
            return false;
        }

        if (string.Equals(mergedRootBoardId, scopeRootBoardId, StringComparison.Ordinal))
        {
            merged["rootBoard"] = scopedRootBoard.DeepClone();
        }
        else
        {
            var replaced = TryReplaceBoardById(mergedRootBoard, scopeRootBoardId, scopedRootBoard);
            if (!replaced)
            {
                return false;
            }
        }

        if (scopedDocument["metadata"] is JsonObject scopedMetadata &&
            scopedMetadata["updatedAt"] is JsonValue updatedAtValue &&
            updatedAtValue.TryGetValue<string>(out var updatedAt) &&
            DateTimeOffset.TryParse(updatedAt, out _))
        {
            if (merged["metadata"] is not JsonObject mergedMetadata)
            {
                mergedMetadata = new JsonObject();
                merged["metadata"] = mergedMetadata;
            }
            mergedMetadata["updatedAt"] = updatedAt;
        }

        if (scopedDocument["version"] is JsonValue scopedVersion &&
            scopedVersion.TryGetValue<int>(out var incomingVersion) &&
            (!(merged["version"] is JsonValue currentVersion && currentVersion.TryGetValue<int>(out var storedVersion)) ||
                incomingVersion > storedVersion))
        {
            merged["version"] = incomingVersion;
        }

        mergedDocument = merged;
        return true;
    }

    private static bool TryReplaceBoardById(
        JsonObject board,
        string targetBoardId,
        JsonObject replacementBoard)
    {
        if (!TryEnumerateGroupBoardReferences(board, out var groupBoardReferences))
        {
            return false;
        }

        foreach (var groupBoardReference in groupBoardReferences)
        {
            if (!TryReadBoardId(groupBoardReference, out var groupBoardId))
            {
                continue;
            }

            if (string.Equals(groupBoardId, targetBoardId, StringComparison.Ordinal))
            {
                var parentItem = groupBoardReference.Parent as JsonObject;
                if (parentItem is null)
                {
                    continue;
                }

                parentItem["board"] = replacementBoard.DeepClone();
                return true;
            }

            if (TryReplaceBoardById(groupBoardReference, targetBoardId, replacementBoard))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindBoardPath(
        JsonObject board,
        string targetBoardId,
        List<JsonObject> path)
    {
        if (!TryReadBoardId(board, out var boardId))
        {
            return false;
        }

        path.Add(board);
        if (string.Equals(boardId, targetBoardId, StringComparison.Ordinal))
        {
            return true;
        }

        if (TryEnumerateGroupBoardReferences(board, out var childBoards))
        {
            foreach (var childBoard in childBoards)
            {
                if (TryFindBoardPath(childBoard, targetBoardId, path))
                {
                    return true;
                }
            }
        }

        path.RemoveAt(path.Count - 1);
        return false;
    }

    private static bool TryGetRootBoard(JsonObject document, out JsonObject rootBoard)
    {
        rootBoard = null!;
        if (document["rootBoard"] is not JsonObject rootBoardObject)
        {
            return false;
        }

        rootBoard = rootBoardObject;
        return true;
    }

    private static bool TryReadBoardId(JsonObject board, out string boardId)
    {
        boardId = string.Empty;
        if (board["id"] is not JsonValue idNode || !idNode.TryGetValue<string>(out var rawBoardId))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawBoardId))
        {
            return false;
        }

        boardId = rawBoardId.Trim();
        return boardId.Length > 0;
    }

    private static bool TryEnumerateGroupBoardReferences(
        JsonObject board,
        out IReadOnlyList<JsonObject> childBoards)
    {
        childBoards = [];
        if (board["items"] is not JsonArray items)
        {
            return true;
        }

        var parsedChildren = new List<JsonObject>();
        foreach (var itemNode in items)
        {
            if (itemNode is not JsonObject item)
            {
                continue;
            }

            if (item["type"] is not JsonValue typeNode ||
                !typeNode.TryGetValue<string>(out var typeValue) ||
                !string.Equals(typeValue, "group", StringComparison.Ordinal))
            {
                continue;
            }

            if (item["board"] is JsonObject childBoard)
            {
                parsedChildren.Add(childBoard);
            }
        }

        childBoards = parsedChildren;
        return true;
    }
}
