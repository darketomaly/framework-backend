using SkiaSharp;

namespace framework_backend;

internal static class SpriteGlyphs
{
    public static SKBitmap LoadSheet(string path)
    {
        using var stream = File.OpenRead(path);
        return SKBitmap.Decode(stream) ??
               throw new InvalidOperationException("The sprite sheet could not be decoded.");
    }

    public static Dictionary<char, SKRectI> Read(SKBitmap sheet, int expectedRows, string glyphOrder)
    {
        var pixels = sheet.Pixels;
        var glyphs = new Dictionary<char, SKRectI>(glyphOrder.Length);
        foreach (var (top, bottom) in FindRows(pixels, sheet.Width, sheet.Height, expectedRows))
        {
            foreach (var (left, right) in FindColumns(pixels, sheet.Width, top, bottom))
            {
                if (glyphs.Count == glyphOrder.Length)
                {
                    throw new InvalidOperationException(
                        $"The sprite sheet does not contain {glyphOrder.Length} glyphs.");
                }

                var bounds = FindBounds(pixels, sheet.Width, left, right, top, bottom);
                glyphs.Add(glyphOrder[glyphs.Count], bounds);
            }
        }

        if (glyphs.Count != glyphOrder.Length)
        {
            throw new InvalidOperationException(
                $"The sprite sheet does not contain {glyphOrder.Length} glyphs.");
        }

        return glyphs;
    }

    public static byte[] EncodePng(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100) ??
                            throw new InvalidOperationException("The generated image could not be encoded.");
        return encoded.ToArray();
    }

    private static List<(int Top, int Bottom)> FindRows(
        SKColor[] pixels, int width, int height, int expectedRows)
    {
        var rows = new List<(int Top, int Bottom)>();
        var top = -1;
        for (var y = 0; y < height; y++)
        {
            var hasPixels = false;
            for (var x = 0; x < width; x++)
            {
                if (pixels[y * width + x].Alpha != 0)
                {
                    hasPixels = true;
                    break;
                }
            }

            if (hasPixels && top < 0)
            {
                top = y;
            }
            else if (!hasPixels && top >= 0)
            {
                rows.Add((top, y - 1));
                top = -1;
            }
        }

        if (top >= 0)
        {
            rows.Add((top, height - 1));
        }

        if (rows.Count != expectedRows)
        {
            throw new InvalidOperationException(
                $"The sprite sheet does not contain {expectedRows} glyph rows.");
        }

        return rows;
    }

    private static List<(int Left, int Right)> FindColumns(
        SKColor[] pixels, int width, int top, int bottom)
    {
        var occupied = new bool[width];
        for (var y = top; y <= bottom; y++)
        {
            for (var x = 0; x < width; x++)
            {
                occupied[x] |= pixels[y * width + x].Alpha != 0;
            }
        }

        var columns = new List<(int Left, int Right)>();
        var left = -1;
        for (var x = 0; x < width; x++)
        {
            if (occupied[x] && left < 0)
            {
                left = x;
            }
            else if (!occupied[x] && left >= 0)
            {
                columns.Add((left, x - 1));
                left = -1;
            }
        }

        if (left >= 0)
        {
            columns.Add((left, width - 1));
        }

        return columns;
    }

    private static SKRectI FindBounds(
        SKColor[] pixels, int width, int left, int right, int top, int bottom)
    {
        var bestTop = -1;
        var bestBottom = -1;
        var currentTop = -1;
        for (var y = top; y <= bottom; y++)
        {
            var hasPixels = false;
            for (var x = left; x <= right; x++)
            {
                if (pixels[y * width + x].Alpha != 0)
                {
                    hasPixels = true;
                    break;
                }
            }

            if (hasPixels && currentTop < 0)
            {
                currentTop = y;
            }

            if (currentTop >= 0 && (!hasPixels || y == bottom))
            {
                var currentBottom = hasPixels ? y : y - 1;
                if (bestTop < 0 || currentBottom - currentTop > bestBottom - bestTop)
                {
                    bestTop = currentTop;
                    bestBottom = currentBottom;
                }
                currentTop = -1;
            }
        }

        if (bestTop < 0)
        {
            throw new InvalidOperationException("A sprite cell is empty.");
        }

        var trimmedLeft = right + 1;
        var trimmedRight = left - 1;
        for (var y = bestTop; y <= bestBottom; y++)
        {
            for (var x = left; x <= right; x++)
            {
                if (pixels[y * width + x].Alpha != 0)
                {
                    trimmedLeft = Math.Min(trimmedLeft, x);
                    trimmedRight = Math.Max(trimmedRight, x);
                }
            }
        }

        return new SKRectI(trimmedLeft, bestTop, trimmedRight + 1, bestBottom + 1);
    }
}
