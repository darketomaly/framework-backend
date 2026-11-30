namespace framework_backend;

public static class NotesUserSuggestionsApi
{
    private const int DefaultLimit = 5;

    public static void Configure(WebApplication app)
    {
        app.MapGet("/v1/notes/share/user-suggestions", HandleGetUserSuggestions)
            .RequireCors(NotesDocumentApi.NotesCorsPolicyName);
    }

    private static async Task<IResult> HandleGetUserSuggestions(
        HttpContext context,
        ISessionCookieAuthenticator sessionAuthenticator,
        INotesPublicUserLookupClient lookupClient,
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

        var rawQuery = context.Request.Query.TryGetValue("q", out var qValues)
            ? qValues.ToString()
            : string.Empty;
        var normalizedQuery = NormalizeQuery(rawQuery);
        if (normalizedQuery.Length == 0)
        {
            return Results.Ok(new
            {
                query = normalizedQuery,
                suggestions = Array.Empty<object>()
            });
        }

        if (normalizedQuery.Length > 39 ||
            normalizedQuery.Any(character => !(char.IsLetterOrDigit(character) || character == '-')))
        {
            return Results.BadRequest(new
            {
                error = "invalid_query",
                message = "q must contain only letters, numbers, and hyphens, up to 39 characters."
            });
        }

        var rawLimit = context.Request.Query.TryGetValue("limit", out var limitValues)
            ? limitValues.ToString()
            : null;
        var limit = DefaultLimit;
        if (!string.IsNullOrWhiteSpace(rawLimit))
        {
            if (!int.TryParse(rawLimit, out limit) || limit < 1 || limit > 10)
            {
                return Results.BadRequest(new
                {
                    error = "invalid_limit",
                    message = "limit must be an integer between 1 and 10."
                });
            }
        }

        if (normalizedQuery.Length < 2)
        {
            return Results.Ok(new
            {
                query = normalizedQuery,
                suggestions = Array.Empty<object>()
            });
        }

        try
        {
            var suggestions = await lookupClient.SearchGitHubUsersAsync(
                normalizedQuery,
                limit,
                cancellationToken);

            return Results.Ok(new
            {
                query = normalizedQuery,
                suggestions = suggestions.Select(suggestion => new
                {
                    userId = suggestion.UserId,
                    login = suggestion.Login,
                    avatarUrl = suggestion.AvatarUrl,
                    profileUrl = suggestion.ProfileUrl
                })
            });
        }
        catch (NotesRepositoryUnavailableException exception)
        {
            Console.WriteLine($"[NotesUserSuggestionsApi] GET failed: {exception.Message}");
            return Results.Json(
                new
                {
                    error = "lookup_unavailable",
                    message = "User lookup is unavailable right now."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static string NormalizeQuery(string query)
    {
        var normalized = query.Trim();
        if (normalized.StartsWith('@'))
        {
            normalized = normalized[1..].Trim();
        }

        return normalized;
    }
}
