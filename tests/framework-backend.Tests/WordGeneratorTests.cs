using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using SkiaSharp;
using Xunit;

namespace framework_backend.Tests;

public sealed class WordGeneratorTests
{
    // Compare decoded pixels captured from the previous renderer, not PNG encoder bytes.
    [Theory]
    [InlineData("/generate-word/AbZ", 563, 215,
        "3F87743313F9E5899B87022CF32F4611CF4FD1DB769A000A6CF990C3770DCD19",
        "0BA97CCBC84566C38EAD2225F892D4B04FB091CF0916CB9EFC733B12AA91CBFC")]
    [InlineData("/generate-word/AbZ?format=discord", 1370, 266,
        "745C26BD9C2CA14299D478FF7F1D86949EF0E4E3A7BB6F1E030E3542A7ED72F2",
        "15C2D2FDF4770D9DB411C38034FC4A1643B4F19A76BCA7B4060AA79686B1994E")]
    public async Task PreservesUnscaledGlyphsAndTransparency(
        string path, int width, int height, string alphaHash, string opaqueHash)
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
        var opaque = pixels.Where(pixel => pixel.Alpha == 255)
            .SelectMany(pixel => new[] { pixel.Red, pixel.Green, pixel.Blue }).ToArray();
        Assert.Equal(opaqueHash, Convert.ToHexString(SHA256.HashData(opaque)));
    }

    private static async Task<TestFixture> CreateFixtureAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        WordGenerator.Configure(app);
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
