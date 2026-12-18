using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace framework_backend;

public static class NotesSharingRole
{
    public const string Viewer = "viewer";
    public const string Editor = "editor";
}

public static class NotesInvitationStatus
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Revoked = "revoked";
    public const string Expired = "expired";
}

public static class NotesSharingContracts
{
    public const string EffectiveCollaboratorsView = "effective-v1";
    public const string EffectiveCollaboratorsContractVersion = "notes-effective-collaborators.v1";

    private static readonly Regex ScopeRootBoardIdPattern = new(
        "^[a-zA-Z0-9._-]{1,128}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GitHubLoginPattern = new(
        "^[a-zA-Z0-9](?:[a-zA-Z0-9]|-(?!-)){0,37}[a-zA-Z0-9]$|^[a-zA-Z0-9]$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static readonly string[] SharingRoles =
    [
        NotesSharingRole.Viewer,
        NotesSharingRole.Editor
    ];

    public static readonly string[] InvitationStatuses =
    [
        NotesInvitationStatus.Pending,
        NotesInvitationStatus.Accepted,
        NotesInvitationStatus.Revoked,
        NotesInvitationStatus.Expired
    ];

    public static bool TryNormalizeScopeRootBoardId(
        string? rawScopeRootBoardId,
        out string scopeRootBoardId,
        out string errorMessage)
    {
        scopeRootBoardId = string.Empty;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(rawScopeRootBoardId))
        {
            errorMessage = "scopeRootBoardId is required.";
            return false;
        }

        var normalized = rawScopeRootBoardId.Trim();
        if (!ScopeRootBoardIdPattern.IsMatch(normalized))
        {
            errorMessage =
                "scopeRootBoardId must be 1-128 characters and contain only letters, numbers, dots, underscores, or hyphens.";
            return false;
        }

        scopeRootBoardId = normalized;
        return true;
    }

    public static bool TryNormalizeBoardLinkBoardId(
        string? rawBoardId,
        out string boardId,
        out string errorMessage)
    {
        boardId = string.Empty;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(rawBoardId))
        {
            errorMessage = "boardId is required.";
            return false;
        }

        var normalized = rawBoardId.Trim();
        if (!ScopeRootBoardIdPattern.IsMatch(normalized))
        {
            errorMessage =
                "boardId must be 1-128 characters and contain only letters, numbers, dots, underscores, or hyphens.";
            return false;
        }

        boardId = normalized;
        return true;
    }

    public static bool TryNormalizeSharingRole(
        string? rawRole,
        out string role,
        out string errorMessage)
    {
        role = string.Empty;
        errorMessage = string.Empty;
        var normalized = NormalizeLowerInvariant(rawRole);
        if (normalized is NotesSharingRole.Viewer or NotesSharingRole.Editor)
        {
            role = normalized;
            return true;
        }

        errorMessage = "role must be one of: viewer, editor.";
        return false;
    }

    public static bool TryNormalizeInvitationStatus(
        string? rawStatus,
        out string status,
        out string errorMessage)
    {
        status = string.Empty;
        errorMessage = string.Empty;
        var normalized = NormalizeLowerInvariant(rawStatus);
        if (normalized is
            NotesInvitationStatus.Pending or
            NotesInvitationStatus.Accepted or
            NotesInvitationStatus.Revoked or
            NotesInvitationStatus.Expired)
        {
            status = normalized;
            return true;
        }

        errorMessage = "status must be one of: pending, accepted, revoked, expired.";
        return false;
    }

    public static bool TryNormalizeGitHubLogin(
        string? rawLogin,
        out string login,
        out string errorMessage)
    {
        login = string.Empty;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(rawLogin))
        {
            errorMessage = "inviteeLogin is required.";
            return false;
        }

        var normalized = rawLogin.Trim();
        if (normalized.StartsWith('@'))
        {
            normalized = normalized[1..].Trim();
        }

        if (normalized.Length is < 1 or > 39 || !GitHubLoginPattern.IsMatch(normalized))
        {
            errorMessage =
                "inviteeLogin must be a valid GitHub login (1-39 chars, alphanumeric or single hyphens, no leading/trailing/consecutive hyphens).";
            return false;
        }

        login = normalized;
        return true;
    }

    private static string NormalizeLowerInvariant(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Trim().ToLowerInvariant();
}

public sealed record NotesShareScopeDto(
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("scopeRootBoardId")] string ScopeRootBoardId,
    [property: JsonPropertyName("includesDescendants")] bool IncludesDescendants = true);

