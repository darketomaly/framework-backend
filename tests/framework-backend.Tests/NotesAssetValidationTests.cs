using SkiaSharp;
using Xunit;

namespace framework_backend.Tests;

public sealed class NotesAssetValidationTests
{
    [Theory]
    [InlineData(SKEncodedImageFormat.Png, "image/png")]
    [InlineData(SKEncodedImageFormat.Jpeg, "image/jpeg")]
    [InlineData(SKEncodedImageFormat.Webp, "image/webp")]
    public async Task DecodesSupportedRasterFormats(SKEncodedImageFormat format, string type)
    {
        var bytes = NotesAssetTestImages.Raster(format);
        Assert.Equal((2, 2), await NotesAssetValidation.ValidateImageAsync(
            NotesAssetTestImages.Asset(bytes, type), bytes, new(), default));
    }

    [Fact]
    public async Task ValidatesEveryGifFrameAndExactFrameLimit()
    {
        var bytes = NotesAssetTestImages.Gif(64);
        Assert.Equal((1, 1), await NotesAssetValidation.ValidateImageAsync(
            NotesAssetTestImages.Asset(bytes, "image/gif"), bytes, new(), default));
        bytes = NotesAssetTestImages.Gif(65);
        var error = await Assert.ThrowsAsync<NotesAssetException>(() =>
            NotesAssetValidation.ValidateImageAsync(NotesAssetTestImages.Asset(bytes, "image/gif"), bytes, new(), default));
        Assert.Equal("asset_dimensions_exceeded", error.Code);
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(2, 3)]
    public async Task EnforcesDimensionAndTotalPixelBudgets(int dimension, long pixels)
    {
        var bytes = NotesAssetTestImages.Raster();
        var error = await Assert.ThrowsAsync<NotesAssetException>(() =>
            NotesAssetValidation.ValidateImageAsync(NotesAssetTestImages.Asset(bytes), bytes,
                new() { MaxDimension = dimension, MaxDecodedPixels = pixels }, default));
        Assert.Equal(413, error.Status);
    }

    [Fact]
    public async Task RejectsMalformedImagesAndMimeDisagreement()
    {
        var bytes = NotesAssetTestImages.Raster();
        var mismatch = await Assert.ThrowsAsync<NotesAssetException>(() =>
            NotesAssetValidation.ValidateImageAsync(NotesAssetTestImages.Asset(bytes, "image/jpeg"), bytes, new(), default));
        Assert.Equal("invalid_asset_type", mismatch.Code);
        bytes = bytes[..24];
        var malformed = await Assert.ThrowsAsync<NotesAssetException>(() =>
            NotesAssetValidation.ValidateImageAsync(NotesAssetTestImages.Asset(bytes), bytes, new(), default));
        Assert.Equal("invalid_asset_image", malformed.Code);
    }

    [Fact]
    public async Task ChecksExactBytesAndBoundsChunkedStreams()
    {
        var bytes = NotesAssetTestImages.Raster();
        var identity = NotesAssetTestImages.Asset(bytes);
        var corrupt = bytes.ToArray();
        corrupt[^1] ^= 1;
        Assert.Equal("asset_identity_mismatch",
            Assert.Throws<NotesAssetException>(() => NotesAssetValidation.VerifyIdentity(identity, corrupt)).Code);
        using var shortBody = new MemoryStream(bytes);
        Assert.Equal("invalid_asset_length", (await Assert.ThrowsAsync<NotesAssetException>(() =>
            NotesAssetValidation.ReadBoundedAsync(shortBody, bytes.Length + 1, default))).Code);
        using var longBody = new MemoryStream(bytes);
        Assert.Equal(413, (await Assert.ThrowsAsync<NotesAssetException>(() =>
            NotesAssetValidation.ReadAtMostAsync(longBody, bytes.Length - 1, default))).Status);
    }

    [Fact]
    public async Task RejectsBrokenPixelPayloadEvenWhenItsImageHeaderIsRecognizable()
    {
        var bytes = NotesAssetTestImages.Raster();
        bytes[bytes.AsSpan().IndexOf("IDAT"u8) + 4] = 0;
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        Assert.NotNull(codec);
        Assert.Equal(2, codec.Info.Width);
        var error = await Assert.ThrowsAsync<NotesAssetException>(() =>
            NotesAssetValidation.ValidateImageAsync(NotesAssetTestImages.Asset(bytes), bytes, new(), default));
        Assert.Equal("invalid_asset_image", error.Code);
    }

    [Fact]
    public async Task RejectsFramesThatEscapeTheLogicalCanvasPixelBudget()
    {
        var bytes = NotesAssetTestImages.Gif(2);
        bytes[55] = 32;
        bytes[57] = 32;
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        Assert.NotNull(codec);
        Assert.Equal(1, codec.Info.Width);
        Assert.Equal(1, codec.FrameInfo[1].FrameRect.Width);
        var error = await Assert.ThrowsAsync<NotesAssetException>(() =>
            NotesAssetValidation.ValidateImageAsync(NotesAssetTestImages.Asset(bytes, "image/gif"), bytes, new(), default));
        Assert.Equal("asset_dimensions_exceeded", error.Code);
    }

    [Fact]
    public void ReleasesActorAndGlobalLeasesWithoutQueueingOrDoubleRelease()
    {
        var limiter = new NotesAssetWorkLimiter(new() { MaxConcurrentWrites = 2, MaxWritesPerActor = 1 });
        var first = limiter.Enter(1, true);
        Assert.Equal(429, Assert.Throws<NotesAssetException>(() => limiter.Enter(1, true)).Status);
        using var second = limiter.Enter(2, true);
        Assert.Equal(429, Assert.Throws<NotesAssetException>(() => limiter.Enter(3, true)).Status);
        using var read = limiter.Enter(1, false);
        first.Dispose();
        first.Dispose();
        using var replacement = limiter.Enter(3, true);
    }
}
