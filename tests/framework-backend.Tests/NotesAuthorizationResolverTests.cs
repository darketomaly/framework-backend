using System.Text.Json;
using Xunit;

namespace framework_backend.Tests;

public sealed class NotesAuthorizationResolverTests
{
    private static readonly JsonElement TestDocumentTree = BuildTestDocumentTree();

    [Fact]
    public void ResolveAccess_OwnerHasFullAccess()
    {
        var resolver = new NotesAuthorizationResolver();
        var decision = resolver.ResolveAccess(new NotesAccessRequest(
            OwnerUserId: 101,
            ActorUserId: 101,
            WorkspaceId: "default",
            RequestedBoardId: "project",
            DocumentTree: TestDocumentTree,
            Grants: []));

        Assert.True(decision.CanRead);
        Assert.True(decision.CanEdit);
        Assert.Equal(NotesSharingRole.Editor, decision.EffectiveRole);
        Assert.Equal(["home"], decision.EffectiveBoardScopeIds);
    }

    [Fact]
    public void ResolveAccess_HomeScopeViewerGrantInheritsToDescendants()
    {
        var resolver = new NotesAuthorizationResolver();
        var decision = resolver.ResolveAccess(new NotesAccessRequest(
            OwnerUserId: 101,
            ActorUserId: 202,
            WorkspaceId: "default",
            RequestedBoardId: "project",
            DocumentTree: TestDocumentTree,
            Grants:
            [
                new NotesShareGrantContext(
                    OwnerUserId: 101,
                    WorkspaceId: "default",
                    ScopeRootBoardId: "home",
                    PrincipalUserId: 202,
                    Role: NotesSharingRole.Viewer,
                    InvitationStatus: NotesInvitationStatus.Accepted)
            ]));

        Assert.True(decision.CanRead);
        Assert.False(decision.CanEdit);
        Assert.Equal(NotesSharingRole.Viewer, decision.EffectiveRole);
        Assert.Equal(["home"], decision.EffectiveBoardScopeIds);
    }

    [Fact]
    public void ResolveAccess_GroupScopeGrantOnlyAppliesInsideSubtree()
    {
        var resolver = new NotesAuthorizationResolver();
        var grants =
            new[]
            {
                new NotesShareGrantContext(
                    OwnerUserId: 101,
                    WorkspaceId: "default",
                    ScopeRootBoardId: "company",
                    PrincipalUserId: 202,
                    Role: NotesSharingRole.Viewer,
                    InvitationStatus: NotesInvitationStatus.Accepted)
            };

        var allowedDecision = resolver.ResolveAccess(new NotesAccessRequest(
            OwnerUserId: 101,
            ActorUserId: 202,
            WorkspaceId: "default",
            RequestedBoardId: "project",
            DocumentTree: TestDocumentTree,
            Grants: grants));
        var deniedDecision = resolver.ResolveAccess(new NotesAccessRequest(
            OwnerUserId: 101,
            ActorUserId: 202,
            WorkspaceId: "default",
            RequestedBoardId: "personal",
            DocumentTree: TestDocumentTree,
            Grants: grants));

        Assert.True(allowedDecision.CanRead);
        Assert.False(allowedDecision.CanEdit);
        Assert.Equal(["company"], allowedDecision.EffectiveBoardScopeIds);
        Assert.False(deniedDecision.CanRead);
        Assert.False(deniedDecision.CanEdit);
    }

    [Fact]
    public void ResolveAccess_UsesStrongestRoleAcrossApplicableGrants()
    {
        var resolver = new NotesAuthorizationResolver();
        var decision = resolver.ResolveAccess(new NotesAccessRequest(
            OwnerUserId: 101,
            ActorUserId: 202,
            WorkspaceId: "default",
            RequestedBoardId: "company",
            DocumentTree: TestDocumentTree,
            Grants:
            [
                new NotesShareGrantContext(
                    OwnerUserId: 101,
                    WorkspaceId: "default",
                    ScopeRootBoardId: "home",
                    PrincipalUserId: 202,
                    Role: NotesSharingRole.Viewer,
                    InvitationStatus: NotesInvitationStatus.Accepted),
                new NotesShareGrantContext(
                    OwnerUserId: 101,
                    WorkspaceId: "default",
                    ScopeRootBoardId: "company",
                    PrincipalUserId: 202,
                    Role: NotesSharingRole.Editor,
                    InvitationStatus: NotesInvitationStatus.Accepted)
            ]));

        Assert.True(decision.CanRead);
        Assert.True(decision.CanEdit);
        Assert.Equal(NotesSharingRole.Editor, decision.EffectiveRole);
        Assert.Equal(["company", "home"], decision.EffectiveBoardScopeIds);
    }