public sealed record NotesEffectiveAccessDto(
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("isWorkspaceOwner")] bool IsWorkspaceOwner,
    [property: JsonPropertyName("effectiveRole")] string? EffectiveRole,
    [property: JsonPropertyName("canRead")] bool CanRead,
    [property: JsonPropertyName("canEdit")] bool CanEdit,
    [property: JsonPropertyName("effectiveScopes")] IReadOnlyList<NotesShareScopeDto> EffectiveScopes);

public sealed record CreateNotesInvitationRequestDto(
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("scopeRootBoardId")] string ScopeRootBoardId,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("inviteeUserId")] long? InviteeUserId,
    [property: JsonPropertyName("inviteeEmail")] string? InviteeEmail);

public sealed record CreateNotesShareGrantRequestDto(
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("scopeRootBoardId")] string ScopeRootBoardId,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("inviteeLogin")] string InviteeLogin);

public sealed record NotesInvitationDto(
    [property: JsonPropertyName("invitationId")] string InvitationId,
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("scopeRootBoardId")] string ScopeRootBoardId,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("inviterUserId")] long InviterUserId,
    [property: JsonPropertyName("inviteeUserId")] long? InviteeUserId,
    [property: JsonPropertyName("inviteeEmail")] string? InviteeEmail,
    [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("respondedAt")] DateTimeOffset? RespondedAt,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset? ExpiresAt);

public sealed record NotesShareGrantDto(
    [property: JsonPropertyName("grantId")] string GrantId,
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("scopeRootBoardId")] string ScopeRootBoardId,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("principalUserId")] long PrincipalUserId,
    [property: JsonPropertyName("principalLogin")] string? PrincipalLogin,
    [property: JsonPropertyName("principalAvatarUrl")] string? PrincipalAvatarUrl,
    [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("revokedAt")] DateTimeOffset? RevokedAt);

public sealed record ListNotesShareGrantsResponseDto(
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("ownerUserId")] long OwnerUserId,
    [property: JsonPropertyName("boardId")] string BoardId,
    [property: JsonPropertyName("grants")] IReadOnlyList<NotesShareGrantDto> Grants);

public sealed record NotesCollaboratorGrantingScopeDto(
    [property: JsonPropertyName("boardId")] string BoardId,
    [property: JsonPropertyName("boardTitle")] string BoardTitle);

public sealed record NotesEffectiveCollaboratorGrantDto(
    [property: JsonPropertyName("grantId")] string? GrantId,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("isInherited")] bool IsInherited,
    [property: JsonPropertyName("grantingScope")] NotesCollaboratorGrantingScopeDto? GrantingScope,
    [property: JsonPropertyName("canManage")] bool CanManage);

public sealed record NotesEffectiveCollaboratorDto(
    [property: JsonPropertyName("principalUserId")] long PrincipalUserId,
    [property: JsonPropertyName("principalLogin")] string? PrincipalLogin,
    [property: JsonPropertyName("principalAvatarUrl")] string? PrincipalAvatarUrl,
    [property: JsonPropertyName("effectiveRole")] string EffectiveRole,
    [property: JsonPropertyName("grants")] IReadOnlyList<NotesEffectiveCollaboratorGrantDto> Grants);

public sealed record ListNotesEffectiveCollaboratorsResponseDto(
    [property: JsonPropertyName("contractVersion")] string ContractVersion,
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("ownerUserId")] long OwnerUserId,
    [property: JsonPropertyName("boardId")] string BoardId,
    [property: JsonPropertyName("canManageSharing")] bool CanManageSharing,
    [property: JsonPropertyName("collaborators")] IReadOnlyList<NotesEffectiveCollaboratorDto> Collaborators);

public sealed record NotesSharingErrorResponseDto(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("message")] string Message);

public sealed record CreateNotesShareGrantResponseDto(
    [property: JsonPropertyName("grant")] NotesShareGrantDto Grant,
    [property: JsonPropertyName("notification"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    NotesShareGrantNotificationDto? Notification = null);

public sealed record NotesShareGrantNotificationDto(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

public sealed record RevokeNotesShareGrantResponseDto(
    [property: JsonPropertyName("grant")] NotesShareGrantDto Grant);

public sealed record ResolveNotesBoardLinkResponseDto(
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("ownerUserId")] long OwnerUserId,
    [property: JsonPropertyName("boardId")] string BoardId,
    [property: JsonPropertyName("boardTitle")] string BoardTitle);

public sealed record NotesDocumentVersionConflictCurrentDto(
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("version")] long Version,
    [property: JsonPropertyName("updatedAt")] string? UpdatedAt,
    [property: JsonPropertyName("document")] object? Document);

public sealed record NotesDocumentVersionConflictResponseDto(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("current")] NotesDocumentVersionConflictCurrentDto Current);
