using System.Security.Cryptography;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace framework_backend.Tests;

internal static class NotesAssetTestImages
{
    public static byte[] Raster(SKEncodedImageFormat format = SKEncodedImageFormat.Png, int width = 2, int height = 2, bool noise = false)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Blue);
        if (noise)
        {
            var pixels = new byte[bitmap.ByteCount];
            new Random(1).NextBytes(pixels);
            Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 90);
        return data.ToArray();
    }

    public static byte[] Gif(int frames)
    {
        using var stream = new MemoryStream();
        stream.Write("GIF89a"u8);
        stream.Write([1, 0, 1, 0, 128, 0, 0, 0, 0, 0, 255, 255, 255]);
        for (var i = 0; i < frames; i++)
            stream.Write([33, 249, 4, 0, 0, 0, 0, 0, 44, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 68, 1, 0]);
        stream.WriteByte(59);
        return stream.ToArray();
    }

    public static NotesAsset Asset(byte[] bytes, string type = "image/png", long owner = 8101, long actor = 8101,
        string board = "company", string workspace = "default", string state = "pending") =>
        new(Guid.NewGuid(), owner, workspace, actor, board, type, bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), state,
            state == "pending" ? null : 2, state == "pending" ? null : 2,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(24));
}

public sealed partial class NotesShareGrantsApiTests
{
    private sealed class TestAssetRepository : INotesAssetRepository
    {
        private readonly object _gate = new();
        public Dictionary<Guid, NotesAsset> Rows { get; } = [];
        public bool FailNextUploadCommit { get; set; }

        public Task<NotesAsset?> GetAsync(Guid id, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (_gate) return Task.FromResult(Rows.GetValueOrDefault(id));
        }

        public Task<NotesAsset> ReserveAsync(NotesAsset asset, long maxOwnerBytes, int maxPending, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (Rows.TryGetValue(asset.Id, out var previous))
                {
                    if (!NotesAssetContracts.SameIdentity(asset, previous))
                        throw new NotesAssetException("asset_identity_conflict", "Conflicting identity.", 409);
                    return Task.FromResult(previous);
                }
                var scope = Rows.Values.Where(row => row.OwnerUserId == asset.OwnerUserId && row.WorkspaceId == asset.WorkspaceId);
                if (scope.Sum(row => row.ByteLength) > maxOwnerBytes - asset.ByteLength ||
                    scope.Count(row => row.CreatedByUserId == asset.CreatedByUserId &&
                        row.State != "finalized" && row.ExpiresAt > DateTimeOffset.UtcNow) >= maxPending)
                    throw new NotesAssetException("asset_quota_exceeded", "Quota exceeded.", 409);
                Rows.Add(asset.Id, asset);
                return Task.FromResult(asset);
            }
        }

        public Task<NotesAsset> SetUploadedAsync(Guid id, int width, int height, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (FailNextUploadCommit)
                {
                    FailNextUploadCommit = false;
                    throw new NotesRepositoryUnavailableException("Synthetic lost metadata commit.");
                }
                var row = Rows[id];
                if (row.State != "finalized") Rows[id] = row with { State = "uploaded", Width = width, Height = height };
                return Task.FromResult(Rows[id]);
            }
        }

        public Task<NotesAsset> FinalizeAsync(Guid id, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                var row = Rows[id];
                if (row.State == "uploaded") Rows[id] = row with { State = "finalized" };
                return Task.FromResult(Rows[id]);
            }
        }
    }

    private sealed class TestAssetStore : INotesAssetObjectStore
    {
        public bool IsConfigured { get; set; } = true;
        public bool FailRead { get; set; }
        public bool FailPut { get; set; }
        public bool HoldPut { get; set; }
        public bool HoldRead { get; set; }
        public TaskCompletionSource PutStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Dictionary<Guid, byte[]> Objects { get; } = [];
        public int Puts { get; private set; }
        public int Reads { get; private set; }

        public async Task PutAsync(NotesAsset asset, byte[] bytes, CancellationToken token)
        {
            Puts++;
            if (FailPut) throw new NotesAssetException("asset_storage_unavailable", "Synthetic unavailable provider.", 503);
            if (HoldPut)
            {
                PutStarted.TrySetResult();
                await ReleasePut.Task.WaitAsync(token);
            }
            Objects[asset.Id] = bytes.ToArray();
        }

        public async Task<byte[]> ReadAsync(NotesAsset asset, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Reads++;
            if (FailRead || !Objects.TryGetValue(asset.Id, out var bytes))
                throw new NotesAssetException("asset_storage_unavailable", "Synthetic missing object.", 503);
            if (HoldRead)
            {
                ReadStarted.TrySetResult();
                await ReleaseRead.Task.WaitAsync(token);
            }
            return bytes.ToArray();
        }
    }
}
