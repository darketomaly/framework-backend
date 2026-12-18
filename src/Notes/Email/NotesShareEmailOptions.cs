using System.Net.Mail;
using System.Diagnostics.CodeAnalysis;

namespace framework_backend;

public sealed record NotesShareEmailOptions(string? ApiKey, string? From, string BoardUrl, string? GitHubToken)
{
    public const string SenderDisplayName = "Darketomaly Notes";

    public TimeSpan RecipientTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public static NotesShareEmailOptions Read(IConfiguration configuration) => new(
        configuration["SMTP2GO_API_KEY"]?.Trim(),
        configuration["CONTACT_EMAIL_FROM"]?.Trim(),
        configuration["NOTES_SHARE_EMAIL_BOARD_URL"]?.Trim() ?? "https://darketomaly.com/tools/notes",
        configuration["GITHUB_API_TOKEN"]?.Trim());

    [MemberNotNullWhen(true, nameof(ApiKey), nameof(From))]
    public bool TryCreateBoardLink(string boardId, string title, [NotNullWhen(true)] out Uri? link)
    {
        link = null;
        if (string.IsNullOrWhiteSpace(ApiKey) || ApiKey.Any(char.IsControl) || string.IsNullOrWhiteSpace(From) ||
            From.Any(char.IsControl) || !MailAddress.TryCreate(From, out _) ||
            !Uri.TryCreate(BoardUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps ||
            baseUri.UserInfo.Length != 0 || baseUri.Query.Length != 0 || baseUri.Fragment.Length != 0)
            return false;

        link = new UriBuilder(baseUri)
        {
            Query = $"board={Uri.EscapeDataString(boardId)}&title={Uri.EscapeDataString(title)}"
        }.Uri;
        return true;
    }
}
