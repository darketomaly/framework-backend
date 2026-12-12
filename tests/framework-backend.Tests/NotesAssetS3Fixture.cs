using System.Security.Cryptography;
using System.Text;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace framework_backend.Tests;

internal sealed class NotesAssetS3Fixture : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _directory;
    public string Address { get; private set; } = "";
    public bool LoseNextPutResponse { get; set; }
    public int Puts { get; private set; }
    public string LastAuthorization { get; private set; } = "";
    public string LastPayloadHash { get; private set; } = "";

    private NotesAssetS3Fixture(WebApplication app, string directory)
    {
        _app = app;
        _directory = directory;
    }

    public static async Task<NotesAssetS3Fixture> StartAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var fixture = new NotesAssetS3Fixture(builder.Build(), directory);
        fixture._app.MapPut("/{bucket}/{**key}", fixture.PutAsync);
        fixture._app.MapGet("/{bucket}/{**key}", fixture.ReadAsync);
        await fixture._app.StartAsync();
        fixture.Address = fixture._app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        return fixture;
    }

    public S3NotesAssetObjectStore CreateStore() => new(new AmazonS3Client(
        new BasicAWSCredentials("synthetic-asset-fixture-key", "synthetic-asset-fixture-secret"), new AmazonS3Config
        {
            ServiceURL = Address, AuthenticationRegion = "us-east-1", ForcePathStyle = true,
            MaxErrorRetry = 2, Timeout = TimeSpan.FromSeconds(10),
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        }), "notes-fixture");

    private async Task PutAsync(HttpContext context, string bucket, string key)
    {
        Puts++;
        LastAuthorization = context.Request.Headers.Authorization.ToString();
        LastPayloadHash = context.Request.Headers["x-amz-content-sha256"].ToString();
        using var bytes = new MemoryStream();
        await context.Request.Body.CopyToAsync(bytes, context.RequestAborted);
        await File.WriteAllBytesAsync(ObjectPath(bucket, key), bytes.ToArray(), context.RequestAborted);
        await File.WriteAllTextAsync(ObjectPath(bucket, key) + ".type", context.Request.ContentType, context.RequestAborted);
        if (LoseNextPutResponse)
        {
            LoseNextPutResponse = false;
            context.Abort();
            return;
        }
        context.Response.Headers.ETag = "\"synthetic-etag\"";
        context.Response.StatusCode = 200;
    }

    private async Task ReadAsync(HttpContext context, string bucket, string key)
    {
        var path = ObjectPath(bucket, key);
        if (!File.Exists(path))
        {
            context.Response.StatusCode = 404;
            context.Response.ContentType = "application/xml";
            await context.Response.WriteAsync("<Error><Code>NoSuchKey</Code><Message>Synthetic missing object</Message></Error>");
            return;
        }
        var bytes = await File.ReadAllBytesAsync(path, context.RequestAborted);
        context.Response.ContentType = await File.ReadAllTextAsync(path + ".type", context.RequestAborted);
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
    }

    private string ObjectPath(string bucket, string key) =>
        Path.Combine(_directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bucket + ":" + key))));

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
