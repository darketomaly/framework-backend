using System.Text.Json.Serialization;

namespace framework_backend;

public sealed record CreateNotesAssetRequest(
    Guid AssetId, string? WorkspaceId, long? OwnerUserId, string BoardId,
    string ContentType, long ByteLength, string Sha256);

public sealed record NotesAsset(
    Guid Id, long OwnerUserId, string WorkspaceId, long CreatedByUserId, string UploadBoardId,
    string ContentType, long ByteLength, string Sha256, string State,
    int? Width, int? Height, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

public sealed record NotesAssetDto(
    [property: JsonPropertyName("assetId")] Guid AssetId,
    [property: JsonPropertyName("ownerUserId")] long OwnerUserId,
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("contentType")] string ContentType,
    [property: JsonPropertyName("byteLength")] long ByteLength,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("width")] int? Width,
    [property: JsonPropertyName("height")] int? Height,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset? ExpiresAt);

public sealed record NotesAssetResponse(
    [property: JsonPropertyName("contractVersion")] string ContractVersion,
    [property: JsonPropertyName("asset")] NotesAssetDto Asset);

public sealed record NotesAssetError(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("message")] string Message);

public sealed class NotesAssetException(string code, string message, int status = 400, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}

public static class NotesAssetContracts
{
    public const string Version = "notes-assets.v1";

    public static NotesAssetResponse ToResponse(NotesAsset asset) => new(Version, new(
        asset.Id, asset.OwnerUserId, asset.WorkspaceId, asset.ContentType, asset.ByteLength,
        asset.Sha256, asset.State, asset.Width, asset.Height,
        asset.State == "finalized" ? null : asset.ExpiresAt));

    public static bool SameIdentity(NotesAsset left, NotesAsset right) =>
        left.Id == right.Id && left.OwnerUserId == right.OwnerUserId &&
        left.WorkspaceId == right.WorkspaceId && left.CreatedByUserId == right.CreatedByUserId &&
        left.UploadBoardId == right.UploadBoardId && left.ContentType == right.ContentType &&
        left.ByteLength == right.ByteLength && left.Sha256 == right.Sha256;
}
