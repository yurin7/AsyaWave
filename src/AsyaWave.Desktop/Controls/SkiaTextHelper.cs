using System.Collections.Concurrent;
using System.Text;
using SkiaSharp;

namespace AsyaWave.Desktop.Controls;

/// <summary>
/// Provides Skia text rendering with explicit per-rune typeface fallback and vector glyph helpers.
/// SkiaSharp's <see cref="SKCanvas.DrawText(string, float, float, SKPaint)"/> only checks a single
/// typeface and renders tofu boxes (<c>□</c>) for missing glyphs such as CJK characters inside monospace fonts.
/// </summary>
public static class SkiaTextHelper
{
    public static readonly SKTypeface UiFont =
        SKTypeface.FromFamilyName("Microsoft YaHei UI") ??
        SKTypeface.FromFamilyName("Segoe UI") ??
        SKTypeface.Default;

    public static readonly SKTypeface DisplayFont =
        SKTypeface.FromFamilyName("Bahnschrift") ??
        UiFont;

    public static readonly SKTypeface MonoFont =
        SKTypeface.FromFamilyName("Cascadia Mono") ??
        SKTypeface.FromFamilyName("Consolas") ??
        UiFont;

    private static readonly ConcurrentDictionary<int, SKTypeface> MatchedCharCache = new();

    /// <summary>
    /// Resolves a typeface that contains a non-zero glyph for <paramref name="codepoint"/>,
    /// trying <paramref name="preferred"/>, then <paramref name="fallback"/>, then the system font manager.
    /// </summary>
    public static SKTypeface ResolveTypeface(int codepoint, SKTypeface preferred, SKTypeface? fallback = null)
    {
        var effectiveFallback = fallback ?? UiFont;

        if (preferred.GetGlyph(codepoint) != 0)
            return preferred;

        if (!ReferenceEquals(effectiveFallback, preferred) && effectiveFallback.GetGlyph(codepoint) != 0)
            return effectiveFallback;

        return MatchedCharCache.GetOrAdd(codepoint, cp =>
            SKFontManager.Default.MatchCharacter(cp) ?? effectiveFallback);
    }

    /// <summary>
    /// Draws <paramref name="text"/> onto <paramref name="canvas"/> by splitting it into contiguous
    /// runs matched to typefaces that actually contain each rune's glyph.
    /// </summary>
    public static void DrawTextWithFallback(
        SKCanvas canvas,
        string text,
        float x,
        float y,
        SKPaint basePaint,
        SKTypeface preferred,
        SKTypeface? fallback = null)
    {
        if (string.IsNullOrEmpty(text))
            return;

        var effectiveFallback = fallback ?? UiFont;
        var runs = SplitIntoRuns(text, preferred, effectiveFallback);
        if (runs.Count == 0)
            return;

        var origTypeface = basePaint.Typeface;
        var origAlign = basePaint.TextAlign;

        try
        {
            if (runs.Count == 1)
            {
                basePaint.Typeface = runs[0].Typeface;
                canvas.DrawText(runs[0].Text, x, y, basePaint);
                return;
            }

            var widths = new float[runs.Count];
            float totalWidth = 0f;
            for (int i = 0; i < runs.Count; i++)
            {
                basePaint.Typeface = runs[i].Typeface;
                float w = basePaint.MeasureText(runs[i].Text);
                widths[i] = w;
                totalWidth += w;
            }

            float curX = origAlign switch
            {
                SKTextAlign.Center => x - totalWidth * 0.5f,
                SKTextAlign.Right => x - totalWidth,
                _ => x
            };

            basePaint.TextAlign = SKTextAlign.Left;
            for (int i = 0; i < runs.Count; i++)
            {
                basePaint.Typeface = runs[i].Typeface;
                canvas.DrawText(runs[i].Text, curX, y, basePaint);
                curX += widths[i];
            }
        }
        finally
        {
            basePaint.TextAlign = origAlign;
            basePaint.Typeface = origTypeface;
        }
    }

    private static List<(string Text, SKTypeface Typeface)> SplitIntoRuns(
        string text,
        SKTypeface preferred,
        SKTypeface fallback)
    {
        var runs = new List<(string Text, SKTypeface Typeface)>(4);
        var sb = new StringBuilder(text.Length);
        SKTypeface? currentTypeface = null;

        foreach (var rune in text.EnumerateRunes())
        {
            bool isAsciiSpace = rune.Value is ' ' or '\t';
            SKTypeface tf = isAsciiSpace
                ? (currentTypeface ?? preferred)
                : ResolveTypeface(rune.Value, preferred, fallback);

            if (currentTypeface is null)
            {
                currentTypeface = tf;
                sb.Append(rune.ToString());
            }
            else if (ReferenceEquals(currentTypeface, tf))
            {
                sb.Append(rune.ToString());
            }
            else
            {
                runs.Add((sb.ToString(), currentTypeface));
                sb.Clear();
                currentTypeface = tf;
                sb.Append(rune.ToString());
            }
        }

        if (sb.Length > 0 && currentTypeface is not null)
            runs.Add((sb.ToString(), currentTypeface));

        return runs;
    }
}
