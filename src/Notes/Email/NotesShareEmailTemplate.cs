using System.Net;
using System.Text.RegularExpressions;

namespace framework_backend;

public sealed record NotesShareEmailContent(string Subject, string Html, string Text);

public static class NotesShareEmailTemplate
{
    private static readonly string Template = EmailTemplateResources.Load("NotesShareEmail");

    public static NotesShareEmailContent Render(string inviter, string title, string role, Uri boardLink)
    {
        var permission = role == NotesSharingRole.Editor ? "edit" : "view";
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Inviter"] = WebUtility.HtmlEncode(inviter),
            ["Title"] = WebUtility.HtmlEncode(title),
            ["Permission"] = permission,
            ["BoardLink"] = WebUtility.HtmlEncode(boardLink.AbsoluteUri)
        };
        var html = Regex.Replace(Template, @"\{\{(\w+)\}\}", match => values[match.Groups[1].Value]);
        var subject = Regex.Replace($"{inviter} shared \"{title}\" with you", @"[\p{Cc}\u2028\u2029]", " ");
        var text = $"{inviter} added you as a collaborator on \"{title}\".\n\n" +
            $"You can {permission} this board. Your access is active.\n" +
            $"Sign in with your GitHub account to open the board:\n{boardLink.AbsoluteUri}";
        return new(subject, html, text);
    }
}
