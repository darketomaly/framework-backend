namespace framework_backend;

public static class NotesBoardLinksApi
{
    public static void Configure(WebApplication app)
    {
        app.MapGet("/v1/notes/share/resolve-board-link", HandleResolveBoardLink)
            .RequireCors(NotesDocumentApi.NotesCorsPolicyName);
    }

    private static async Task<IResult> HandleResolveBoardLink(
        HttpContext context,
        INotesBoardLinkRepository boardLinkRepository,
        CancellationToken cancellationToken)
    {
        var rawBoardId = context.Request.Query.TryGetValue("boardId", out var boardValues)
            ? boardValues.ToString()
            : null;
        if (!NotesSharingContracts.TryNormalizeBoardLinkBoardId(
                rawBoardId,
                out var boardId,
                out var boardIdError))
        {
            return Results.BadRequest(new
            {
                error = "invalid_board_id",
                message = boardIdError
            });
        }

        try
        {
            var matches = await boardLinkRepository.ListByBoardIdAsync(boardId, cancellationToken);
            if (matches.Count == 0)
            {
                return Results.NotFound(new
                {
                    error = "board_not_found",
                    message = "No board exists for the provided boardId."
                });
            }

            if (matches.Count > 1)
            {
                return Results.Json(
                    new
                    {
                        error = "board_id_not_unique",
                        message = "boardId currently matches multiple notes documents and cannot be resolved."
                    },
                    statusCode: StatusCodes.Status409Conflict);
            }

            var match = matches[0];
            return Results.Ok(new ResolveNotesBoardLinkResponseDto(
                WorkspaceId: match.WorkspaceId,
                OwnerUserId: match.OwnerUserId,
                BoardId: match.BoardId,
                BoardTitle: match.BoardTitle));
        }
        catch (NotesRepositoryUnavailableException exception)
        {
            Console.WriteLine($"[NotesBoardLinksApi] GET failed: {exception.Message}");
            return Results.Json(
                new
                {
                    error = "storage_unavailable",
                    message = "Notes storage is unavailable right now."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
