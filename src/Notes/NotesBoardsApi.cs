namespace framework_backend;

public static class NotesBoardsApi
{
    public static void Configure(WebApplication app)
    {
        app.MapGet("/v1/notes/boards", HandleListBoards)
            .RequireCors(NotesDocumentApi.NotesCorsPolicyName);
    }

    private static async Task<IResult> HandleListBoards(
        HttpContext context,
        ISessionCookieAuthenticator sessionAuthenticator,
        INotesBoardListingRepository boardRepository,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var auth = sessionAuthenticator.Authenticate(context.Request);
        if (auth.Status == SessionAuthenticationStatus.Misconfigured)
            return Results.Json(new NotesSharingErrorResponseDto(
                "auth_not_configured", auth.Message ?? "Session authentication is not configured."),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        if (auth.Status != SessionAuthenticationStatus.Authenticated || auth.User is null)
            return Results.Json(new NotesSharingErrorResponseDto(
                "unauthorized", "A valid authenticated session cookie is required."),
                statusCode: StatusCodes.Status401Unauthorized);

        foreach (var name in new[] { "query", "limit", "cursor" })
            if (context.Request.Query.TryGetValue(name, out var values) && values.Count != 1)
                return Results.BadRequest(new NotesSharingErrorResponseDto(
                    $"invalid_{name}", $"{name} must be supplied only once."));

        string? ReadQuery(string name) => context.Request.Query.TryGetValue(name, out var value) ? value.ToString() : null;
        var actorUserId = auth.User.Id;
        if (!NotesBoardListingContracts.TryParseRequest(actorUserId,
                ReadQuery("query"), ReadQuery("limit"), ReadQuery("cursor"), out var request, out var error))
            return Results.BadRequest(error);

        try
        {
            var page = await boardRepository.ListAccessibleAsync(actorUserId, request, cancellationToken);
            var nextCursor = page.HasMore
                ? NotesBoardListingContracts.CreateCursor(actorUserId, request.Query, page.Boards[^1])
                : null;
            return Results.Ok(new ListNotesAccessibleBoardsResponseDto(
                NotesBoardListingContracts.ContractVersion, page.Boards, nextCursor));
        }
        catch (NotesRepositoryUnavailableException exception)
        {
            Console.WriteLine($"[NotesBoardsApi] GET failed: {exception.Message}");
            return Results.Json(new NotesSharingErrorResponseDto(
                "storage_unavailable", "Notes storage is unavailable right now."),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
