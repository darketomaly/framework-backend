using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace framework_backend.Tests;

public sealed class ContactEmailTests
{
    private const string WebsiteOrigin = "https://darketomaly.com";

    [Theory]
    [InlineData("bot", HttpStatusCode.OK)]
    [InlineData("", HttpStatusCode.BadRequest)]
    public async Task PostContact_FromWebsite_IncludesCorsHeaders(string honeypot, HttpStatusCode expectedStatus)
    {
        await using var fixture = await CreateFixtureAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/contact");
        request.Headers.Add("Origin", WebsiteOrigin);
        request.Content = new MultipartFormDataContent
        {
            { new StringContent(honeypot), "website" }
        };

        using var response = await fixture.Client.SendAsync(request);

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal(WebsiteOrigin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("true", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Credentials")));
    }

    [Fact]
    public async Task CorsPreflight_FromWebsite_AllowsContactSubmission()
    {
        await using var fixture = await CreateFixtureAsync();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/contact");
        request.Headers.Add("Origin", WebsiteOrigin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "content-type");

        using var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(WebsiteOrigin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Contains("POST", response.Headers.GetValues("Access-Control-Allow-Methods"));
        Assert.Contains("content-type", response.Headers.GetValues("Access-Control-Allow-Headers"));
    }

    private static async Task<TestFixture> CreateFixtureAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpClient();
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("Website", policy =>
            {
                policy.SetIsOriginAllowed(_ => true)
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .AllowCredentials();
            });
        });

        var app = builder.Build();
        app.UseCors();
        ContactEmail.Configure(app);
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
