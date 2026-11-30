using System.Text.Json;
using System.Text.Json.Nodes;

namespace framework_backend;

public static class NotesRealtimeSessionApi
{
    private const string RealtimeProtocolVersion = "notes-realtime.v1";
    private const int RealtimeSessionTtlMinutes = 30;
    private const int RealtimeHeartbeatIntervalMs = 15_000;
    private const int RealtimeIdleTimeoutMs = 60_000;

    public static void Configure(WebApplication app)
    {
        app.MapGet("/v1/notes/realtime/session", HandleGetRealtimeSession)
            .RequireCors(NotesDocumentApi.NotesCorsPolicyName);
    }

    private static async Task<IResult> HandleGetRealtimeSession(
        HttpContext context,
        ISessionCookieAuthenticator sessionAuthenticator,
        INotesDocumentService notesDocumentService,
        INotesShareGrantRepository shareGrantRepository,
        INotesAuthorizationResolver authorizationResolver,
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

        if (!TryResolveTargetOwnerUserId(
                actorUserId: authResult.User.Id,
                rawOwnerUserId: context.Request.Query.TryGetValue("ownerUserId", out var ownerValues)
                    ? ownerValues.ToString()
                    : null,
                out var targetOwnerUserId,
                out var ownerUserIdError))
        {
            return Results.BadRequest(new
            {
                error = "invalid_owner_user_id",
                message = ownerUserIdError
            });
        }

        var requestedBoardId = context.Request.Query.TryGetValue("boardId", out var boardValues)
            ? boardValues.ToString()
            : null;
        if (!string.IsNullOrWhiteSpace(requestedBoardId) &&
            !NotesSharingContracts.TryNormalizeScopeRootBoardId(
                requestedBoardId,
                out requestedBoardId,
                out var requestedBoardError))
        {
            return Results.BadRequest(new
            {
                error = "invalid_board_id",
                message = requestedBoardError
            });
        }

        try
        {
            var current = await notesDocumentService.GetCurrentAsync(
                targetOwnerUserId,
                workspaceId,
                cancellationToken);
            if (current is null)
            {
                return Results.Json(
                    new
                    {
                        error = "document_not_initialized",
                        message = "A cloud document must exist before starting a realtime session."
                    },
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (!TryParseDocumentJson(current.DocumentJson, out var currentDocumentElement) ||
                !NotesDocumentScope.TryParseDocumentNode(current.DocumentJson, out var currentDocumentNode) ||
                currentDocumentNode is null)
            {
                return Results.Json(
                    new
                    {
                        error = "invalid_stored_document",
                        message = "Stored document payload is invalid JSON."
                    },
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            var effectiveBoardId = requestedBoardId;
            if (string.IsNullOrWhiteSpace(effectiveBoardId))
            {
                if (targetOwnerUserId != authResult.User.Id)
                {
                    return Results.BadRequest(new
                    {
                        error = "invalid_board_id",
                        message = "boardId is required when requesting a shared realtime scope."
                    });
                }

                if (!NotesDocumentScope.TryReadRootBoardId(currentDocumentNode, out effectiveBoardId))
                {
                    return Results.Json(
                        new
                        {
                            error = "invalid_stored_document",
                            message = "Stored document payload is missing root board information."
                        },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            }

            var grants = await shareGrantRepository.ListForPrincipalAsync(
                ownerUserId: targetOwnerUserId,
                workspaceId: workspaceId,
                principalUserId: authResult.User.Id,
                cancellationToken: cancellationToken);
            var accessDecision = authorizationResolver.ResolveAccess(new NotesAccessRequest(
                OwnerUserId: targetOwnerUserId,
                ActorUserId: authResult.User.Id,
                WorkspaceId: workspaceId,
                RequestedBoardId: effectiveBoardId,
                DocumentTree: currentDocumentElement,
                Grants: grants));
            if (!accessDecision.CanRead)
            {
                return Results.Json(
                    new
                    {
                        error = "forbidden",
                        message = "You do not have read access to that board scope."
                    },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (!NotesDocumentScope.TryProjectScopedDocument(
                    currentDocumentNode,
                    effectiveBoardId,
                    out _,
                    out var ancestryBoardIds))
            {
                return Results.Json(
                    new
                    {
                        error = "forbidden",
                        message = "Requested board scope is not readable."
                    },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var now = DateTimeOffset.UtcNow;
            var realtimeSessionId = Guid.NewGuid().ToString("N");
            return Results.Ok(new
            {
                workspaceId = current.WorkspaceId,
                ownerUserId = targetOwnerUserId,
                version = current.Version,
                updatedAt = current.UpdatedAt.ToUniversalTime().ToString("O"),
                scope = new
                {
                    boardId = effectiveBoardId,
                    ancestryBoardIds
                },
                access = NotesEffectiveAccessMapper.ToAccessDto(
                    workspaceId,
                    accessDecision,
                    isWorkspaceOwner: targetOwnerUserId == authResult.User.Id),
                realtime = new
                {
                    protocolVersion = RealtimeProtocolVersion,
                    sessionId = realtimeSessionId,
                    actorUserId = authResult.User.Id,
                    issuedAt = now.ToString("O"),
                    expiresAt = now.AddMinutes(RealtimeSessionTtlMinutes).ToString("O"),
                    heartbeatIntervalMs = RealtimeHeartbeatIntervalMs,
                    idleTimeoutMs = RealtimeIdleTimeoutMs,
                    capabilities = new
                    {
                        cursorPresence = true,
                        textCaretPresence = true,
                        textRangePresence = true,
                        realtimeDocumentOps = false
                    }
                }
            });
        }
        catch (NotesRepositoryUnavailableException exception)
        {
            Console.WriteLine($"[NotesRealtimeSessionApi] GET failed: {exception.Message}");
            return Results.Json(
                new
                {
                    error = "storage_unavailable",
                    message = "Notes storage is unavailable right now."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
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

    private static bool TryParseDocumentJson(string documentJson, out JsonElement document)
    {
        document = default;
        try
        {
            using var parsedDocument = JsonDocument.Parse(documentJson);
            document = parsedDocument.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
