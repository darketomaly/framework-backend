using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Cors;

namespace framework_backend;

public static class AuthUserContactApi
{
    public static void Configure(WebApplication app)
    {
        app.MapPost("/v1/auth/contact", HandlePostContact).WithMetadata(new DisableCorsAttribute());
    }

    private static async Task<IResult> HandlePostContact(
        HttpContext context,
        ISessionCookieAuthenticator sessionAuthenticator,
        IAuthUserContactRepository contacts,
        ILogger<Program> logger,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var authentication = sessionAuthenticator.Authenticate(context.Request);
        if (authentication.Status == SessionAuthenticationStatus.Misconfigured)
        {
            return Results.Json(new { error = "auth_not_configured" }, statusCode: 503);
        }
        if (authentication.Status != SessionAuthenticationStatus.Authenticated || authentication.User is null)
        {
            return Results.Json(new { error = "unauthorized" }, statusCode: 401);
        }

        var user = authentication.User;
        var contact = user.NotificationContact;
        if (contact is null)
        {
            return Results.Json(new { error = "verified_contact_required" }, statusCode: 409);
        }
        if (user.Id <= 0 || (contact.Email is not null &&
            (contact.Email.Length > 320 || contact.Email != contact.Email.Trim() ||
             !new EmailAddressAttribute().IsValid(contact.Email))))
        {
            return Results.Json(new { error = "invalid_verified_contact" }, statusCode: 400);
        }

        try
        {
            await contacts.UpsertAsync(new AuthUserContact(user.Id, contact.Email, contact.CheckedAt), cancellationToken);
            return Results.NoContent();
        }
        catch (AuthContactStorageException)
        {
            logger.LogError("Notification contact storage is unavailable for GitHub user {UserId}.", user.Id);
            return Results.Json(new { error = "contact_storage_unavailable" }, statusCode: 503);
        }
    }
}
