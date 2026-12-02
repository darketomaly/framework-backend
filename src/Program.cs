using Discord;
using Discord.WebSocket;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
namespace framework_backend;

public class Program
{
    private const ulong GuildSpecificProfileGuildId = 1577348049251078144;
    private const string GuildSpecificProfileNickname = "Arkms";
    private const string GuildSpecificProfileAvatarFileName = "bot-server-profile-placeholder.png";
    private static int _guildSpecificProfileApplied;

    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton<ISessionCookieAuthenticator>(_ => SessionCookieAuthenticator.CreateFromEnvironment());
        builder.Services.AddSingleton<INotesDocumentRepository, PostgresNotesDocumentRepository>();
        builder.Services.AddSingleton<INotesDocumentService, NotesDocumentService>();
        builder.Services.AddSingleton<INotesShareGrantRepository, PostgresNotesShareGrantRepository>();
        builder.Services.AddSingleton<INotesAuthorizationResolver, NotesAuthorizationResolver>();
        builder.Services.AddSingleton<INotesPublicUserLookupClient, GitHubNotesPublicUserLookupClient>();
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("Website", policy =>
            {
                policy.SetIsOriginAllowed(_ => true)
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      .AllowCredentials();
            });
            options.AddPolicy(NotesDocumentApi.NotesCorsPolicyName, policy =>
            {
                policy.WithOrigins(NotesDocumentApi.AllowedOrigins)
                      .AllowAnyHeader()
                      .AllowAnyMethod()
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
        WtTextGenerator.Configure(app);
        SessionAuthApi.Configure(app);
        NotesDocumentApi.Configure(app);
        NotesRealtimeSessionApi.Configure(app);
        NotesUserSuggestionsApi.Configure(app);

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

        client.Ready += () => ApplyGuildSpecificProfileAsync(client, token);

        await client.LoginAsync(TokenType.Bot, token);
        await client.StartAsync();

        await Task.Delay(-1);
    }

    private static async Task ApplyGuildSpecificProfileAsync(DiscordSocketClient client, string token)
    {
        if (Interlocked.Exchange(ref _guildSpecificProfileApplied, 1) == 1)
        {
            return;
        }

        var guild = client.GetGuild(GuildSpecificProfileGuildId);
        if (guild is null)
        {
            Console.WriteLine($"[DiscordProfile] Bot is not in guild {GuildSpecificProfileGuildId}; skipping guild-specific profile update.");
            return;
        }

        var avatarPath = Path.Combine(AppContext.BaseDirectory, "Sprites", GuildSpecificProfileAvatarFileName);
        if (!File.Exists(avatarPath))
        {
            Console.WriteLine($"[DiscordProfile] Avatar file not found at {avatarPath}; skipping guild-specific profile update.");
            return;
        }

        var avatarBytes = await File.ReadAllBytesAsync(avatarPath);
        var avatarData = $"data:image/png;base64,{Convert.ToBase64String(avatarBytes)}";

        using var request = new HttpRequestMessage(HttpMethod.Patch, $"https://discord.com/api/v10/guilds/{GuildSpecificProfileGuildId}/members/@me")
        {
            Content = JsonContent.Create(new
            {
                nick = GuildSpecificProfileNickname,
                avatar = avatarData
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bot", token);

        using var httpClient = new HttpClient();
        using var response = await httpClient.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync();
            Console.WriteLine($"[DiscordProfile] Guild-specific profile update failed ({(int)response.StatusCode} {response.ReasonPhrase}). Response: {responseBody}");
            return;
        }

        Console.WriteLine($"[DiscordProfile] Guild-specific profile applied in guild {GuildSpecificProfileGuildId} with nickname '{GuildSpecificProfileNickname}'.");
    }
}