using System.Text.Json;

namespace framework_backend;

public sealed record NotesShareGrantContext(
    long OwnerUserId,
    string WorkspaceId,
    string ScopeRootBoardId,
    long PrincipalUserId,
    string Role,
    DateTimeOffset? RevokedAt = null,
    string? InvitationStatus = null);

public sealed record NotesAccessRequest(
    long OwnerUserId,
    long ActorUserId,
    string WorkspaceId,
    string RequestedBoardId,
    JsonElement DocumentTree,
    IReadOnlyList<NotesShareGrantContext> Grants);

public sealed record NotesAccessDecision(
    bool CanRead,
    bool CanEdit,
    IReadOnlyList<string> EffectiveBoardScopeIds,
    string? EffectiveRole);

public interface INotesAuthorizationResolver
{
    NotesAccessDecision ResolveAccess(NotesAccessRequest request);
}

public sealed class NotesAuthorizationResolver : INotesAuthorizationResolver
{
    private static readonly NotesAccessDecision DeniedDecision =
        new(CanRead: false, CanEdit: false, EffectiveBoardScopeIds: [], EffectiveRole: null);

    public NotesAccessDecision ResolveAccess(NotesAccessRequest request)
    {
        if (!NotesDocumentContracts.TryNormalizeWorkspaceId(
                request.WorkspaceId,
                out var workspaceId,
                out _))
        {
            return DeniedDecision;
        }

        if (!NotesSharingContracts.TryNormalizeScopeRootBoardId(
                request.RequestedBoardId,
                out var requestedBoardId,
                out _))
        {
            return DeniedDecision;
        }

        var boardGraph = TryBuildBoardGraph(request.DocumentTree);
        if (boardGraph is null || !boardGraph.BoardIds.Contains(requestedBoardId))
        {
            return DeniedDecision;
        }

        if (request.ActorUserId == request.OwnerUserId)
        {
            return new NotesAccessDecision(
                CanRead: true,
                CanEdit: true,
                EffectiveBoardScopeIds: [boardGraph.RootBoardId],
                EffectiveRole: NotesSharingRole.Editor);
        }

        var effectiveScopeIds = new HashSet<string>(StringComparer.Ordinal);
        var strongestRoleRank = 0;
        foreach (var grant in request.Grants)
        {
            if (grant.OwnerUserId != request.OwnerUserId || grant.PrincipalUserId != request.ActorUserId)
            {
                continue;
            }

            if (!string.Equals(grant.WorkspaceId, workspaceId, StringComparison.Ordinal))
            {
                continue;
            }

            if (grant.RevokedAt.HasValue)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(grant.InvitationStatus))
            {
                if (!NotesSharingContracts.TryNormalizeInvitationStatus(
                        grant.InvitationStatus,
                        out var invitationStatus,
                        out _))
                {
                    continue;
                }

                if (!string.Equals(
                        invitationStatus,
                        NotesInvitationStatus.Accepted,
                        StringComparison.Ordinal))
                {
                    continue;
                }
            }

            if (!NotesSharingContracts.TryNormalizeScopeRootBoardId(
                    grant.ScopeRootBoardId,
                    out var scopeRootBoardId,
                    out _))
            {
                continue;
            }

            if (!boardGraph.BoardIds.Contains(scopeRootBoardId))
            {
                continue;
            }

            if (!IsDescendantOrSelf(scopeRootBoardId, requestedBoardId, boardGraph.ChildrenByBoardId))
            {
                continue;
            }

            if (!NotesSharingContracts.TryNormalizeSharingRole(grant.Role, out var role, out _))
            {
                continue;
            }

            effectiveScopeIds.Add(scopeRootBoardId);
            strongestRoleRank = Math.Max(strongestRoleRank, GetRoleRank(role));
        }

        if (effectiveScopeIds.Count == 0 || strongestRoleRank == 0)
        {
            return DeniedDecision;
        }

        var orderedScopeIds = effectiveScopeIds.ToList();
        orderedScopeIds.Sort(StringComparer.Ordinal);
        var effectiveRole = strongestRoleRank >= 2
            ? NotesSharingRole.Editor
            : NotesSharingRole.Viewer;

