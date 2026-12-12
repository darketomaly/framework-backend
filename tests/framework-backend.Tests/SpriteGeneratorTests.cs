using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using SkiaSharp;
using Xunit;

namespace framework_backend.Tests;

public sealed class SpriteGeneratorTests
{
    // Compare decoded pixels captured from the previous renderer, not PNG encoder bytes.
    [Theory]
    [InlineData("/generate-word/AbZ", 563, 215,
        "3F87743313F9E5899B87022CF32F4611CF4FD1DB769A000A6CF990C3770DCD19",
        "0BA97CCBC84566C38EAD2225F892D4B04FB091CF0916CB9EFC733B12AA91CBFC")]
    [InlineData("/generate-word/AbZ?format=discord", 1370, 266,
        "745C26BD9C2CA14299D478FF7F1D86949EF0E4E3A7BB6F1E030E3542A7ED72F2",
        "15C2D2FDF4770D9DB411C38034FC4A1643B4F19A76BCA7B4060AA79686B1994E")]
    [InlineData("/generate-wt-image?text=AZ09", 1215, 370,
        "2901E512684396467602BD8BC0240DCCF7C81CB504AB9D1027683DB311D1EFDA", null)]
    public async Task PreservesUnscaledGlyphsAndTransparency(
        string path, int width, int height, string alphaHash, string? opaqueHash)
    {
        await using var fixture = await CreateFixtureAsync();
        using var response = await fixture.Client.GetAsync(path);

        response.EnsureSuccessStatusCode();
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        using var bitmap = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync());
        Assert.NotNull(bitmap);
        Assert.Equal((width, height), (bitmap.Width, bitmap.Height));
        var pixels = bitmap.Pixels;
        Assert.Contains(pixels, pixel => pixel.Alpha == 0);
        Assert.Contains(pixels, pixel => pixel.Alpha > 0 && pixel.Red + pixel.Green + pixel.Blue > 0);
        var alpha = pixels.Select(pixel => pixel.Alpha).ToArray();
        Assert.Equal(alphaHash, Convert.ToHexString(SHA256.HashData(alpha)));
        if (opaqueHash is not null)
        {
            var opaque = pixels.Where(pixel => pixel.Alpha == 255)
                .SelectMany(pixel => new[] { pixel.Red, pixel.Green, pixel.Blue }).ToArray();
            Assert.Equal(opaqueHash, Convert.ToHexString(SHA256.HashData(opaque)));
        }
    }

    [Theory]
    [InlineData("AZ09")]
    [InlineData("A Z 0 9")]
    public async Task FitsResizedWtGlyphsOnTransparentDiscordCanvas(string text)
    {
        await using var fixture = await CreateFixtureAsync();
        using var response = await fixture.Client.GetAsync(
            $"/generate-wt-image?text={Uri.EscapeDataString(text)}&format=discord");
        response.EnsureSuccessStatusCode();
        using var bitmap = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync());
        Assert.NotNull(bitmap);
        Assert.Equal((1370, 266), (bitmap.Width, bitmap.Height));
        var occupied = bitmap.Pixels.Select((pixel, index) => (pixel, index))
            .Where(entry => entry.pixel.Alpha > 0).Select(entry => entry.index).ToArray();
        Assert.NotEmpty(occupied);
        var top = occupied.Min(index => index / bitmap.Width);
        var bottom = occupied.Max(index => index / bitmap.Width);
        var left = occupied.Min(index => index % bitmap.Width);
        var right = occupied.Max(index => index % bitmap.Width);
        Assert.InRange(top, 11, 14);
        Assert.InRange(bottom, 251, 254);
        Assert.InRange((left + right) / 2, bitmap.Width / 2 - 20, bitmap.Width / 2 + 20);
        Assert.InRange(right - left, 800, bitmap.Width - 24);
    }

    private static async Task<TestFixture> CreateFixtureAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        WordGenerator.Configure(app);
        WtTextGenerator.Configure(app);
        await app.StartAsync();
        return new TestFixture(app, app.GetTestClient());
    }

    private sealed class TestFixture(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