    [Fact]
    public void ResolveAccess_IgnoresRevokedGrant()
    {
        var resolver = new NotesAuthorizationResolver();
        var decision = resolver.ResolveAccess(new NotesAccessRequest(
            OwnerUserId: 101,
            ActorUserId: 202,
            WorkspaceId: "default",
            RequestedBoardId: "project",
            DocumentTree: TestDocumentTree,
            Grants:
            [
                new NotesShareGrantContext(
                    OwnerUserId: 101,
                    WorkspaceId: "default",
                    ScopeRootBoardId: "company",
                    PrincipalUserId: 202,
                    Role: NotesSharingRole.Editor,
                    RevokedAt: DateTimeOffset.UtcNow)
            ]));

        Assert.False(decision.CanRead);
        Assert.False(decision.CanEdit);
        Assert.Null(decision.EffectiveRole);
        Assert.Empty(decision.EffectiveBoardScopeIds);
    }

    [Fact]
    public void ResolveAccess_IgnoresRevokedInvitationStatus()
    {
        var resolver = new NotesAuthorizationResolver();
        var decision = resolver.ResolveAccess(new NotesAccessRequest(
            OwnerUserId: 101,
            ActorUserId: 202,
            WorkspaceId: "default",
            RequestedBoardId: "project",
            DocumentTree: TestDocumentTree,
            Grants:
            [
                new NotesShareGrantContext(
                    OwnerUserId: 101,
                    WorkspaceId: "default",
                    ScopeRootBoardId: "home",
                    PrincipalUserId: 202,
                    Role: NotesSharingRole.Editor,
                    InvitationStatus: NotesInvitationStatus.Revoked)
            ]));

        Assert.False(decision.CanRead);
        Assert.False(decision.CanEdit);
    }

    [Fact]
    public void ResolveAccess_DeniesWhenNoApplicableGrantExists()
    {
        var resolver = new NotesAuthorizationResolver();
        var decision = resolver.ResolveAccess(new NotesAccessRequest(
            OwnerUserId: 101,
            ActorUserId: 202,
            WorkspaceId: "default",
            RequestedBoardId: "project",
            DocumentTree: TestDocumentTree,
            Grants:
            [
                new NotesShareGrantContext(
                    OwnerUserId: 303,
                    WorkspaceId: "default",
                    ScopeRootBoardId: "home",
                    PrincipalUserId: 202,
                    Role: NotesSharingRole.Editor,
                    InvitationStatus: NotesInvitationStatus.Accepted)
            ]));

        Assert.False(decision.CanRead);
        Assert.False(decision.CanEdit);
        Assert.Null(decision.EffectiveRole);
        Assert.Empty(decision.EffectiveBoardScopeIds);
    }

    private static JsonElement BuildTestDocumentTree()
    {
        const string payload = """
            {
              "version": 1,
              "rootBoard": {
                "id": "home",
                "items": [
                  {
                    "id": "group-company",
                    "type": "group",
                    "board": {
                      "id": "company",
                      "items": [
                        {
                          "id": "group-project",
                          "type": "group",
                          "board": {
                            "id": "project",
                            "items": [],
                            "connections": []
                          }
                        }
                      ],
                      "connections": []
                    }
                  },
                  {
                    "id": "group-personal",
                    "type": "group",
                    "board": {
                      "id": "personal",
                      "items": [],
                      "connections": []
                    }
                  }
                ],
                "connections": []
              },
              "boardPathIds": ["home"],
              "selectedItemIds": [],
              "metadata": {
                "ownerId": "101",
                "workspaceId": "default",
                "updatedAt": "2026-01-01T00:00:00.000Z"
              }
            }
            """;

        using var document = JsonDocument.Parse(payload);
        return document.RootElement.Clone();
    }
}
