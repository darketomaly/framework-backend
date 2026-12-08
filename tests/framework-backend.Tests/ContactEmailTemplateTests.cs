using Xunit;

namespace framework_backend.Tests;

public sealed class ContactEmailTemplateTests
{
    [Fact]
    public void Render_EncodesContactDetailsWithoutReinterpretingTemplateTokens()
    {
        var html = ContactEmailTemplate.Render(
            "<script>alert(\"name\")</script> {{Message}}",
            "visitor+\"quoted\"&tag@example.com",
            "<img src=x onerror=alert(1)>\n{{Name}} & message");

        Assert.Contains("&lt;script&gt;alert(&quot;name&quot;)&lt;/script&gt; {{Message}}", html);
        Assert.Contains("href=\"mailto:visitor+&quot;quoted&quot;&amp;tag@example.com\"", html);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;\n{{Name}} &amp; message", html);
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("<img", html);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Render_WithoutLogo_OmitsImage(string? logoUrl)
    {
        var html = ContactEmailTemplate.Render("Visitor", "visitor@example.com", "Hello", logoUrl);

        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("{{", html);
        Assert.Contains("Visitor", html);
        Assert.Contains("Hello", html);
    }

    [Fact]
    public void Render_WithLogo_EncodesImageUrl()
    {
        var html = ContactEmailTemplate.Render(
            "Visitor",
            "visitor@example.com",
            "Hello",
            "https://example.com/avatar.png?name=\"profile\"&size=72");

        Assert.Contains("<img src=\"https://example.com/avatar.png?name=&quot;profile&quot;&amp;size=72\"", html);
        Assert.DoesNotContain("{{", html);
    }
}
