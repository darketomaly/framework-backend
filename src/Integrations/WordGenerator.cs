using SkiaSharp;

namespace framework_backend;

public static class WordGenerator
{
    private const int GridRows = 4;
    private const int LetterSpacing = 8;
    private const int MaxWordLength = 100;
    private const string SpriteFileName = "T55ht (1).png";

    public static void Configure(WebApplication app)
    {
        app.MapGet("/generate-word", () => Results.Content(
            """
            <!doctype html>
            <html lang="en">
            <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <title>Generate word</title>
                <style>
                    :root { color-scheme: dark; }
                    body { background: #101416; color: #eaf0f2; font: 16px system-ui, sans-serif; margin: 0; padding: 32px; }
                    main { max-width: 720px; margin: auto; }
                    form { display: flex; gap: 8px; }
                    input, button { border: 1px solid #53616a; border-radius: 6px; font: inherit; padding: 10px 12px; }
                    input { background: #050708; color: inherit; flex: 1; }
                    button { background: #eaf0f2; color: #101416; cursor: pointer; }
                    #status { color: #aebbc1; min-height: 24px; }
                    .preview-block { margin-top: 24px; }
                    .preview-block h2 { font-size: 14px; font-weight: 500; margin: 0 0 8px; }
                    .preview { background: #050708; border-radius: 8px; display: block; max-width: 100%; }
                    .download { display: inline-block; margin-top: 8px; }
                </style>
            </head>
            <body>
                <main>
                    <h1>Generate word</h1>
                    <form id="form">
                        <input id="word" name="word" maxlength="100" pattern="[A-Za-z]+" required autofocus>
                        <button type="submit">Generate</button>
                    </form>
                    <p id="status"></p>
                    <div class="preview-block" id="original-block" hidden>
                        <h2>Original</h2>
                        <img class="preview" id="original-preview" alt="Original generated word" >
                        <button class="download" id="original-download" type="button">Download original</button>
                    </div>
                    <div class="preview-block" id="discord-block" hidden>
                        <h2>Discord ready</h2>
                        <img class="preview" id="discord-preview" alt="Discord-ready generated word">
                        <button class="download" id="discord-download" type="button">Download Discord-ready</button>
                    </div>
                </main>
                <script>
                    const form = document.getElementById("form");
                    const input = document.getElementById("word");
                    const status = document.getElementById("status");
                    const originalBlock = document.getElementById("original-block");
                    const discordBlock = document.getElementById("discord-block");
                    const originalPreview = document.getElementById("original-preview");
                    const discordPreview = document.getElementById("discord-preview");
                    const originalDownload = document.getElementById("original-download");
                    const discordDownload = document.getElementById("discord-download");
                    let previousUrls = [];
                    let currentWord = "";

                    function downloadImage(url, filename) {
                        const link = document.createElement("a");
                        link.href = url;
                        link.download = filename;
                        link.click();
                    }

                    originalDownload.addEventListener("click", () => {
                        downloadImage(previousUrls[0], `${currentWord}.png`);
                    });

                    discordDownload.addEventListener("click", () => {
                        downloadImage(previousUrls[1], `${currentWord}-discord.png`);
                    });

                    form.addEventListener("submit", async (event) => {
                        event.preventDefault();
                        const word = input.value.trim();
                        if (!/^[A-Za-z]+$/.test(word) || word.length > 100) {
                            status.textContent = "Enter a word containing only letters.";
                            originalBlock.hidden = true;
                            discordBlock.hidden = true;
                            return;
                        }

                        status.textContent = "Generating...";
                        try {
                            const [originalResponse, discordResponse] = await Promise.all([
                                fetch(`/generate-word/${encodeURIComponent(word)}`),
                                fetch(`/generate-word/${encodeURIComponent(word)}?format=discord`)
                            ]);
                            if (!originalResponse.ok || !discordResponse.ok) {
                                throw new Error("The word could not be generated.");
                            }

                            previousUrls.forEach(url => URL.revokeObjectURL(url));
                            const originalUrl = URL.createObjectURL(await originalResponse.blob());
                            const discordUrl = URL.createObjectURL(await discordResponse.blob());
                            previousUrls = [originalUrl, discordUrl];
                            currentWord = word.toLowerCase();
                            originalPreview.src = originalUrl;
                            discordPreview.src = discordUrl;
                            originalBlock.hidden = false;
                            discordBlock.hidden = false;
                            status.textContent = "";
                        } catch (error) {
                            status.textContent = error.message;
                            originalBlock.hidden = true;
                            discordBlock.hidden = true;
                        }
                    });
                </script>
            </body>
            </html>
            """,
            "text/html"));

        app.MapGet("/generate-word/{word}", (string word, HttpContext context) =>
        {
            if (string.IsNullOrWhiteSpace(word) ||
                word.Length > MaxWordLength ||
                word.Any(character =>
                    (character < 'a' || character > 'z') &&
                    (character < 'A' || character > 'Z')))
            {
                return Results.BadRequest(new
                {
                    error = $"The word must contain only letters and be at most {MaxWordLength} characters long."
                });
            }

            try
            {
                var discordReady = context.Request.Query["format"] == "discord";
                return Results.File(
                    Generate(word, discordReady),
                    "image/png");
            }
            catch (FileNotFoundException)
            {
                return Results.Problem("The sprite sheet is not available.", statusCode: 503);
            }
        });
    }

    private static byte[] Generate(string word, bool discordReady)
    {
        var spritePath = Path.Combine(AppContext.BaseDirectory, "Sprites", SpriteFileName);
        using var sheet = SpriteGlyphs.LoadSheet(spritePath);
        var letters = SpriteGlyphs.Read(sheet, GridRows, "ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        var requestedLetters = word.ToUpperInvariant().Select(character => letters[character]).ToArray();
        var width = requestedLetters.Sum(letter => letter.Width) +
                    LetterSpacing * (requestedLetters.Length - 1);
        var height = requestedLetters.Max(letter => letter.Height);
        var canvasWidth = discordReady ? 1370 : width;
        var canvasHeight = discordReady ? 266 : height;
        using var result = new SKBitmap(canvasWidth, canvasHeight);
        using var canvas = new SKCanvas(result);
        using var image = SKImage.FromBitmap(sheet);
        var sampling = new SKSamplingOptions(SKFilterMode.Nearest);
        canvas.Clear(SKColors.Transparent);

        var x = 0;
        foreach (var letter in requestedLetters)
        {
            var y = discordReady
                ? (canvasHeight - letter.Height) / 2
                : canvasHeight - letter.Height;
            canvas.DrawImage(image, letter, SKRect.Create(x, y, letter.Width, letter.Height), sampling);
            x += letter.Width + LetterSpacing;
        }

        return SpriteGlyphs.EncodePng(result);
    }
}