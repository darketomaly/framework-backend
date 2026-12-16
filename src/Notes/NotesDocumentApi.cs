using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace framework_backend;

public static class NotesDocumentApi
{
    public const string NotesCorsPolicyName = "NotesCloudSync";
    public static readonly string[] AllowedOrigins =
    [
        "https://darketomaly.com",
        "https://notes.darketomaly.com"
    ];

    public static void Configure(WebApplication app)
    {
        app.MapGet("/v1/notes/document", HandleGetDocument)
            .RequireCors(NotesCorsPolicyName);

        app.MapPut("/v1/notes/document", HandlePutDocument)
            .RequireCors(NotesCorsPolicyName);
    }

    private static async Task<IResult> HandleGetDocument(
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
                return Results.Ok(new
                {
                    workspaceId,
                    ownerUserId = targetOwnerUserId,
                    version = 0,
                    updatedAt = (string?)null,
                    document = (object?)null
                });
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

            var shouldScopeResponse =
                targetOwnerUserId != authResult.User.Id ||
                !string.IsNullOrWhiteSpace(requestedBoardId);
            if (!shouldScopeResponse)
            {
                return Results.Ok(new
                {
                    workspaceId = current.WorkspaceId,
                    version = current.Version,
                    updatedAt = current.UpdatedAt.ToUniversalTime().ToString("O"),
                    document = currentDocumentElement
                });
            }

            var effectiveBoardId = requestedBoardId;
            if (string.IsNullOrWhiteSpace(effectiveBoardId))
            {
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
                    out var scopedDocument,
                    out var ancestryBoardIds) ||
                scopedDocument is null)
            {
                return Results.Json(
                    new
                    {
                        error = "forbidden",
                        message = "Requested board scope is not readable."
                    },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            return Results.Ok(new
            {
                workspaceId = current.WorkspaceId,
                ownerUserId = targetOwnerUserId,
                version = current.Version,
                updatedAt = current.UpdatedAt.ToUniversalTime().ToString("O"),
                document = scopedDocument,
                scope = new
                {
                    boardId = effectiveBoardId,
                    ancestryBoardIds,
                    readableAncestors = NotesDocumentScope.GetReadableAncestors(
                        currentDocumentNode, effectiveBoardId, accessDecision.EffectiveBoardScopeIds)
                },
                access = NotesEffectiveAccessMapper.ToAccessDto(
                    workspaceId,
                    accessDecision,
                    isWorkspaceOwner: targetOwnerUserId == authResult.User.Id)
            });
        }
        catch (NotesRepositoryUnavailableException exception)
        {
            Console.WriteLine($"[NotesDocumentApi] GET failed: {exception.Message}");
            return Results.Json(
                new
                {
                    error = "storage_unavailable",
                    message = "Notes storage is unavailable right now."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> HandlePutDocument(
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

        SaveNotesDocumentRequest? payload;
        try
        {
            payload = await context.Request.ReadFromJsonAsync<SaveNotesDocumentRequest>(cancellationToken);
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

        if (payload.SaveId == Guid.Empty)
        {
            return Results.BadRequest(new { error = "invalid_save_id", message = "saveId must be a non-empty UUID." });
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

        if (!payload.BaseVersion.HasValue || payload.BaseVersion.Value < 0)
        {
            return Results.BadRequest(new
            {
                error = "invalid_base_version",
                message = "baseVersion must be a non-negative integer."
            });
        }

        if (payload.Document.ValueKind != JsonValueKind.Object)
        {
            return Results.BadRequest(new
            {
                error = "invalid_document",
                message = "document must be a JSON object."
            });
        }

        if (!TryResolveTargetOwnerUserId(
                actorUserId: authResult.User.Id,
                rawOwnerUserId: payload.OwnerUserId?.ToString(),
                out var targetOwnerUserId,
                out var ownerUserIdError))
        {
            return Results.BadRequest(new
            {
                error = "invalid_owner_user_id",
                message = ownerUserIdError
            });
        }

        var isScopedWrite =
            targetOwnerUserId != authResult.User.Id ||
            !string.IsNullOrWhiteSpace(payload.ScopeRootBoardId);

        if (!isScopedWrite)
        {
            if (NotesAssetReferences.HasReferenceFields(payload.Document))
            {
                var assetError = await ValidateAssetReferencesAsync(context, authResult.User.Id, workspaceId,
                    authResult.User.Id, null, payload.Document.GetRawText(), cancellationToken);
                if (assetError is not null) return assetError;
            }
            return await HandleUnscopedWriteAsync(
                authResult.User.Id,
                workspaceId,
                payload.BaseVersion.Value,
                payload.Document.GetRawText(),
                notesDocumentService,
                cancellationToken,
                CreateSaveIdentity(payload, authResult.User.Id, targetOwnerUserId, workspaceId, null));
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

        var incomingScopedDocumentJson = payload.Document.GetRawText();
        if (!NotesDocumentScope.TryParseDocumentNode(incomingScopedDocumentJson, out var incomingScopedDocumentNode) ||
            incomingScopedDocumentNode is null)
        {
            return Results.BadRequest(new
            {
                error = "invalid_document",
                message = "document must be a JSON object."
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
                        error = "version_conflict",
                        current = new
                        {
                            workspaceId,
                            version = 0,
                            updatedAt = (string?)null,
                            document = (object?)null
                        }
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

            var grants = await shareGrantRepository.ListForPrincipalAsync(
                ownerUserId: targetOwnerUserId,
                workspaceId: workspaceId,
                principalUserId: authResult.User.Id,
                cancellationToken: cancellationToken);
            var accessDecision = authorizationResolver.ResolveAccess(new NotesAccessRequest(
                OwnerUserId: targetOwnerUserId,
                ActorUserId: authResult.User.Id,
                WorkspaceId: workspaceId,
                RequestedBoardId: scopeRootBoardId,
                DocumentTree: currentDocumentElement,
                Grants: grants));
            if (!accessDecision.CanEdit)
            {
                return Results.Json(
                    new
                    {
                        error = "forbidden",
                        message = "You do not have edit access to that board scope."
                    },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (NotesDocumentContracts.IsAssetSchemaDowngrade(currentDocumentElement, payload.Document))
                return UnsupportedDocumentSchemaResponse();

            if (!NotesDocumentScope.TryMergeScopedDocument(
                    currentDocumentNode,
                    scopeRootBoardId,
                    incomingScopedDocumentNode,
                    out var mergedDocument) ||
                mergedDocument is null)
            {
                return Results.BadRequest(new
                {
                    error = "invalid_scope_document",
                    message = "document must represent the provided scopeRootBoardId subtree."
                });
            }

            var mergedJson = mergedDocument.ToJsonString();
            if (NotesAssetReferences.HasReferenceFields(payload.Document))
            {
                var assetError = await ValidateAssetReferencesAsync(context, targetOwnerUserId, workspaceId,
                    authResult.User.Id, current.DocumentJson, mergedJson, cancellationToken);
                if (assetError is not null) return assetError;
            }
            var saveResult = await notesDocumentService.SaveAsync(
                targetOwnerUserId,
                workspaceId,
                payload.BaseVersion.Value,
                mergedJson,
                cancellationToken,
                CreateSaveIdentity(payload, authResult.User.Id, targetOwnerUserId, workspaceId, scopeRootBoardId));
            if (saveResult.Status == NotesSaveStatus.UnsupportedSchema) return UnsupportedDocumentSchemaResponse();
            if (saveResult.Status == NotesSaveStatus.Saved && saveResult.Current is not null)
            {
                return BuildScopedSuccessResponse(
                    saveResult.Current,
                    targetOwnerUserId,
                    workspaceId,
                    scopeRootBoardId,
                    accessDecision,
                    isWorkspaceOwner: targetOwnerUserId == authResult.User.Id);
            }

            if (saveResult.Current is null)
            {
                return Results.Json(
                    new
                    {
                        error = "version_conflict",
                        current = new
                        {
                            workspaceId,
                            version = 0,
                            updatedAt = (string?)null,
                            document = (object?)null
                        }
                    },
                    statusCode: StatusCodes.Status409Conflict);
            }

            return BuildScopedConflictResponse(
                saveResult.Current,
                targetOwnerUserId,
                workspaceId,
                scopeRootBoardId,
                grants,
                authorizationResolver,
                authResult.User.Id,
                isWorkspaceOwner: targetOwnerUserId == authResult.User.Id);
        }
        catch (NotesRepositoryUnavailableException exception)
        {
            Console.WriteLine($"[NotesDocumentApi] PUT failed: {exception.Message}");
            return Results.Json(
                new
                {
                    error = "storage_unavailable",
                    message = "Notes storage is unavailable right now."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static IResult UnsupportedDocumentSchemaResponse() => Results.BadRequest(new
    {
        error = "unsupported_document_version",
        message = "Reload the current Notes application before saving this upgraded document."
    });

    private static async Task<IResult?> ValidateAssetReferencesAsync(HttpContext context, long owner,
        string workspace, long actor, string? currentJson, string incomingJson, CancellationToken token)
    {
        var validator = context.RequestServices.GetService<INotesAssetReferenceValidator>();
        if (validator is null)
            return Results.Json(new NotesAssetError("asset_storage_not_configured",
                "Asset reference validation is not configured."), statusCode: 503);
        try
        {
            await validator.ValidateAsync(owner, workspace, actor, currentJson, incomingJson, token);
            return null;
        }
        catch (NotesAssetException exception)
        {
            if (exception.Status >= 500) Console.WriteLine($"[NotesDocumentApi] Asset validation failed: {exception.Code}");
            return Results.Json(new NotesAssetError(exception.Code, exception.Message), statusCode: exception.Status);
        }
        catch (NotesRepositoryUnavailableException)
        {
            Console.WriteLine("[NotesDocumentApi] Asset metadata validation is unavailable.");
            return Results.Json(new NotesAssetError("asset_metadata_unavailable",
                "Asset metadata storage is unavailable."), statusCode: 503);
        }
    }

    private static async Task<IResult> HandleUnscopedWriteAsync(
        long actorUserId,
        string workspaceId,
        long baseVersion,
        string documentJson,
        INotesDocumentService notesDocumentService,
        CancellationToken cancellationToken,
        NotesDocumentSaveIdentity? saveIdentity)
    {
        var saveResult = await notesDocumentService.SaveAsync(
            actorUserId,
            workspaceId,
            baseVersion,
            documentJson,
            cancellationToken,
            saveIdentity);
        if (saveResult.Status == NotesSaveStatus.UnsupportedSchema) return UnsupportedDocumentSchemaResponse();
        if (saveResult.Status == NotesSaveStatus.Saved && saveResult.Current is not null)
        {
            var current = saveResult.Current;
            if (!TryParseDocumentJson(current.DocumentJson, out var document))
            {
                return Results.Json(
                    new
                    {
                        error = "invalid_stored_document",
                        message = "Stored document payload is invalid JSON."
                    },
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            return Results.Ok(new
            {
                workspaceId = current.WorkspaceId,
                saveId = current.SaveIdentity?.SaveId,
                version = current.Version,
                updatedAt = current.UpdatedAt.ToUniversalTime().ToString("O"),
                document
            });
        }

        if (saveResult.Current is null)
        {
            return Results.Json(
                new
                {
                    error = "version_conflict",
                    current = new
                    {
                        workspaceId,
                        version = 0,
                        updatedAt = (string?)null,
                        document = (object?)null
                    }
                },
                statusCode: StatusCodes.Status409Conflict);
        }

        var conflictCurrent = saveResult.Current;
        if (!TryParseDocumentJson(conflictCurrent.DocumentJson, out var conflictDocument))
        {
            return Results.Json(
                new
                {
                    error = "invalid_stored_document",
                    message = "Stored document payload is invalid JSON."
                },
                statusCode: StatusCodes.Status500InternalServerError);
        }

        return Results.Json(
            new
            {
                error = "version_conflict",
                current = new
                {
                    workspaceId = conflictCurrent.WorkspaceId,
                    version = conflictCurrent.Version,
                    updatedAt = conflictCurrent.UpdatedAt.ToUniversalTime().ToString("O"),
                    document = conflictDocument
                }
            },
            statusCode: StatusCodes.Status409Conflict);
    }

    private static NotesDocumentSaveIdentity? CreateSaveIdentity(
        SaveNotesDocumentRequest payload,
        long actorUserId,
        long ownerUserId,
        string workspaceId,
        string? scopeRootBoardId)
    {
        if (payload.SaveId is not { } saveId) return null;
        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            ownerUserId, workspaceId, scopeRootBoardId, payload.BaseVersion, payload.Document
        })));
        return new NotesDocumentSaveIdentity(saveId, actorUserId, Convert.ToHexString(fingerprint));
    }

    private static IResult BuildScopedSuccessResponse(
        NotesDocumentSnapshot savedSnapshot,
        long ownerUserId,
        string workspaceId,
        string scopeRootBoardId,
        NotesAccessDecision accessDecision,
        bool isWorkspaceOwner)
    {
        if (!NotesDocumentScope.TryParseDocumentNode(savedSnapshot.DocumentJson, out var savedDocumentNode) ||
            savedDocumentNode is null ||
            !NotesDocumentScope.TryProjectScopedDocument(
                savedDocumentNode,
                scopeRootBoardId,
                out var scopedDocument,
                out var ancestryBoardIds) ||
            scopedDocument is null)
        {
            return Results.Json(
                new
                {
                    error = "invalid_stored_document",
                    message = "Stored document payload is invalid JSON."
                },
                statusCode: StatusCodes.Status500InternalServerError);
        }

        return Results.Ok(new
        {
            workspaceId = savedSnapshot.WorkspaceId,
            saveId = savedSnapshot.SaveIdentity?.SaveId,
            ownerUserId,
            version = savedSnapshot.Version,
            updatedAt = savedSnapshot.UpdatedAt.ToUniversalTime().ToString("O"),
            document = scopedDocument,
            scope = new
            {
                boardId = scopeRootBoardId,
                ancestryBoardIds,
                readableAncestors = NotesDocumentScope.GetReadableAncestors(
                    savedDocumentNode, scopeRootBoardId, accessDecision.EffectiveBoardScopeIds)
            },
            access = NotesEffectiveAccessMapper.ToAccessDto(
                workspaceId,
                accessDecision,
                isWorkspaceOwner)
        });
    }

    private static IResult BuildScopedConflictResponse(
        NotesDocumentSnapshot currentSnapshot,
        long ownerUserId,
        string workspaceId,
        string scopeRootBoardId,
        IReadOnlyList<NotesShareGrantContext> grants,
        INotesAuthorizationResolver authorizationResolver,
        long actorUserId,
        bool isWorkspaceOwner)
    {
        if (!TryParseDocumentJson(currentSnapshot.DocumentJson, out var currentDocumentElement) ||
            !NotesDocumentScope.TryParseDocumentNode(currentSnapshot.DocumentJson, out var currentDocumentNode) ||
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

        var accessDecision = authorizationResolver.ResolveAccess(new NotesAccessRequest(
            OwnerUserId: ownerUserId,
            ActorUserId: actorUserId,
            WorkspaceId: workspaceId,
            RequestedBoardId: scopeRootBoardId,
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
                scopeRootBoardId,
                out var scopedConflictDocument,
                out var ancestryBoardIds) ||
            scopedConflictDocument is null)
        {
            return Results.Json(
                new
                {
                    error = "forbidden",
                    message = "Requested board scope is not readable."
                },
                statusCode: StatusCodes.Status403Forbidden);
        }

        return Results.Json(
            new
            {
                error = "version_conflict",
                current = new
                {
                    workspaceId = currentSnapshot.WorkspaceId,
                    ownerUserId,
                    version = currentSnapshot.Version,
                    updatedAt = currentSnapshot.UpdatedAt.ToUniversalTime().ToString("O"),
                    document = scopedConflictDocument,
                    scope = new
                    {
                        boardId = scopeRootBoardId,
                        ancestryBoardIds,
                        readableAncestors = NotesDocumentScope.GetReadableAncestors(
                            currentDocumentNode, scopeRootBoardId, accessDecision.EffectiveBoardScopeIds)
                    },
                    access = NotesEffectiveAccessMapper.ToAccessDto(
                        workspaceId,
                        accessDecision,
                        isWorkspaceOwner)
                }
            },
            statusCode: StatusCodes.Status409Conflict);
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
