using System.Security.Cryptography;
using SkiaSharp;

namespace framework_backend;

public static class NotesAssetValidation
{
    public static async Task<byte[]> ReadBoundedAsync(Stream stream, long expectedLength, CancellationToken token)
    {
        var bytes = await ReadAtMostAsync(stream, expectedLength, token);
        if (bytes.LongLength != expectedLength)
            throw new NotesAssetException("invalid_asset_length", "Asset bytes do not match the reserved size.");
        return bytes;
    }

    public static async Task<byte[]> ReadAtMostAsync(Stream stream, long maxLength, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, token);
            if (read == 0) break;
            if (output.Length + read > maxLength)
                throw new NotesAssetException("invalid_asset_length", "Asset bytes exceed the reserved size.", 413);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        return output.ToArray();
    }

    public static void VerifyIdentity(NotesAsset asset, byte[] bytes)
    {
        if (bytes.LongLength != asset.ByteLength ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new NotesAssetException("asset_identity_mismatch", "Asset bytes do not match the reserved SHA-256 and size.", 409);
    }

    public static Task<(int Width, int Height)> ValidateImageAsync(
        NotesAsset asset, byte[] bytes, NotesAssetOptions options, CancellationToken token)
    {
        VerifyIdentity(asset, bytes);
        token.ThrowIfCancellationRequested();
        // Decoder metadata clips GIF frame rectangles to the logical canvas.
        var gifFrames = bytes.AsSpan().StartsWith("GIF87a"u8) || bytes.AsSpan().StartsWith("GIF89a"u8)
            ? NotesGifValidation.Validate(bytes, options) : (int?)null;
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data)
            ?? throw new NotesAssetException("invalid_asset_image", "Asset bytes are not a supported raster image.", 415);
        var info = codec.Info;
        var frames = Math.Max(1, codec.FrameCount);
        if (gifFrames.HasValue && gifFrames.Value != frames)
            throw new NotesAssetException("invalid_asset_image", "GIF frames do not match the complete encoded container.", 415);
        if (info.Width < 1 || info.Height < 1 || info.Width > options.MaxDimension || info.Height > options.MaxDimension ||
            frames > options.MaxFrames || (long)info.Width * info.Height * frames > options.MaxDecodedPixels)
            throw new NotesAssetException("asset_dimensions_exceeded", "Image dimensions or decoded frame budget exceed the configured limits.", 413);
        var mime = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png => "image/png",
            SKEncodedImageFormat.Jpeg => "image/jpeg",
            SKEncodedImageFormat.Webp => "image/webp",
            SKEncodedImageFormat.Gif => "image/gif",
            _ => null
        };
        if (mime != asset.ContentType)
            throw new NotesAssetException("invalid_asset_type", "Image bytes do not match the reserved media type.", 415);
        foreach (var frame in codec.FrameInfo)
        {
            if (!frame.FullyRecieved)
                throw new NotesAssetException("invalid_asset_image", "Asset contains an incomplete image frame.", 415);
            var rectangle = frame.FrameRect;
            if (rectangle.Left < 0 || rectangle.Top < 0 || rectangle.Width < 1 || rectangle.Height < 1 ||
                rectangle.Right > info.Width || rectangle.Bottom > info.Height)
                throw new NotesAssetException("asset_dimensions_exceeded", "Frame bounds exceed the validated image canvas.", 413);
        }
        using var bitmap = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var pixels = bitmap.GetPixels();
        if (pixels == IntPtr.Zero)
            throw new NotesAssetException("asset_memory_unavailable", "Raster validation memory is unavailable.", 503);
        for (var frame = 0; frame < frames; frame++)
        {
            token.ThrowIfCancellationRequested();
            if (codec.GetPixels(bitmap.Info, pixels, new SKCodecOptions(frame)) != SKCodecResult.Success)
                throw new NotesAssetException("invalid_asset_image", "Asset image or one of its frames is malformed.", 415);
        }
        return Task.FromResult((info.Width, info.Height));
    }
}
