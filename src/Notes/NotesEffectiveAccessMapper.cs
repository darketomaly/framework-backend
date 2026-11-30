namespace framework_backend;

public static class NotesEffectiveAccessMapper
{
    public static NotesEffectiveAccessDto ToAccessDto(
        string workspaceId,
        NotesAccessDecision decision,
        bool isWorkspaceOwner)
    {
        return new NotesEffectiveAccessDto(
            WorkspaceId: workspaceId,
            IsWorkspaceOwner: isWorkspaceOwner,
            EffectiveRole: decision.EffectiveRole,
            CanRead: decision.CanRead,
            CanEdit: decision.CanEdit,
            EffectiveScopes: decision.EffectiveBoardScopeIds
                .Select(scopeRootBoardId => new NotesShareScopeDto(
                    WorkspaceId: workspaceId,
                    ScopeRootBoardId: scopeRootBoardId,
                    IncludesDescendants: true))
                .ToArray());
    }
}
