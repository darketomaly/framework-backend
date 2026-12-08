using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace framework_backend.Tests;

public sealed class NotesBoardLinksApiTests
{
    [Fact]
    public async Task ResolveBoardLink_WithIndexedBoard_ReturnsOwnerWorkspaceAndTitle()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.BoardLinks.Add(new NotesBoardLinkIndexRecord(
            OwnerUserId: 4201,
            WorkspaceId: "default",
            BoardId: "company",
            BoardTitle: "Company",
            SourceDocumentUpdatedAt: DateTimeOffset.UtcNow,
            Depth: 1));

        var response = await fixture.Client.GetAsync("/v1/notes/share/resolve-board-link?boardId=company");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("default", json.RootElement.GetProperty("workspaceId").GetString());
        Assert.Equal(4201, json.RootElement.GetProperty("ownerUserId").GetInt64());
        Assert.Equal("company", json.RootElement.GetProperty("boardId").GetString());
        Assert.Equal("Company", json.RootElement.GetProperty("boardTitle").GetString());
    }

    [Fact]
    public async Task ResolveBoardLink_WithMissingBoard_ReturnsNotFound()
    {
        await using var fixture = await CreateFixtureAsync();

        var response = await fixture.Client.GetAsync("/v1/notes/share/resolve-board-link?boardId=missing");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("board_not_found", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ResolveBoardLink_WithAmbiguousBoardId_ReturnsConflict()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.BoardLinks.Add(new NotesBoardLinkIndexRecord(
            OwnerUserId: 5001,
            WorkspaceId: "default",
            BoardId: "company",
            BoardTitle: "Company",
            SourceDocumentUpdatedAt: DateTimeOffset.UtcNow,
            Depth: 1));
        fixture.BoardLinks.Add(new NotesBoardLinkIndexRecord(
            OwnerUserId: 5002,
            WorkspaceId: "default",
            BoardId: "company",
            BoardTitle: "Company Duplicate",
            SourceDocumentUpdatedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            Depth: 1));

        var response = await fixture.Client.GetAsync("/v1/notes/share/resolve-board-link?boardId=company");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("board_id_not_unique", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ResolveBoardLink_WithInvalidBoardId_ReturnsBadRequest()
    {
        await using var fixture = await CreateFixtureAsync();

        var response = await fixture.Client.GetAsync("/v1/notes/share/resolve-board-link?boardId=invalid/board");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_board_id", json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ResolveBoardLink_WithoutBoardId_ReturnsBadRequest()
    {
        await using var fixture = await CreateFixtureAsync();

        var response = await fixture.Client.GetAsync("/v1/notes/share/resolve-board-link");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_board_id", json.RootElement.GetProperty("error").GetString());
    }

    private static async Task<TestFixture> CreateFixtureAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        var boardLinks = new InMemoryNotesBoardLinkRepository();
        builder.Services.AddCors(options =>
        {
            options.AddPolicy(NotesDocumentApi.NotesCorsPolicyName, policy =>
            {
                policy.WithOrigins(NotesDocumentApi.AllowedOrigins)
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .AllowCredentials();
            });
        });
        builder.Services.AddSingleton<INotesBoardLinkRepository>(boardLinks);

        var app = builder.Build();
        app.UseCors();
        NotesBoardLinksApi.Configure(app);
        await app.StartAsync();

        return new TestFixture(app, app.GetTestClient(), boardLinks);
    }

    private sealed class TestFixture : IAsyncDisposable
    {
        public TestFixture(
            WebApplication app,
            HttpClient client,
            InMemoryNotesBoardLinkRepository boardLinks)
        {
            App = app;
            Client = client;
            BoardLinks = boardLinks;
        }

        public WebApplication App { get; }
        public HttpClient Client { get; }
        public InMemoryNotesBoardLinkRepository BoardLinks { get; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private sealed class InMemoryNotesBoardLinkRepository : INotesBoardLinkRepository
    {
        private readonly object _lock = new();
        private readonly List<NotesBoardLinkIndexRecord> _boardLinks = [];

        public Task<IReadOnlyList<NotesBoardLinkIndexRecord>> ListByBoardIdAsync(
            string boardId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var matching = _boardLinks
                    .Where(link => string.Equals(link.BoardId, boardId, StringComparison.Ordinal))
                    .OrderByDescending(link => link.SourceDocumentUpdatedAt)
                    .ThenBy(link => link.OwnerUserId)
                    .ThenBy(link => link.WorkspaceId, StringComparer.Ordinal)
                    .Take(2)
                    .ToArray();
                return Task.FromResult<IReadOnlyList<NotesBoardLinkIndexRecord>>(matching);
            }
        }

        public void Add(NotesBoardLinkIndexRecord boardLink)
        {
            lock (_lock)
            {
                _boardLinks.Add(boardLink);
            }
        }
    }
}
