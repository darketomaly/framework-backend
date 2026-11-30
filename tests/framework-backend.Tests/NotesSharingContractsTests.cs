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
}
