using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace framework_backend;

public static class NotesAssetsApi
{
    private const int ManifestLimit = 4096;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static void Configure(WebApplication app)
    {
        app.MapPost("/v1/notes/assets", (HttpContext context, ISessionCookieAuthenticator auth, NotesAssetService assets) =>
            ExecuteAsync(context, auth, assets, true, async (actor, token) =>
            {
                var body = await ReadManifestAsync(context, token);
                var request = JsonSerializer.Deserialize<CreateNotesAssetRequest>(body, JsonOptions)
                    ?? throw new NotesAssetException("invalid_payload", "Asset manifest is required.");
                return Results.Ok(NotesAssetContracts.ToResponse(await assets.CreateAsync(request, actor, token)));
            })).RequireCors(NotesDocumentApi.NotesCorsPolicyName);
        app.MapPut("/v1/notes/assets/{assetId:guid}/content",
            (Guid assetId, HttpContext context, ISessionCookieAuthenticator auth, NotesAssetService assets) =>
                ExecuteAsync(context, auth, assets, true, async (actor, token) =>
                    Results.Ok(NotesAssetContracts.ToResponse(await assets.UploadAsync(assetId, actor,
                        context.Request.ContentType, context.Request.ContentLength, context.Request.Body, token)))))
            .RequireCors(NotesDocumentApi.NotesCorsPolicyName);
        app.MapPost("/v1/notes/assets/{assetId:guid}/finalize",
            (Guid assetId, HttpContext context, ISessionCookieAuthenticator auth, NotesAssetService assets) =>
                ExecuteAsync(context, auth, assets, true, async (actor, token) =>
                {
                    using var manifest = JsonDocument.Parse(await ReadManifestAsync(context, token));
                    if (manifest.RootElement.ValueKind != JsonValueKind.Object)
                        throw new NotesAssetException("invalid_payload", "Finalize body must be a JSON object.");
                    return Results.Ok(NotesAssetContracts.ToResponse(await assets.FinalizeAsync(assetId, actor, token)));
                })).RequireCors(NotesDocumentApi.NotesCorsPolicyName);
        app.MapGet("/v1/notes/assets/{assetId:guid}",
            (Guid assetId, HttpContext context, ISessionCookieAuthenticator auth, NotesAssetService assets) =>
                ExecuteAsync(context, auth, assets, false, async (actor, token) =>
                    Results.Ok(NotesAssetContracts.ToResponse(await assets.MetadataAsync(assetId, actor,
                        context.Request.Query["boardId"].ToString(), token)))))
            .RequireCors(NotesDocumentApi.NotesCorsPolicyName);
        app.MapGet("/v1/notes/assets/{assetId:guid}/content",
            (Guid assetId, HttpContext context, ISessionCookieAuthenticator auth, NotesAssetService assets) =>
                ExecuteAsync(context, auth, assets, false, async (actor, token) =>
                {
                    var result = await assets.ReadAsync(assetId, actor, context.Request.Query["boardId"].ToString(), token);
                    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                    context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
                    return Results.Bytes(result.Bytes, result.Asset.ContentType);
                })).RequireCors(NotesDocumentApi.NotesCorsPolicyName);
    }

    private static async Task ExecuteAsync(HttpContext context, ISessionCookieAuthenticator authenticator,
        NotesAssetService assets, bool write, Func<long, CancellationToken, Task<IResult>> operation)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        var authentication = authenticator.Authenticate(context.Request);
        if (authentication.Status == SessionAuthenticationStatus.Misconfigured)
        {
            await Results.Json(new NotesAssetError("auth_not_configured", "Session authentication is not configured."),
                statusCode: 503).ExecuteAsync(context);
            return;
        }
        if (authentication.Status != SessionAuthenticationStatus.Authenticated || authentication.User is null)
        {
            await Results.Json(new NotesAssetError("unauthorized", "A valid authenticated session cookie is required."),
                statusCode: 401).ExecuteAsync(context);
            return;
        }
        var requestAborted = context.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(assets.DeadlineSeconds));
        IResult error;
        try
        {
            using var lease = assets.Enter(authentication.User.Id, write);
            context.RequestAborted = deadline.Token;
            var bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (write && bodyLimit is { IsReadOnly: false })
                bodyLimit.MaxRequestBodySize = HttpMethods.IsPut(context.Request.Method) ? assets.MaxBytes : ManifestLimit;
            var response = await operation(authentication.User.Id, deadline.Token);
            await response.ExecuteAsync(context);
            return;
        }
        catch (JsonException)
        {
            error = Results.Json(new NotesAssetError("invalid_json", "Request body must be valid JSON."), statusCode: 400);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        {
            error = Results.Json(new NotesAssetError("invalid_asset_length", "Request body exceeds the configured asset limit."), statusCode: 413);
        }
        catch (NotesAssetException exception)
        {
            if (exception.Status == 429) context.Response.Headers.RetryAfter = "1";
            if (exception.Status >= 500) LogFailure(context, exception.Code);
            error = Results.Json(new NotesAssetError(exception.Code, exception.Message), statusCode: exception.Status);
        }
        catch (NotesRepositoryUnavailableException)
        {
            LogFailure(context, "asset_metadata_unavailable");
            error = Results.Json(new NotesAssetError("asset_metadata_unavailable", "Asset metadata storage is unavailable."), statusCode: 503);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            LogFailure(context, "asset_timeout");
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }
            error = Results.Json(new NotesAssetError("asset_timeout", "Asset operation timed out. Retry the same identity."), statusCode: 504);
        }
        finally { context.RequestAborted = requestAborted; }
        await error.ExecuteAsync(context);
    }

    private static async Task<byte[]> ReadManifestAsync(HttpContext context, CancellationToken token)
    {
        if (context.Request.ContentType?.Split(';')[0].Trim().ToLowerInvariant() != "application/json")
            throw new NotesAssetException("invalid_content_type", "Asset manifests require application/json.", 415);
        return await NotesAssetValidation.ReadAtMostAsync(context.Request.Body, ManifestLimit, token);
    }

    private static void LogFailure(HttpContext context, string code) =>
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("NotesAssets")
            .LogError("Notes asset operation failed: {Code}", code);
}
