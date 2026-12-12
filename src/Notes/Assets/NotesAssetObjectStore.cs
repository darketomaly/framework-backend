using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace framework_backend;

public interface INotesAssetObjectStore
{
    bool IsConfigured { get; }
    Task PutAsync(NotesAsset asset, byte[] bytes, CancellationToken cancellationToken);
    Task<byte[]> ReadAsync(NotesAsset asset, CancellationToken cancellationToken);
}

public sealed class S3NotesAssetObjectStore : INotesAssetObjectStore, IDisposable
{
    private readonly IAmazonS3? _client;
    private readonly string _bucket;
    public bool IsConfigured => _client is not null;

    public S3NotesAssetObjectStore(NotesAssetOptions options)
    {
        _bucket = options.Bucket;
        if (!options.HasStorageConfiguration) return;
        _client = new AmazonS3Client(new BasicAWSCredentials(options.AccessKeyId, options.SecretAccessKey),
            new AmazonS3Config
            {
                ServiceURL = options.Endpoint,
                AuthenticationRegion = options.Region,
                ForcePathStyle = options.ForcePathStyle,
                MaxErrorRetry = 2,
                Timeout = TimeSpan.FromSeconds(options.DeadlineSeconds),
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
            });
    }

    public S3NotesAssetObjectStore(IAmazonS3 client, string bucket)
    {
        _client = client;
        _bucket = bucket;
    }

    public static string ObjectKey(NotesAsset asset) => $"notes/v1/{asset.OwnerUserId}/{asset.Id:D}/{asset.Sha256}";

    public async Task PutAsync(NotesAsset asset, byte[] bytes, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        using var stream = new MemoryStream(bytes, writable: false);
        try
        {
            await _client!.PutObjectAsync(new PutObjectRequest
            {
                BucketName = _bucket, Key = ObjectKey(asset), InputStream = stream,
                ContentType = asset.ContentType, AutoCloseStream = false, UseChunkEncoding = false
            }, cancellationToken);
        }
        catch (AmazonS3Exception exception)
        {
            throw Unavailable(exception);
        }
        catch (HttpRequestException exception)
        {
            throw Unavailable(exception);
        }
        catch (IOException exception)
        {
            throw Unavailable(exception);
        }
    }

    public async Task<byte[]> ReadAsync(NotesAsset asset, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        try
        {
            using var response = await _client!.GetObjectAsync(_bucket, ObjectKey(asset), cancellationToken);
            if (response.ContentLength != asset.ByteLength || response.Headers.ContentType != asset.ContentType)
                throw new NotesAssetException("asset_integrity_error", "Stored asset metadata does not match its identity.", 503);
            return await NotesAssetValidation.ReadBoundedAsync(response.ResponseStream, asset.ByteLength, cancellationToken);
        }
        catch (NotesAssetException exception) when (exception.Code == "invalid_asset_length")
        {
            throw new NotesAssetException("asset_integrity_error", "Retained object stream does not match the asset identity.", 503, exception);
        }
        catch (AmazonS3Exception exception)
        {
            throw new NotesAssetException(exception.StatusCode == HttpStatusCode.NotFound ? "asset_object_missing" : "asset_storage_unavailable",
                "Asset storage is unavailable or the retained object is missing.", 503, exception);
        }
        catch (HttpRequestException exception)
        {
            throw Unavailable(exception);
        }
        catch (IOException exception)
        {
            throw Unavailable(exception);
        }
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured) throw new NotesAssetException("asset_storage_not_configured",
            "Private asset storage has not been enabled and configured.", 503);
    }

    private static NotesAssetException Unavailable(Exception exception) =>
        new("asset_storage_unavailable", "Private asset storage is unavailable. Retry the same asset operation.", 503, exception);

    public void Dispose() => _client?.Dispose();
}
