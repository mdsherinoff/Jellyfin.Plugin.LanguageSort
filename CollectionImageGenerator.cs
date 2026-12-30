using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace Jellyfin.Plugin.LanguageSort;

/// <summary>
/// Draws simple poster images for language collections: a colored gradient card
/// with the language name centered on it. The color is derived deterministically
/// from the name, so each language keeps a stable, distinct look.
/// </summary>
public static class CollectionImageGenerator
{
    private const int Width = 600;
    private const int Height = 900;
    private const float MaxTextWidth = 500f;

    /// <summary>
    /// Generates a PNG poster for the given collection title.
    /// </summary>
    /// <param name="title">The collection display name, e.g. "Malayalam".</param>
    /// <param name="logger">Logger for text shaping problems.</param>
    /// <returns>A stream positioned at 0 containing PNG data.</returns>
    public static MemoryStream GeneratePoster(string title, ILogger logger)
    {
        try
        {
            return GeneratePoster(title, shapeText: true);
        }
        catch (Exception ex)
        {
            // HarfBuzz or its native library may be missing from an unusual server build.
            // Plain drawing is still right for scripts whose letters don't join or reorder.
            logger.LogWarning(ex, "LanguageSort: text shaping is unavailable; drawing the poster for {Title} without it.", title);
            return GeneratePoster(title, shapeText: false);
        }
    }

    /// <summary>
    /// Returns whether an image file has the format and size of a generated poster.
    /// </summary>
    /// <param name="path">Path of the image file.</param>
    /// <returns><c>true</c> for a PNG with the poster dimensions.</returns>
    public static bool HasPosterFormat(string path)
    {
        var info = SKBitmap.DecodeBounds(path);
        return info.Width == Width
               && info.Height == Height
               && string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase);
    }

    private static MemoryStream GeneratePoster(string title, bool shapeText)
    {
        using var surface = SKSurface.Create(new SKImageInfo(Width, Height));
        var canvas = surface.Canvas;

        var hue = StableHue(title);
        DrawBackground(canvas, hue);
        DrawTitle(canvas, title, shapeText);

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);

        var stream = new MemoryStream();
        data.SaveTo(stream);
        stream.Position = 0;
        return stream;
    }

    private static void DrawBackground(SKCanvas canvas, float hue)
    {
        using var paint = new SKPaint();
        paint.Shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0),
            new SKPoint(Width, Height),
            new[]
            {
                SKColor.FromHsl(hue, 48f, 32f),
                SKColor.FromHsl(hue, 55f, 16f)
            },
            null,
            SKShaderTileMode.Clamp);
        canvas.DrawRect(0, 0, Width, Height, paint);

        // Large translucent circle for a bit of depth.
        using var accent = new SKPaint();
        accent.Color = SKColor.FromHsl(hue, 50f, 55f).WithAlpha(28);
        accent.IsAntialias = true;
        canvas.DrawCircle(Width * 0.85f, Height * 0.15f, 260f, accent);
    }

    private static void DrawTitle(SKCanvas canvas, string title, bool shapeText)
    {
        var typeface = ResolveTypeface(title);

        using var paint = new SKPaint();
        paint.Color = new SKColor(0xF5, 0xF5, 0xF5);
        paint.IsAntialias = true;

        using var shaper = shapeText ? new TextShaper(typeface) : null;
        Func<string, SKFont, float> measure = shaper is null
            ? (text, f) => f.MeasureText(text)
            : (text, f) => shaper.Measure(text, f);

        var (lines, fontSize) = Layout(title, typeface, measure);
        using var font = new SKFont(typeface, fontSize);

        var lineHeight = fontSize * 1.2f;
        var totalHeight = lineHeight * lines.Count;
        var y = (Height - totalHeight) / 2f + fontSize;

        foreach (var line in lines)
        {
            if (shaper is null)
            {
                canvas.DrawText(line, Width / 2f, y, SKTextAlign.Center, font, paint);
            }
            else
            {
                shaper.DrawCentered(canvas, line, y, font, paint);
            }

            y += lineHeight;
        }
    }

    /// <summary>
    /// Picks a typeface that can render the title's script (Malayalam, Hangul, ...).
    /// </summary>
    private static SKTypeface ResolveTypeface(string title)
    {
        var index = 0;
        while (index < title.Length && char.IsWhiteSpace(title[index]))
        {
            index++;
        }

        if (index < title.Length)
        {
            var codepoint = char.ConvertToUtf32(title, index);
            var matched = SKFontManager.Default.MatchCharacter(null, SKFontStyle.Bold, null, codepoint);
            if (matched is not null)
            {
                return matched;
            }
        }

        return SKTypeface.Default;
    }

    /// <summary>
    /// Chooses the largest font size (120 down to 36) at which the title,
    /// wrapped at word boundaries, fits the poster width.
    /// </summary>
    private static (List<string> Lines, float FontSize) Layout(string title, SKTypeface typeface, Func<string, SKFont, float> measure)
    {
        var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            words = new[] { "?" };
        }

        for (var size = 120f; size > 36f; size -= 4f)
        {
            using var font = new SKFont(typeface, size);
            if (words.Max(w => measure(w, font)) > MaxTextWidth)
            {
                continue;
            }

            var lines = Wrap(words, font, measure);
            if (lines.Count * size * 1.2f <= Height * 0.7f)
            {
                return (lines, size);
            }
        }

        using var minFont = new SKFont(typeface, 36f);
        return (Wrap(words, minFont, measure), 36f);
    }

    private static List<string> Wrap(string[] words, SKFont font, Func<string, SKFont, float> measure)
    {
        var lines = new List<string>();
        var current = string.Empty;

        foreach (var word in words)
        {
            var candidate = current.Length == 0 ? word : current + " " + word;
            if (measure(candidate, font) <= MaxTextWidth)
            {
                current = candidate;
            }
            else
            {
                if (current.Length > 0)
                {
                    lines.Add(current);
                }

                current = word;
            }
        }

        if (current.Length > 0)
        {
            lines.Add(current);
        }

        return lines;
    }

    /// <summary>
    /// Deterministic hue (0-360) from the title, stable across runs and processes.
    /// </summary>
    private static float StableHue(string title)
    {
        var hash = 5381u;
        foreach (var ch in title.ToUpperInvariant())
        {
            hash = (hash * 33u) ^ ch;
        }

        return hash % 360u;
    }

    /// <summary>
    /// Lays out text with HarfBuzz, which joins Arabic letters, places Indic vowel signs and
    /// forms conjuncts. Skia on its own draws one glyph per character. All use of the HarfBuzz
    /// assembly stays inside this class, so its absence only surfaces here.
    /// </summary>
    private sealed class TextShaper : IDisposable
    {
        private readonly SKShaper _shaper;

        public TextShaper(SKTypeface typeface)
        {
            _shaper = new SKShaper(typeface);
        }

        public float Measure(string text, SKFont font) => _shaper.Shape(text, font).Width;

        public void DrawCentered(SKCanvas canvas, string text, float y, SKFont font, SKPaint paint)
            => canvas.DrawShapedText(_shaper, text, Width / 2f, y, SKTextAlign.Center, font, paint);

        public void Dispose() => _shaper.Dispose();
    }
}
