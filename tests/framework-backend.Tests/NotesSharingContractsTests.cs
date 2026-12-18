using System.Text.Json;
using Xunit;

namespace framework_backend.Tests;

public sealed class NotesSharingContractsTests
{
    [Fact]
    public void TryNormalizeScopeRootBoardId_TrimsAndAcceptsValidBoardId()
    {
        var parsed = NotesSharingContracts.TryNormalizeScopeRootBoardId(
            "  d95afe4c-b9d6-4f37-8b78-e49c27555f7e  ",
            out var scopeRootBoardId,
            out var errorMessage);

        Assert.True(parsed);
        Assert.Equal("d95afe4c-b9d6-4f37-8b78-e49c27555f7e", scopeRootBoardId);
        Assert.Equal(string.Empty, errorMessage);
    }

    [Fact]
    public void TryNormalizeScopeRootBoardId_RejectsInvalidCharacters()
    {
        var parsed = NotesSharingContracts.TryNormalizeScopeRootBoardId(
            "board/invalid",
            out var scopeRootBoardId,
            out var errorMessage);

        Assert.False(parsed);
        Assert.Equal(string.Empty, scopeRootBoardId);
        Assert.Equal(
            "scopeRootBoardId must be 1-128 characters and contain only letters, numbers, dots, underscores, or hyphens.",
            errorMessage);
    }

    [Fact]
    public void TryNormalizeBoardLinkBoardId_TrimsAndRejectsInvalidCharacters()
    {
        var parsedValid = NotesSharingContracts.TryNormalizeBoardLinkBoardId(
            "  board-company  ",
            out var boardId,
            out var validErrorMessage);

        Assert.True(parsedValid);
        Assert.Equal("board-company", boardId);
        Assert.Equal(string.Empty, validErrorMessage);

        var parsedInvalid = NotesSharingContracts.TryNormalizeBoardLinkBoardId(
            "board/invalid",
            out var invalidBoardId,
            out var invalidErrorMessage);

        Assert.False(parsedInvalid);
        Assert.Equal(string.Empty, invalidBoardId);
        Assert.Equal(
            "boardId must be 1-128 characters and contain only letters, numbers, dots, underscores, or hyphens.",
            invalidErrorMessage);
    }

    [Fact]
    public void TryNormalizeSharingRole_NormalizesCaseAndWhitespace()
    {
        var parsed = NotesSharingContracts.TryNormalizeSharingRole(
            "  EDITOR ",
            out var role,
            out var errorMessage);

        Assert.True(parsed);
        Assert.Equal(NotesSharingRole.Editor, role);
        Assert.Equal(string.Empty, errorMessage);
    }

    [Fact]
    public void TryNormalizeInvitationStatus_RejectsUnknownStatus()
    {
        var parsed = NotesSharingContracts.TryNormalizeInvitationStatus(
            "declined",
            out var status,
            out var errorMessage);

        Assert.False(parsed);
        Assert.Equal(string.Empty, status);
        Assert.Equal("status must be one of: pending, accepted, revoked, expired.", errorMessage);
    }

    [Fact]
    public void TryNormalizeGitHubLogin_AcceptsValidAndRejectsConsecutiveHyphens()
    {
        var parsedValid = NotesSharingContracts.TryNormalizeGitHubLogin(
            "  @darketomaly-notes  ",
            out var login,
            out var validError);

        Assert.True(parsedValid);
        Assert.Equal("darketomaly-notes", login);
        Assert.Equal(string.Empty, validError);

        var parsedInvalid = NotesSharingContracts.TryNormalizeGitHubLogin(
            "darketomaly--notes",
            out var invalidLogin,
            out var invalidError);

        Assert.False(parsedInvalid);
        Assert.Equal(string.Empty, invalidLogin);
        Assert.Equal(
            "inviteeLogin must be a valid GitHub login (1-39 chars, alphanumeric or single hyphens, no leading/trailing/consecutive hyphens).",
            invalidError);
    }

