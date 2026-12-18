using System.Net;
using System.Text.RegularExpressions;

namespace framework_backend;

public static class ContactEmailTemplate
{
    private static readonly string Template = EmailTemplateResources.Load("ContactEmail");
    private static readonly string LogoTemplate = EmailTemplateResources.Load("ContactEmailLogo");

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
}
