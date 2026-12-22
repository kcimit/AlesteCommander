using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace AlesteCommander.Controls;

/// <summary>
/// Draws single lines of text. Simple scripts go straight to glyph runs, which is many times faster than
/// FormattedText; anything the font cannot show or that needs shaping falls back to FormattedText.
/// </summary>
public sealed class TextPainter
{
    private const string Ellipsis = "…";

    private readonly Typeface _typeface;
    private readonly GlyphTypeface? _glyphs;
    private readonly ushort[] _index = new ushort[0x2100];
    private readonly double[] _advance = new double[0x2100];
    private readonly double _size;

    public double LineHeight { get; }
    public double Baseline { get; }
    /// <summary>Width of one character, meaningful for fixed width fonts.</summary>
    public double CharWidth { get; }

    public TextPainter(string family, FontWeight weight, double size)
    {
        _size = size;
        _typeface = new Typeface(new FontFamily(family), FontStyles.Normal, weight, FontStretches.Normal);
        if (_typeface.TryGetGlyphTypeface(out GlyphTypeface glyphs))
        {
            _glyphs = glyphs;
            for (int c = 32; c < _index.Length; c++)
            {
                // Combining marks and right-to-left or Indic scripts need real text shaping.
                if (c is >= 0x300 and < 0x370 or >= 0x590 and < 0x10A0 or >= 0x200B and < 0x2010 or >= 0x2028 and < 0x2030) continue;
                if (glyphs.CharacterToGlyphMap.TryGetValue(c, out ushort index))
                {
                    _index[c] = index;
                    _advance[c] = glyphs.AdvanceWidths[index] * size;
                }
            }
            LineHeight = glyphs.Height * size;
            Baseline = glyphs.Baseline * size;
            CharWidth = _advance['0'];
        }
        else
        {
            FormattedText sample = Format("0", Brushes.White, 1);
            (LineHeight, Baseline, CharWidth) = (sample.Height, sample.Baseline, sample.WidthIncludingTrailingWhitespace);
        }
    }

    private bool IsSimple(string text)
    {
        if (_glyphs is null) return false;
        foreach (char c in text)
            if (c >= _index.Length || _index[c] == 0) return false;
        return true;
    }

    public double Measure(string text)
    {
        if (!IsSimple(text)) return Format(text, Brushes.White, 1).WidthIncludingTrailingWhitespace;
        double width = 0;
        foreach (char c in text) width += _advance[c];
        return width;
    }

    /// <summary>Of a path that is too long, the name at its end matters most, so its directories are cut instead.</summary>
    public string FitPath(string path, double maxWidth)
    {
        int name = path.LastIndexOf('\\');
        if (name <= 0 || Measure(path) <= maxWidth) return path;
        string end = Ellipsis + path[name..];
        if (Measure(end) > maxWidth) return path[(name + 1)..];
        int low = 0, high = name - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (Measure(path[..middle] + end) <= maxWidth) low = middle; else high = middle - 1;
        }
        return path[..(low > 0 && char.IsHighSurrogate(path[low - 1]) ? low - 1 : low)] + end;
    }

    private FormattedText Format(string text, Brush brush, double dpi) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, _typeface, _size, brush, dpi);

    /// <param name="y">Top of the line box.</param>
    public void Draw(DrawingContext dc, string text, Brush brush, double x, double y, double maxWidth, TextAlignment alignment, double dpi)
    {
        if (text.Length == 0 || maxWidth <= 4) return;
        if (!IsSimple(text))
        {
            FormattedText formatted = Format(text.ReplaceLineEndings(" "), brush, dpi);
            formatted.MaxLineCount = 1;
            formatted.MaxTextWidth = maxWidth;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
            double shift = alignment == TextAlignment.Right ? Math.Max(0, maxWidth - formatted.Width) : 0;
            dc.DrawText(formatted, new Point(x + shift, y + Baseline - formatted.Baseline));
            return;
        }

        double width = 0;
        foreach (char c in text) width += _advance[c];
        if (width > maxWidth)
        {
            bool hasEllipsis = _index[Ellipsis[0]] != 0;
            double limit = maxWidth - (hasEllipsis ? _advance[Ellipsis[0]] : 0);
            int count = 0;
            width = 0;
            while (count < text.Length && width + _advance[text[count]] <= limit) width += _advance[text[count++]];
            text = hasEllipsis ? text[..count] + Ellipsis : text[..count];
            if (hasEllipsis) width += _advance[Ellipsis[0]];
            if (text.Length == 0) return;
        }

        var indices = new ushort[text.Length];
        var advances = new double[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            indices[i] = _index[text[i]];
            advances[i] = _advance[text[i]];
        }
        if (alignment == TextAlignment.Right) x += maxWidth - width;
        // Whole device pixels keep the baseline crisp and equal in all rows.
        var origin = new Point(Math.Round(x * dpi) / dpi, Math.Round((y + Baseline) * dpi) / dpi);
        dc.DrawGlyphRun(brush, new GlyphRun(_glyphs!, 0, false, _size, (float)dpi, indices, origin, advances, null, null, null, null, null, null));
    }
}
