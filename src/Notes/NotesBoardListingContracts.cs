using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;

namespace framework_backend;

public static class NotesBoardListingContracts
{
    public const string ContractVersion = "notes-accessible-boards.v1";
    public const string OwnerRole = "owner";
    public const int DefaultLimit = 50;
    public const int MaximumLimit = 100;
    public const int MaximumQueryLength = 120;
    public const int MaximumCursorLength = 2048;

    public static bool TryParseRequest(
        long actorUserId, string? rawQuery, string? rawLimit, string? rawCursor,
        out NotesBoardListRequest request, out NotesSharingErrorResponseDto? error)
    {
        request = new(string.Empty, DefaultLimit, null);
        error = null;
        var query = rawQuery?.Trim() ?? string.Empty;
        if (query.Length > MaximumQueryLength || rawQuery?.Any(char.IsControl) == true)
        {
            error = new("invalid_query", $"query must be at most {MaximumQueryLength} characters without control characters.");
            return false;
        }

        var limit = DefaultLimit;
        if (rawLimit is not null &&
            (!int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out limit) ||
             limit is < 1 or > MaximumLimit))
        {
            error = new("invalid_limit", $"limit must be an integer between 1 and {MaximumLimit}.");
            return false;
        }

        NotesBoardListPosition? after = null;
        if (rawCursor is not null && !TryReadCursor(rawCursor, actorUserId, query, out after))
        {
            error = new("invalid_cursor", "cursor must be a valid board-list cursor for this user and query.");
            return false;
        }

        request = new(query, limit, after);
        return true;
    }

    public static string CreateCursor(long actorUserId, string query, NotesAccessibleBoardDto board) =>
        WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new CursorPayload(
            1, actorUserId, query, board.OwnerUserId, board.WorkspaceId, board.BoardId)));

    private static bool TryReadCursor(
        string rawCursor, long actorUserId, string query, out NotesBoardListPosition? position)
    {
        position = null;
        if (rawCursor.Length is < 1 or > MaximumCursorLength ||
            rawCursor.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            return false;

        CursorPayload? cursor;
        try
        {
            cursor = JsonSerializer.Deserialize<CursorPayload>(WebEncoders.Base64UrlDecode(rawCursor));
        }
        catch (FormatException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }

        if (cursor is null || cursor.Version != 1 || cursor.UserId != actorUserId ||
            !string.Equals(cursor.Query, query, StringComparison.Ordinal) || cursor.OwnerUserId <= 0 ||
            string.IsNullOrWhiteSpace(cursor.WorkspaceId) ||
            !NotesDocumentContracts.TryNormalizeWorkspaceId(cursor.WorkspaceId, out var workspaceId, out _) ||
            !string.Equals(cursor.WorkspaceId, workspaceId, StringComparison.Ordinal) ||
            !NotesSharingContracts.TryNormalizeBoardLinkBoardId(cursor.BoardId, out var boardId, out _) ||
            !string.Equals(cursor.BoardId, boardId, StringComparison.Ordinal))
            return false;

        position = new(cursor.OwnerUserId, workspaceId, boardId);
        return true;
    }

    private sealed record CursorPayload(
        int Version, long UserId, string? Query, long OwnerUserId, string? WorkspaceId, string? BoardId);
}

public sealed record NotesBoardListPosition(long OwnerUserId, string WorkspaceId, string BoardId);

public sealed record NotesBoardListRequest(string Query, int Limit, NotesBoardListPosition? After);

public sealed record NotesBoardListPage(IReadOnlyList<NotesAccessibleBoardDto> Boards, bool HasMore);

public sealed record NotesBoardActorProfile(string Login, DateTimeOffset IssuedAt);

public sealed record NotesAccessibleBoardAncestorDto(
    [property: JsonPropertyName("boardId")] string BoardId,
    [property: JsonPropertyName("boardTitle")] string BoardTitle,
    [property: JsonPropertyName("effectiveRole")] string EffectiveRole);

public sealed record NotesAccessibleBoardDto(
    [property: JsonPropertyName("ownerUserId")] long OwnerUserId,
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("boardId")] string BoardId,
    [property: JsonPropertyName("boardTitle")] string BoardTitle,
    [property: JsonPropertyName("effectiveRole")] string EffectiveRole,
    [property: JsonPropertyName("ancestors"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<NotesAccessibleBoardAncestorDto>? Ancestors = null,
    [property: JsonPropertyName("ownerLogin")] string? OwnerLogin = null);

public sealed record ListNotesAccessibleBoardsResponseDto(
    [property: JsonPropertyName("contractVersion")] string ContractVersion,
    [property: JsonPropertyName("boards")] IReadOnlyList<NotesAccessibleBoardDto> Boards,
    [property: JsonPropertyName("nextCursor")] string? NextCursor);
