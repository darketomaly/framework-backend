using System.Net;
using System.Text.RegularExpressions;

namespace framework_backend;

public static class ContactEmailTemplate
{
    private static readonly string Template = LoadTemplate("ContactEmail");
    private static readonly string LogoTemplate = LoadTemplate("ContactEmailLogo");

    public static string Render(string name, string email, string messageText, string? logoUrl = null)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Name"] = WebUtility.HtmlEncode(name),
            ["Email"] = WebUtility.HtmlEncode(email),
            ["Message"] = WebUtility.HtmlEncode(messageText),
            ["Logo"] = string.IsNullOrWhiteSpace(logoUrl)
                ? string.Empty
                : LogoTemplate.Replace("{{LogoUrl}}", WebUtility.HtmlEncode(logoUrl), StringComparison.Ordinal)
        };

        return Regex.Replace(Template, @"\{\{(\w+)\}\}", match => values[match.Groups[1].Value]);
    }

    private static string LoadTemplate(string name)
    {
        using var stream = typeof(ContactEmailTemplate).Assembly
            .GetManifestResourceStream($"framework_backend.EmailTemplates.{name}.html")
            ?? throw new InvalidOperationException($"Embedded contact email template '{name}' was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
