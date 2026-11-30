using System.Text.Json;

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

        try
        {
            var current = await notesDocumentService.GetCurrentAsync(
                authResult.User.Id,
                workspaceId,
                cancellationToken);
            if (current is null)
            {
                return Results.Ok(new
                {
                    workspaceId,
                    version = 0,
                    updatedAt = (string?)null,
                    document = (object?)null
                });
            }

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
                version = current.Version,
                updatedAt = current.UpdatedAt.ToUniversalTime().ToString("O"),
                document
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

        var documentJson = payload.Document.GetRawText();

        try
        {
            var saveResult = await notesDocumentService.SaveAsync(
                authResult.User.Id,
                workspaceId,
                payload.BaseVersion.Value,
                documentJson,
                cancellationToken);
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