    [Fact]
    public void NotesEffectiveAccessDto_SerializesWithExpectedWireShape()
    {
        var payload = new NotesEffectiveAccessDto(
            WorkspaceId: "workspace-1",
            IsWorkspaceOwner: false,
            EffectiveRole: NotesSharingRole.Viewer,
            CanRead: true,
            CanEdit: false,
            EffectiveScopes:
            [
                new NotesShareScopeDto(
                    WorkspaceId: "workspace-1",
                    ScopeRootBoardId: "board-company",
                    IncludesDescendants: true)
            ]);

        using var parsedJson = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        var root = parsedJson.RootElement;
        Assert.Equal("workspace-1", root.GetProperty("workspaceId").GetString());
        Assert.False(root.GetProperty("isWorkspaceOwner").GetBoolean());
        Assert.Equal("viewer", root.GetProperty("effectiveRole").GetString());
        Assert.True(root.GetProperty("canRead").GetBoolean());
        Assert.False(root.GetProperty("canEdit").GetBoolean());
        Assert.Equal("board-company", root.GetProperty("effectiveScopes")[0].GetProperty("scopeRootBoardId").GetString());
        Assert.True(root.GetProperty("effectiveScopes")[0].GetProperty("includesDescendants").GetBoolean());
    }

    [Fact]
    public void NotesShareGrantResponseDto_SerializesWithExpectedWireShape()
    {
        var payload = new CreateNotesShareGrantResponseDto(
            Grant: new NotesShareGrantDto(
                GrantId: "7",
                WorkspaceId: "workspace-1",
                ScopeRootBoardId: "board-company",
                Role: NotesSharingRole.Editor,
                PrincipalUserId: 20,
                PrincipalLogin: "octocat",
                PrincipalAvatarUrl: "https://avatars.githubusercontent.com/u/20",
                CreatedAt: DateTimeOffset.Parse("2026-01-02T03:04:05.000Z"),
                UpdatedAt: DateTimeOffset.Parse("2026-01-02T03:05:05.000Z"),
                RevokedAt: null));

        using var parsedJson = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        Assert.False(parsedJson.RootElement.TryGetProperty("notification", out _));
        var grant = parsedJson.RootElement.GetProperty("grant");
        Assert.Equal("7", grant.GetProperty("grantId").GetString());
        Assert.Equal("workspace-1", grant.GetProperty("workspaceId").GetString());
        Assert.Equal("board-company", grant.GetProperty("scopeRootBoardId").GetString());
        Assert.Equal("editor", grant.GetProperty("role").GetString());
        Assert.Equal(20, grant.GetProperty("principalUserId").GetInt64());
        Assert.Equal("octocat", grant.GetProperty("principalLogin").GetString());
        Assert.Equal("https://avatars.githubusercontent.com/u/20", grant.GetProperty("principalAvatarUrl").GetString());
        Assert.NotNull(grant.GetProperty("createdAt").GetString());
        Assert.NotNull(grant.GetProperty("updatedAt").GetString());
        Assert.Equal(JsonValueKind.Null, grant.GetProperty("revokedAt").ValueKind);
    }

    [Fact]
    public void ResolveNotesBoardLinkResponseDto_SerializesWithExpectedWireShape()
    {
        var payload = new ResolveNotesBoardLinkResponseDto(
            WorkspaceId: "workspace-1",
            OwnerUserId: 10,
            BoardId: "board-company",
            BoardTitle: "Company");

        using var parsedJson = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        var root = parsedJson.RootElement;
        Assert.Equal("workspace-1", root.GetProperty("workspaceId").GetString());
        Assert.Equal(10, root.GetProperty("ownerUserId").GetInt64());
        Assert.Equal("board-company", root.GetProperty("boardId").GetString());
        Assert.Equal("Company", root.GetProperty("boardTitle").GetString());
    }
}