        return new NotesAccessDecision(
            CanRead: true,
            CanEdit: strongestRoleRank >= 2,
            EffectiveBoardScopeIds: orderedScopeIds,
            EffectiveRole: effectiveRole);
    }

    private static int GetRoleRank(string role)
    {
        return role switch
        {
            NotesSharingRole.Editor => 2,
            NotesSharingRole.Viewer => 1,
            _ => 0
        };
    }

    private static bool IsDescendantOrSelf(
        string scopeRootBoardId,
        string requestedBoardId,
        IReadOnlyDictionary<string, IReadOnlyList<string>> childrenByBoardId)
    {
        if (string.Equals(scopeRootBoardId, requestedBoardId, StringComparison.Ordinal))
        {
            return true;
        }

        var stack = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        stack.Push(scopeRootBoardId);

        while (stack.Count > 0)
        {
            var boardId = stack.Pop();
            if (!visited.Add(boardId))
            {
                continue;
            }

            if (!childrenByBoardId.TryGetValue(boardId, out var childBoardIds))
            {
                continue;
            }

            foreach (var childBoardId in childBoardIds)
            {
                if (string.Equals(childBoardId, requestedBoardId, StringComparison.Ordinal))
                {
                    return true;
                }
                stack.Push(childBoardId);
            }
        }

        return false;
    }

    private static NotesBoardGraph? TryBuildBoardGraph(JsonElement documentTree)
    {
        if (documentTree.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!documentTree.TryGetProperty("rootBoard", out var rootBoardElement))
        {
            return null;
        }

        if (!TryReadBoardId(rootBoardElement, out var rootBoardId))
        {
            return null;
        }

        var boardIds = new HashSet<string>(StringComparer.Ordinal);
        var childrenByBoardId = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var recursionGuard = new HashSet<string>(StringComparer.Ordinal);
        TraverseBoardTree(rootBoardElement, boardIds, childrenByBoardId, recursionGuard);

        return new NotesBoardGraph(rootBoardId, boardIds, childrenByBoardId);
    }

    private static void TraverseBoardTree(
        JsonElement boardElement,
        HashSet<string> boardIds,
        Dictionary<string, IReadOnlyList<string>> childrenByBoardId,
        HashSet<string> recursionGuard)
    {
        if (!TryReadBoardId(boardElement, out var boardId))
        {
            return;
        }

        if (!recursionGuard.Add(boardId))
        {
            return;
        }

        boardIds.Add(boardId);
        var childIds = new List<string>();
        if (boardElement.TryGetProperty("items", out var itemsElement) &&
            itemsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var itemElement in itemsElement.EnumerateArray())
            {
                if (itemElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!itemElement.TryGetProperty("type", out var typeElement) ||
                    typeElement.ValueKind != JsonValueKind.String ||
                    !string.Equals(typeElement.GetString(), "group", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!itemElement.TryGetProperty("board", out var childBoardElement) ||
                    childBoardElement.ValueKind != JsonValueKind.Object ||
                    !TryReadBoardId(childBoardElement, out var childBoardId))
                {
                    continue;
                }

                if (!childIds.Contains(childBoardId, StringComparer.Ordinal))
                {
                    childIds.Add(childBoardId);
                }

                TraverseBoardTree(childBoardElement, boardIds, childrenByBoardId, recursionGuard);
            }
        }

        childrenByBoardId[boardId] = childIds;
        recursionGuard.Remove(boardId);
    }

    private static bool TryReadBoardId(JsonElement boardElement, out string boardId)
    {
        boardId = string.Empty;
        if (boardElement.ValueKind != JsonValueKind.Object ||
            !boardElement.TryGetProperty("id", out var idElement) ||
            idElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var rawBoardId = idElement.GetString();
        if (string.IsNullOrWhiteSpace(rawBoardId))
        {
            return false;
        }

        boardId = rawBoardId.Trim();
        return boardId.Length > 0;
    }

    private sealed record NotesBoardGraph(
        string RootBoardId,
        IReadOnlySet<string> BoardIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>> ChildrenByBoardId);
}
