namespace framework_backend;

public static class SessionAuthApi
{
    public static void Configure(WebApplication app)
    {
        app.MapGet("/v1/auth/session", HandleGetSession)
            .RequireCors(NotesDocumentApi.NotesCorsPolicyName);
    }

    private static IResult HandleGetSession(
        HttpRequest request,
        ISessionCookieAuthenticator sessionAuthenticator)
    {
        var authResult = sessionAuthenticator.Authenticate(request);
        if (authResult.Status == SessionAuthenticationStatus.Misconfigured)
        {
            return Results.Json(
                new
                {
                    authenticated = false,
                    error = "auth_not_configured",
                    message = authResult.Message ?? "Session authentication is not configured."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (authResult.Status != SessionAuthenticationStatus.Authenticated || authResult.User is null)
        {
            return Results.Ok(new { authenticated = false });
        }

        return Results.Ok(new
        {
            authenticated = true,
            user = new
            {
                id = authResult.User.Id,
                login = authResult.User.Login,
                name = authResult.User.Name,
                email = authResult.User.Email,
                avatarUrl = authResult.User.AvatarUrl
            }
        });
    }
}
