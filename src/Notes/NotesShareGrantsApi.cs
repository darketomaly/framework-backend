using System.Text.Json;
using System.Text.Json.Nodes;

namespace framework_backend;

public static class NotesShareGrantsApi
{
    public static void Configure(WebApplication app)
    {
        app.MapGet("/v1/notes/share/grants", HandleListShareGrants)
            .RequireCors(NotesDocumentApi.NotesCorsPolicyName);

        app.MapPost("/v1/notes/share/grants", HandleCreateShareGrant)
            .RequireCors(NotesDocumentApi.NotesCorsPolicyName);

        app.MapDelete("/v1/notes/share/grants/{grantId}", HandleRevokeShareGrant)
            .RequireCors(NotesDocumentApi.NotesCorsPolicyName);
    }

    private static async Task<IResult> HandleListShareGrants(
        HttpContext context,
        ISessionCookieAuthenticator sessionAuthenticator,
        INotesCollaboratorRepository collaboratorRepository,
        CancellationToken cancellationToken)
    {
        var authResult = sessionAuthenticator.Authenticate(context.Request);
        if (authResult.Status == SessionAuthenticationStatus.Misconfigured)
        {
            return Results.Json(
                new NotesSharingErrorResponseDto(
                    "auth_not_configured", authResult.Message ?? "Session authentication is not configured."),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (authResult.Status != SessionAuthenticationStatus.Authenticated || authResult.User is null)
        {
            return Results.Json(
                new NotesSharingErrorResponseDto(
                    "unauthorized", "A valid authenticated session cookie is required."),
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var rawWorkspaceId = context.Request.Query.TryGetValue("workspaceId", out var workspaceValues)
            ? workspaceValues.ToString()
            : null;
        if (!NotesDocumentContracts.TryNormalizeWorkspaceId(
                rawWorkspaceId,
                out var workspaceId,
                out var workspaceError))
        {
            return Results.BadRequest(new NotesSharingErrorResponseDto("invalid_workspace_id", workspaceError));
        }

        var rawBoardId = context.Request.Query.TryGetValue("boardId", out var boardValues)
            ? boardValues.ToString()
            : null;
        if (!NotesSharingContracts.TryNormalizeScopeRootBoardId(
                rawBoardId,
                out var boardId,
                out var boardError))
        {
            return Results.BadRequest(new NotesSharingErrorResponseDto("invalid_board_id", boardError));
        }

        var view = context.Request.Query.TryGetValue("view", out var viewValues) ? viewValues.ToString() : null;
        if (view is not null && view != NotesSharingContracts.EffectiveCollaboratorsView)
            return Results.BadRequest(new NotesSharingErrorResponseDto(
                "invalid_collaborator_view", "view must be effective-v1 when provided."));

        var actorUserId = authResult.User.Id;
        if (!TryResolveTargetOwnerUserId(
                actorUserId: actorUserId,
                rawOwnerUserId: context.Request.Query.TryGetValue("ownerUserId", out var ownerValues)
                    ? ownerValues.ToString()
                    : null,
                out var targetOwnerUserId,
                out var ownerUserIdError))
        {
            return Results.BadRequest(new NotesSharingErrorResponseDto("invalid_owner_user_id", ownerUserIdError));
        }

        try
        {
            var listing = await collaboratorRepository.GetForBoardAsync(
                targetOwnerUserId, workspaceId, boardId, actorUserId, cancellationToken);
            if (!listing.DocumentExists)
            {
                return Results.Json(
                    new NotesSharingErrorResponseDto(
                        "document_not_initialized", "A cloud document must exist before managing sharing grants."),
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (!listing.BoardExists)
            {
                return Results.BadRequest(new NotesSharingErrorResponseDto(
                    "invalid_board_id", "scopeRootBoardId must reference an existing board in the current document."));
            }

            if (!listing.CanRead)
            {
                return Results.Json(new NotesSharingErrorResponseDto(
                    "forbidden", "You do not have read access to that board scope."),
                    statusCode: StatusCodes.Status403Forbidden);
            }

            return view is null
                ? Results.Ok(NotesCollaboratorListingMapper.ToDirectResponse(
                    listing, targetOwnerUserId, workspaceId, boardId))
                : Results.Ok(NotesCollaboratorListingMapper.ToEffectiveResponse(
                    listing, targetOwnerUserId, workspaceId, boardId, actorUserId));
        }
        catch (NotesRepositoryUnavailableException exception)
        {
            Console.WriteLine($"[NotesShareGrantsApi] GET failed: {exception.Message}");
            return Results.Json(
                new NotesSharingErrorResponseDto("storage_unavailable", "Notes storage is unavailable right now."),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> HandleCreateShareGrant(
        HttpContext context,
        ISessionCookieAuthenticator sessionAuthenticator,
        INotesDocumentService notesDocumentService,
        INotesShareGrantRepository shareGrantRepository,
        INotesPublicUserLookupClient userLookupClient,
        INotesShareEmailNotifier emailNotifier,
        CancellationToken cancellationToken)
    {
        var authResult = sessionAuthenticator.Authenticate(context.Request);
        if (authResult.Status == SessionAuthenticationStatus.Misconfigured)
        {
            return Results.Json(
                new
                {
                    error = "auth_not_configured",
                    message = authResult.Message ?? "Session authentication is not configured."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (authResult.Status != SessionAuthenticationStatus.Authenticated || authResult.User is null)
        {
            return Results.Json(
                new
                {
                    error = "unauthorized",
                    message = "A valid authenticated session cookie is required."
                },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        CreateNotesShareGrantRequestDto? payload;
        try
        {
            payload = await context.Request.ReadFromJsonAsync<CreateNotesShareGrantRequestDto>(cancellationToken);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new
            {
                error = "invalid_json",
                message = "Request body must be valid JSON."
            });
        }

        if (payload is null)
        {
            return Results.BadRequest(new
            {
                error = "invalid_payload",
                message = "Request body is required."
            });
        }

        if (!NotesDocumentContracts.TryNormalizeWorkspaceId(
                payload.WorkspaceId,
                out var workspaceId,
                out var workspaceError))
        {
            return Results.BadRequest(new
            {
                error = "invalid_workspace_id",
                message = workspaceError
            });
        }

        if (!NotesSharingContracts.TryNormalizeScopeRootBoardId(
                payload.ScopeRootBoardId,
                out var scopeRootBoardId,
                out var scopeRootBoardError))
        {
            return Results.BadRequest(new
            {
                error = "invalid_scope_root_board_id",
                message = scopeRootBoardError
            });
        }

        if (!NotesSharingContracts.TryNormalizeSharingRole(payload.Role, out var role, out var roleError))
        {
            return Results.BadRequest(new
            {
                error = "invalid_role",
                message = roleError
            });
        }

        if (!NotesSharingContracts.TryNormalizeGitHubLogin(payload.InviteeLogin, out var inviteeLogin, out var loginError))
        {
            return Results.BadRequest(new
            {
                error = "invalid_invitee_login",
                message = loginError
            });
        }

        var actorUserId = authResult.User.Id;
        try
        {
            var current = await notesDocumentService.GetCurrentAsync(
                actorUserId,
                workspaceId,
                cancellationToken);
            if (current is null)
            {
                return Results.Json(
                    new
                    {
                        error = "document_not_initialized",
                        message = "A cloud document must exist before managing sharing grants."
                    },
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (!TryEnsureBoardScopeExists(current.DocumentJson, scopeRootBoardId, out var boardTitle, out var boardScopeError))
            {
                return Results.BadRequest(new
                {
                    error = "invalid_scope_root_board_id",
                    message = boardScopeError
                });
            }

            var suggestions = await userLookupClient.SearchGitHubUsersAsync(
                inviteeLogin,
                10,
                cancellationToken);
            var invitee = suggestions.FirstOrDefault(candidate =>
                string.Equals(candidate.Login, inviteeLogin, StringComparison.OrdinalIgnoreCase));
            if (invitee is null)
            {
                return Results.NotFound(new
                {
                    error = "invitee_not_found",
                    message = "No GitHub user matched the provided inviteeLogin."
                });
            }

            if (invitee.UserId == actorUserId)
            {
                return Results.BadRequest(new
                {
                    error = "invalid_invitee_login",
                    message = "You cannot grant notes access to your own account."
                });
            }

            var upsert = await shareGrantRepository.UpsertActiveGrantAsync(
                new UpsertNotesShareGrantRequest(
                    OwnerUserId: actorUserId,
                    WorkspaceId: workspaceId,
                    ScopeRootBoardId: scopeRootBoardId,
                    PrincipalUserId: invitee.UserId,
                    PrincipalLogin: invitee.Login,
                    PrincipalAvatarUrl: invitee.AvatarUrl,
                    Role: role,
                    GrantedByUserId: actorUserId),
                cancellationToken);

            var notification = upsert.Created
                ? await emailNotifier.NotifyAsync(upsert.Grant, boardTitle, authResult.User.Login, cancellationToken)
                : new NotesShareGrantNotificationDto("not_requested", "already_shared");
            return Results.Ok(new CreateNotesShareGrantResponseDto(
                Grant: ToShareGrantDto(upsert.Grant), Notification: notification));
        }
        catch (NotesRepositoryUnavailableException exception)
        {
            Console.WriteLine($"[NotesShareGrantsApi] POST failed: {exception.Message}");
            return Results.Json(
                new
                {
                    error = "storage_unavailable",
                    message = "Notes storage is unavailable right now."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> HandleRevokeShareGrant(
        HttpContext context,
        string grantId,
        ISessionCookieAuthenticator sessionAuthenticator,
        INotesShareGrantRepository shareGrantRepository,
        CancellationToken cancellationToken)
    {
        var authResult = sessionAuthenticator.Authenticate(context.Request);
        if (authResult.Status == SessionAuthenticationStatus.Misconfigured)
        {
            return Results.Json(
                new
                {
                    error = "auth_not_configured",
                    message = authResult.Message ?? "Session authentication is not configured."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (authResult.Status != SessionAuthenticationStatus.Authenticated || authResult.User is null)
        {
            return Results.Json(
                new
                {
                    error = "unauthorized",
                    message = "A valid authenticated session cookie is required."
                },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (!long.TryParse(grantId, out var parsedGrantId) || parsedGrantId <= 0)
        {
            return Results.BadRequest(new
            {
                error = "invalid_grant_id",
                message = "grantId must be a positive integer."
            });
        }

        var rawWorkspaceId = context.Request.Query.TryGetValue("workspaceId", out var workspaceValues)
            ? workspaceValues.ToString()
            : null;
        if (!NotesDocumentContracts.TryNormalizeWorkspaceId(
                rawWorkspaceId,
                out var workspaceId,
                out var workspaceError))
        {
            return Results.BadRequest(new
            {
                error = "invalid_workspace_id",
                message = workspaceError
            });
        }

        var actorUserId = authResult.User.Id;
        try
        {
            var revokedGrant = await shareGrantRepository.RevokeActiveGrantAsync(
                ownerUserId: actorUserId,
                workspaceId: workspaceId,
                grantId: parsedGrantId,
                revokedByUserId: actorUserId,
                cancellationToken: cancellationToken);
            if (revokedGrant is null)
            {
                return Results.NotFound(new
                {
                    error = "share_grant_not_found",
                    message = "No active sharing grant was found for the provided grantId."
                });
            }

            return Results.Ok(new RevokeNotesShareGrantResponseDto(
                Grant: ToShareGrantDto(revokedGrant)));
        }
        catch (NotesRepositoryUnavailableException exception)
        {
            Console.WriteLine($"[NotesShareGrantsApi] DELETE failed: {exception.Message}");
            return Results.Json(
                new
                {
                    error = "storage_unavailable",
                    message = "Notes storage is unavailable right now."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static bool TryEnsureBoardScopeExists(
        string documentJson,
        string scopeRootBoardId,
        out string boardTitle,
        out string errorMessage)
    {
        boardTitle = scopeRootBoardId;
        errorMessage = string.Empty;
        if (!NotesDocumentScope.TryParseDocumentNode(documentJson, out var documentNode) ||
            documentNode is null)
        {
            errorMessage = "Stored document payload is invalid JSON.";
            return false;
        }

        if (!NotesDocumentScope.TryProjectScopedDocument(
                documentNode,
                scopeRootBoardId,
                out var scopedDocument,
                out _))
        {
            errorMessage = "scopeRootBoardId must reference an existing board in the current document.";
            return false;
        }

        if (scopedDocument?["rootBoard"]?["title"] is JsonValue titleValue &&
            titleValue.TryGetValue<string>(out var title) && !string.IsNullOrWhiteSpace(title))
            boardTitle = title.Trim();
        return true;
    }

    private static bool TryResolveTargetOwnerUserId(
        long actorUserId,
        string? rawOwnerUserId,
        out long ownerUserId,
        out string errorMessage)
    {
        ownerUserId = actorUserId;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(rawOwnerUserId))
        {
            return true;
        }

        if (!long.TryParse(rawOwnerUserId.Trim(), out var parsedOwnerUserId) || parsedOwnerUserId <= 0)
        {
            errorMessage = "ownerUserId must be a positive integer when provided.";
            return false;
        }

        ownerUserId = parsedOwnerUserId;
        return true;
    }

    private static NotesShareGrantDto ToShareGrantDto(NotesShareGrantRecord grant)
    {
        return new NotesShareGrantDto(
            GrantId: grant.GrantId.ToString(),
            WorkspaceId: grant.WorkspaceId,
            ScopeRootBoardId: grant.ScopeRootBoardId,
            Role: grant.Role,
            PrincipalUserId: grant.PrincipalUserId,
            PrincipalLogin: grant.PrincipalLogin,
            PrincipalAvatarUrl: grant.PrincipalAvatarUrl,
            CreatedAt: grant.CreatedAt,
            UpdatedAt: grant.UpdatedAt,
            RevokedAt: grant.RevokedAt);
    }
}
