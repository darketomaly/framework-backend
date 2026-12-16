using System.Text.Json;
using System.Text.RegularExpressions;

namespace framework_backend;

public static class NotesDocumentContracts
{
    public const string DefaultWorkspaceId = "default";
    private static readonly Regex WorkspaceIdPattern = new(
        "^[a-zA-Z0-9_-]{1,64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static int ReadSchemaVersion(JsonElement document) =>
        document.ValueKind == JsonValueKind.Object &&
        document.TryGetProperty("version", out var version) &&
        version.ValueKind == JsonValueKind.Number &&
        version.TryGetInt32(out var value) ? value : 0;

    public static bool IsAssetSchemaDowngrade(JsonElement current, JsonElement incoming) =>
        ReadSchemaVersion(current) >= 2 && ReadSchemaVersion(incoming) < 2;

    public static bool TryNormalizeWorkspaceId(
        string? rawWorkspaceId,
        out string workspaceId,
        out string errorMessage)
    {
        workspaceId = DefaultWorkspaceId;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(rawWorkspaceId))
        {
            return true;
        }

        var normalized = rawWorkspaceId.Trim();
        if (!WorkspaceIdPattern.IsMatch(normalized))
        {
            errorMessage =
                "workspaceId must be 1-64 characters and contain only letters, numbers, underscores, or hyphens.";
            return false;
        }

        workspaceId = normalized;
        return true;
    }
}

public sealed class SaveNotesDocumentRequest
{
    public Guid? SaveId { get; init; }
    public string? WorkspaceId { get; init; }
    public long? BaseVersion { get; init; }
    public long? OwnerUserId { get; init; }
    public string? ScopeRootBoardId { get; init; }
    public JsonElement Document { get; init; }
}

public sealed record NotesReadableBoardAncestor(string BoardId, string BoardTitle);
