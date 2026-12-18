namespace framework_backend;

public static class EmailTemplateResources
{
    public static string Load(string name)
    {
        using var stream = typeof(EmailTemplateResources).Assembly
            .GetManifestResourceStream($"framework_backend.EmailTemplates.{name}.html")
            ?? throw new InvalidOperationException($"Embedded email template '{name}' was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
