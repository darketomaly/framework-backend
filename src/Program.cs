using Discord;
using Discord.WebSocket;
namespace framework_backend;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddHttpClient();
        builder.Services.AddHttpClient(nameof(Smtp2GoEmailClient))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddHttpClient(nameof(NotesShareEmailRecipients))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddSingleton<ISessionCookieAuthenticator>(_ => SessionCookieAuthenticator.CreateFromEnvironment());
        builder.Services.AddSingleton<IAuthUserContactRepository, PostgresAuthUserContactRepository>();
        builder.Services.AddSingleton(NotesShareEmailOptions.Read(builder.Configuration));
        builder.Services.AddSingleton<NotesShareEmailRecipients>();
        builder.Services.AddSingleton<Smtp2GoEmailClient>();
        builder.Services.AddSingleton<INotesShareEmailNotifier, NotesShareEmailNotifier>();
        builder.Services.AddSingleton<INotesDocumentRepository, PostgresNotesDocumentRepository>();
        builder.Services.AddSingleton<INotesDocumentService, NotesDocumentService>();
        builder.Services.AddSingleton<INotesBoardLinkRepository, PostgresNotesBoardLinkRepository>();
        builder.Services.AddSingleton<INotesBoardListingRepository, PostgresNotesBoardListingRepository>();
        builder.Services.AddSingleton<INotesShareGrantRepository, PostgresNotesShareGrantRepository>();
        builder.Services.AddSingleton<INotesCollaboratorRepository, PostgresNotesCollaboratorRepository>();
        builder.Services.AddSingleton<INotesAuthorizationResolver, NotesAuthorizationResolver>();
        builder.Services.AddSingleton<INotesPublicUserLookupClient, GitHubNotesPublicUserLookupClient>();
        builder.Services.AddSingleton(NotesAssetOptions.Read(builder.Configuration));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<INotesAssetRepository, PostgresNotesAssetRepository>();
        builder.Services.AddSingleton<INotesAssetObjectStore, S3NotesAssetObjectStore>();
        builder.Services.AddSingleton<NotesAssetWorkLimiter>();
        builder.Services.AddSingleton<NotesAssetAuthorization>();
        builder.Services.AddSingleton<NotesAssetService>();
        builder.Services.AddSingleton<INotesAssetReferenceValidator, NotesAssetReferenceValidator>();
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("Website", policy =>
            {
                policy.SetIsOriginAllowed(_ => true)
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      .WithExposedHeaders("Retry-After")
                      .AllowCredentials();
            });
            options.AddPolicy(NotesDocumentApi.NotesCorsPolicyName, policy =>
            {
                policy.WithOrigins(NotesDocumentApi.AllowedOrigins)
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      .WithExposedHeaders("Retry-After")
                      .AllowCredentials();
            });
        });

        var app = builder.Build();
        app.UseCors();

        // Create the Discord client
        var discordClient = CreateDiscordClient();

        // Start the bot
        _ = StartDiscordBot(discordClient);

        // Listen to discord integrations
        DiscordRelay.Configure(app, discordClient);
        DiscordCommands.Configure(discordClient);
        DiscordAutoReact.Configure(discordClient);
        DiscordRoleAssignment.Configure(discordClient);
        DiscordMessageApi.Configure(app, discordClient);
        DiscordOAuthApi.Configure(app, discordClient);

        // Configure the rest of the integrations
        Redirects.Configure(app);
        ContactEmail.Configure(app);
        WordGenerator.Configure(app);
        SessionAuthApi.Configure(app);
        AuthUserContactApi.Configure(app);
        NotesDocumentApi.Configure(app);
        NotesRealtimeSessionApi.Configure(app);
        NotesUserSuggestionsApi.Configure(app);
        NotesShareGrantsApi.Configure(app);
        NotesBoardLinksApi.Configure(app);
        NotesBoardsApi.Configure(app);
        NotesAssetsApi.Configure(app);

        app.Run();
    }

    private static DiscordSocketClient CreateDiscordClient()
    {
        var config = new DiscordSocketConfig
        {
            GatewayIntents = GatewayIntents.Guilds | 
                             GatewayIntents.GuildMessages | 
                             GatewayIntents.GuildEmojis |
                             GatewayIntents.GuildMessageReactions |
                             GatewayIntents.MessageContent
        };

        var client = new DiscordSocketClient(config);

        client.Log += msg =>
        {
            Console.WriteLine(msg);
            return Task.CompletedTask;
        };

        return client;
    }

    private static async Task StartDiscordBot(DiscordSocketClient client)
    {
        var token = Environment.GetEnvironmentVariable("DISCORD_BOT_TOKEN")?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("DISCORD_BOT_TOKEN environment variable is not configured.");
        }

        await client.LoginAsync(TokenType.Bot, token);
        await client.StartAsync();

        await Task.Delay(-1);
    }
}