namespace framework_backend;

public static class NotesCollaboratorListingMapper
{
    public static ListNotesShareGrantsResponseDto ToDirectResponse(
        NotesCollaboratorListing listing, long ownerUserId, string workspaceId, string boardId)
    {
        return new ListNotesShareGrantsResponseDto(
            WorkspaceId: workspaceId,
            OwnerUserId: ownerUserId,
            BoardId: boardId,
            Grants: listing.Grants
                .Where(grant => grant.ScopeRootBoardId == boardId)
                .Select(grant => new NotesShareGrantDto(
                    GrantId: grant.GrantId.ToString(),
                    WorkspaceId: workspaceId,
                    ScopeRootBoardId: grant.ScopeRootBoardId,
                    Role: grant.Role,
                    PrincipalUserId: grant.PrincipalUserId,
                    PrincipalLogin: grant.PrincipalLogin,
                    PrincipalAvatarUrl: grant.PrincipalAvatarUrl,
                    CreatedAt: grant.CreatedAt,
                    UpdatedAt: grant.UpdatedAt,
                    RevokedAt: null))
                .ToArray());
    }

    public static ListNotesEffectiveCollaboratorsResponseDto ToEffectiveResponse(
        NotesCollaboratorListing listing, long ownerUserId, string workspaceId, string boardId, long actorUserId)
    {
        var canManage = actorUserId == ownerUserId;
        var collaborators = listing.Grants.GroupBy(grant => grant.PrincipalUserId)
            .Select(grants =>
            {
                var profile = grants.OrderByDescending(grant => grant.UpdatedAt)
                    .ThenByDescending(grant => grant.GrantId).First();
                return new NotesEffectiveCollaboratorDto(
                    PrincipalUserId: profile.PrincipalUserId,
                    PrincipalLogin: profile.PrincipalLogin,
                    PrincipalAvatarUrl: profile.PrincipalAvatarUrl,
                    EffectiveRole: grants.Any(grant => grant.Role == NotesSharingRole.Editor)
                        ? NotesSharingRole.Editor : NotesSharingRole.Viewer,
                    Grants: grants.OrderBy(grant => grant.ScopeRootBoardId != boardId)
                        .ThenBy(grant => grant.ScopeRootBoardId, StringComparer.Ordinal)
                        .ThenBy(grant => grant.GrantId)
                        .Select(grant => new NotesEffectiveCollaboratorGrantDto(
                            GrantId: canManage ? grant.GrantId.ToString() : null,
                            Role: grant.Role,
                            IsInherited: grant.ScopeRootBoardId != boardId,
                            GrantingScope: grant.ReadableScopeTitle is { } title
                                ? new NotesCollaboratorGrantingScopeDto(grant.ScopeRootBoardId, title) : null,
                            CanManage: canManage))
                        .ToArray());
            })
            .OrderBy(collaborator => collaborator.PrincipalLogin, StringComparer.OrdinalIgnoreCase)
            .ThenBy(collaborator => collaborator.PrincipalUserId)
            .ToArray();

        return new ListNotesEffectiveCollaboratorsResponseDto(
            ContractVersion: NotesSharingContracts.EffectiveCollaboratorsContractVersion,
            WorkspaceId: workspaceId,
            OwnerUserId: ownerUserId,
            BoardId: boardId,
            CanManageSharing: canManage,
            Collaborators: collaborators);
    }
}
