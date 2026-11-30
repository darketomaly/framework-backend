using System.Text.Json;
using System.Text.RegularExpressions;

namespace framework_backend;

public sealed record NotesPublicUserSuggestion(
    long UserId,
    string Login,
    string? AvatarUrl,
    string? ProfileUrl);

public interface INotesPublicUserLookupClient
{
    Task<IReadOnlyList<NotesPublicUserSuggestion>> SearchGitHubUsersAsync(
        string query,
        int limit,
        CancellationToken cancellationToken);
}

public sealed class GitHubNotesPublicUserLookupClient : INotesPublicUserLookupClient
{
    private static readonly Regex LoginQueryPattern = new(
        "^[a-zA-Z0-9-]{1,39}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);
    private static readonly Uri SearchUsersUri = new("https://api.github.com/search/users");

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly string? _gitHubApiToken;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    public GitHubNotesPublicUserLookupClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
        _gitHubApiToken = Environment.GetEnvironmentVariable("GITHUB_API_TOKEN")?.Trim();
    }

    public async Task<IReadOnlyList<NotesPublicUserSuggestion>> SearchGitHubUsersAsync(
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        var normalizedQuery = NormalizeQuery(query);
        if (normalizedQuery.Length < 2)
        {
            return [];
        }

        if (!LoginQueryPattern.IsMatch(normalizedQuery))
        {
            return [];
        }

        var normalizedLimit = Math.Clamp(limit, 1, 10);
        var cacheKey = $"{normalizedQuery}|{normalizedLimit}";
        var now = DateTimeOffset.UtcNow;
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(cacheKey, out var cached) &&
                now - cached.StoredAt <= CacheTtl)
            {
                return cached.Results;
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, BuildSearchUrl(normalizedQuery, normalizedLimit));
        request.Headers.UserAgent.ParseAdd("darketomaly-notes/1.0");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrWhiteSpace(_gitHubApiToken))
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer",
                _gitHubApiToken);
        }

        var client = _httpClientFactory.CreateClient();
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new NotesRepositoryUnavailableException(
                $"GitHub user search failed with status {(int)response.StatusCode}.");
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(responseStream, cancellationToken: cancellationToken);
        var results = ParseSuggestions(json.RootElement, normalizedLimit);

        lock (_cacheLock)
        {
            _cache[cacheKey] = new CacheEntry(now, results);
        }

        return results;
    }

    private static string BuildSearchUrl(string query, int limit)
    {
        var requestUri = new UriBuilder(SearchUsersUri);
        var encodedQuery = Uri.EscapeDataString($"{query} in:login type:user");
        requestUri.Query = $"q={encodedQuery}&per_page={limit}";
        return requestUri.Uri.ToString();
    }

    private static string NormalizeQuery(string query)
    {
        var normalized = query.Trim();
        if (normalized.StartsWith('@'))
        {
            normalized = normalized[1..].Trim();
        }

        return normalized;
    }

    private static IReadOnlyList<NotesPublicUserSuggestion> ParseSuggestions(
        JsonElement root,
        int limit)
    {
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var suggestions = new List<NotesPublicUserSuggestion>(Math.Min(limit, 10));
        foreach (var item in items.EnumerateArray())
        {
            if (suggestions.Count >= limit)
            {
                break;
            }

            var userType = TryReadString(item, "type");
            if (!string.Equals(userType, "User", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var login = TryReadString(item, "login");
            var userId = TryReadInt64(item, "id");
            if (string.IsNullOrWhiteSpace(login) || userId is null || userId <= 0)
            {
                continue;
            }

            suggestions.Add(new NotesPublicUserSuggestion(
                UserId: userId.Value,
                Login: login,
                AvatarUrl: TryReadString(item, "avatar_url"),
                ProfileUrl: TryReadString(item, "html_url")));
        }

        return suggestions;
    }

    private static string? TryReadString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = property.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static long? TryReadInt64(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.Number ||
            !property.TryGetInt64(out var value))
        {
            return null;
        }

        return value;
    }

    private sealed record CacheEntry(
        DateTimeOffset StoredAt,
        IReadOnlyList<NotesPublicUserSuggestion> Results);
}
