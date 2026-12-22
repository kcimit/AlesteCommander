using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Markdown;
using AlesteCommander.Core.Search;
using AlesteCommander.Native;

namespace AlesteCommander.Controls;

/// <param name="Pictures">How to load the pictures that exist, by their source in the text. Looked for in the background, because the text may be on a slow drive.</param>
/// <param name="Encoding">Null for a Word document.</param>
/// <param name="Note">What the reader should know about the file, or null.</param>
public sealed record MarkdownPage(IReadOnlyList<MdBlock> Blocks, IReadOnlyDictionary<string, Func<BitmapSource?>> Pictures, Encoding? Encoding, long Length, string? Note = null);

/// <summary>A Markdown file or a Word document as it is meant to be read. Shows only what is on this computer: nothing is loaded from the internet.</summary>
public sealed class MarkdownView : FlowDocumentScrollViewer
{
    private const double TextSize = 15;
    private const double SmallPadding = 6;
    /// <summary>In characters. To lay out more takes over a second, during which the window stands still.</summary>
    private const int LargestText = 300_000;
    /// <summary>Its beginning alone would often not be enough, and the text is only a part of it: it counts its paragraphs too.</summary>
    private const int LargestDocument = 1_000_000;
    private const int LargestPicture = 1600;
    /// <summary>Of a picture that is kept. A tall one that is shown in a known width may have a longer side than LargestPicture.</summary>
    private const double MostPixels = 2.0 * LargestPicture * LargestPicture;
    /// <summary>A small picture in a document can unpack to gigabytes. The photos of cameras stay below this.</summary>
    private const long MostDecoded = 64_000_000;
    private static readonly double[] HeadingSizes = [28, 23, 19, 16.5, 15, 15];
    private static readonly FontFamily TextFont = new("Segoe UI");
    /// <summary>Word documents are meant for white paper: their pictures and drawings often have black lines and no background.</summary>
    private static readonly ResourceDictionary Paper = new()
    {
        ["Ac.WindowText"] = Brushes.Black, ["Ac.Dim"] = Theme.Brush("#595959", Colors.DimGray), ["Ac.Link"] = Theme.Brush("#0563C1", Colors.Blue),
        ["Ac.Line"] = Theme.Brush("#BFBFBF", Colors.Silver), ["Ac.Tab"] = Theme.Brush("#BFBFBF", Colors.Silver), ["Ac.Field"] = Theme.Brush("#F0F0F0", Colors.WhiteSmoke),
    };

    private readonly Dictionary<string, Block> _anchors = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>With the pictures in their cells, which must not be wider than their columns.</summary>
    private readonly List<(Table Table, double[] Widths, List<(Image Image, int Column, int Span)> Pictures)> _tables = [];
    private readonly List<(Image Image, string Source, string Alt)> _images = [];
    private CancellationTokenSource? _loading;
    private MarkdownPage? _page;
    private ScrollViewer? _scroll;
    /// <summary>What is left free on both sides of the paper.</summary>
    private double _edge;

    public MarkdownView()
    {
        IsToolBarVisible = false;
        IsInactiveSelectionHighlightEnabled = true; // what was found stays visible
        (MinZoom, MaxZoom, ZoomIncrement) = (50, 400, 10);
        SetResourceReference(BackgroundProperty, "Ac.Window");
        SetResourceReference(ForegroundProperty, "Ac.WindowText");
        SizeChanged += (_, _) => FitWidth();
    }

    /// <summary>A link was clicked that leads out of this file.</summary>
    public event Action<string>? LinkClicked;
    public event Action? Scrolled;

    /// <summary>How much of the text has been passed at the end of the window, from 0 to 100.</summary>
    public double Percent => _scroll is { ExtentHeight: > 0 } s ? Math.Min(100, 100 * (s.VerticalOffset + s.ViewportHeight) / s.ExtentHeight) : 100;
    public double Offset => _scroll?.VerticalOffset ?? 0;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _scroll = GetTemplateChild("PART_ContentHost") as ScrollViewer;
        if (_scroll is not null) _scroll.ScrollChanged += (_, _) => Scrolled?.Invoke();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ZoomProperty && _tables is not null) FitWidth(); // the first call comes from the base class
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Delta > 0) IncreaseZoom(); else DecreaseZoom();
            e.Handled = true;
        }
        base.OnPreviewMouseWheel(e);
    }

    /// <summary>Null when the file is too large to be laid out in reasonable time.</summary>
    public static MarkdownPage? Read(string path, Encoding? encoding, CancellationToken ct)
    {
        using FileStream stream = Open(path);
        if (stream.Length > LargestText) return null;
        byte[] bytes = new byte[stream.Length];
        int length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        ReadOnlySpan<byte> text = bytes.AsSpan(0, length);
        encoding ??= TextEncoding.Detect(text);
        if (encoding.GetPreamble() is { Length: > 0 } mark && text.StartsWith(mark)) text = text[mark.Length..];
        else if (text.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) && encoding.CodePage == 65001) text = text[3..];
        IReadOnlyList<MdBlock> blocks = MarkdownParser.Parse(encoding.GetString(text), ct);
        var pictures = new Dictionary<string, Func<BitmapSource?>>();
        foreach (string source in MdBlock.Images(blocks).Select(i => i.Source).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            if (LocalFile(source, path) is { } file && ViewerControl.IsImageFile(file) && File.Exists(PathUtil.Extended(file))) pictures[source] = () => ViewerControl.LoadImage(file).Image;
        }
        return new MarkdownPage(blocks, pictures, encoding, length);
    }

    /// <summary>A Word document. Of a very long one, only the beginning.</summary>
    /// <exception cref="InvalidDataException">It is damaged or has a password.</exception>
    public static MarkdownPage ReadDocx(string path, CancellationToken ct)
    {
        using FileStream stream = Open(path);
        DocxText text = DocxReader.Read(stream, LargestDocument, ct);
        var pictures = MdBlock.Images(text.Blocks).Select(i => i.Source).Where(s => s.Length > 0).Distinct().ToDictionary(s => s, s => (Func<BitmapSource?>)(() => LoadFromDocx(path, s)));
        return new MarkdownPage(text.Blocks, pictures, null, stream.Length, text.Note);
    }

    private static FileStream Open(string path) => new(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static BitmapSource? LoadFromDocx(string path, string source)
    {
        try
        {
            using FileStream stream = Open(path);
            if (DocxReader.ReadPicture(stream, source) is not { } bytes) return null;
            return Metafile.Load(bytes, LargestPicture) ?? ViewerControl.Decode(new MemoryStream(bytes), null, mostPixels: MostDecoded);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or OutOfMemoryException) { return null; }
    }

    public void Show(MarkdownPage page)
    {
        Clear();
        ApplyTemplate(); // there is no selection and nothing to scroll before
        _page = page;
        var document = new FlowDocument { FontFamily = TextFont, FontSize = TextSize, TextAlignment = TextAlignment.Left, PagePadding = new Thickness(28, 16, 28, 24), IsOptimalParagraphEnabled = false };
        bool onPaper = page.Encoding is null;
        if (onPaper)
        {
            document.Resources.MergedDictionaries.Add(Paper);
            document.Background = Brushes.White;
        }
        document.SetResourceReference(FlowDocument.ForegroundProperty, "Ac.WindowText");
        // The scroll bar lies over the text, and on white nobody would see it. It gets a dark edge, as beside the pages of a PDF file.
        _edge = onPaper ? 12 : 0;
        _scroll?.ApplyTemplate();
        if (_scroll?.Template.FindName("PART_ScrollContentPresenter", _scroll) is FrameworkElement paper) paper.Margin = new Thickness(_edge, 0, _edge, 0);
        AddBlocks(document.Blocks, page.Blocks, tight: false);
        FitWidth();
        Document = document;
        _scroll?.ScrollToTop();
        _ = LoadImagesAsync();
    }

    public void Clear()
    {
        _loading?.Cancel();
        _loading = null;
        _anchors.Clear();
        _tables.Clear();
        _images.Clear();
        _page = null;
        Document = null;
    }

    // ---------------------------------------------------------------- moving about

    public void GoTo(double offset) => _scroll?.ScrollToVerticalOffset(offset);
    public void GoToPercent(double percent) => GoTo((_scroll?.ScrollableHeight ?? 0) * percent / 100);

    public bool GoToAnchor(string name)
    {
        if (!_anchors.TryGetValue(name, out Block? block)) return false;
        UpdateLayout();
        // First to the end, so that the heading then comes to the top of the window and not to the bottom.
        _scroll?.ScrollToEnd();
        UpdateLayout();
        block.BringIntoView();
        return true;
    }

    public void ScrollPage(int direction)
    {
        if (direction > 0) _scroll?.PageDown(); else _scroll?.PageUp();
    }

    public void ScrollLine(int direction)
    {
        if (direction > 0) _scroll?.LineDown(); else _scroll?.LineUp();
    }

    public void ScrollToEdge(bool end)
    {
        if (end) _scroll?.ScrollToEnd(); else _scroll?.ScrollToTop();
    }

    public void SelectEverything()
    {
        if (Document is { } document) Selection.Select(document.ContentStart, document.ContentEnd);
    }

    /// <summary>Selects the next place with the text behind the selection, or the one before it. Without a selection it begins at the top of the window.</summary>
    /// <param name="fromEdge">Begins at the very beginning, or backward at the end.</param>
    public bool Find(string what, bool matchCase, bool backward, bool fromEdge = false)
    {
        if (Document is null || Selection is null || what.Length == 0) return false;
        var text = new StringBuilder();
        var pieces = new List<(int At, TextPointer Start)>();
        for (TextPointer? p = Document.ContentStart; p is not null; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
            {
                pieces.Add((text.Length, p));
                text.Append(p.GetTextInRun(LogicalDirection.Forward));
            }
            else if (p.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementEnd && p.Parent is Block or LineBreak) text.Append('\n');
        }
        string all = text.ToString();
        StringComparison comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int start = fromEdge ? backward ? all.Length : 0 : Selection.IsEmpty ? TopOfWindow() : Position(Selection.Start);
        // What is selected counts too: when more letters were typed, it may still be the right place. Only when it is just that, the next one is meant.
        int at = From(start);
        if (at == start && !fromEdge && !Selection.IsEmpty && Position(Selection.End) == at + what.Length) at = From(backward ? start - 1 : start + 1);
        if (at < 0) return false;
        Selection.Select(Pointer(at, false), Pointer(at + what.Length, true));
        ShowSelection();
        return true;

        // Forward the first place that begins there or later, backward the last one that begins there or earlier.
        int From(int index) =>
            index < 0 || index > all.Length ? -1
            : backward ? all.AsSpan(0, Math.Min(all.Length, index + what.Length)).LastIndexOf(what, comparison)
            : all.IndexOf(what, index, comparison);

        int TopOfWindow()
        {
            UpdateLayout();
            int piece = First(pieces.Count, p => IsShown(pieces[p].Start.GetPositionAtOffset(Length(p))!, LogicalDirection.Backward));
            if (piece == pieces.Count) return all.Length;
            return pieces[piece].At + First(Length(piece), i => IsShown(pieces[piece].Start.GetPositionAtOffset(i)!, LogicalDirection.Forward));

            // Whatever has no place yet is further down.
            static bool IsShown(TextPointer pointer, LogicalDirection direction) => pointer.GetCharacterRect(direction) is var place && (place.IsEmpty || place.Bottom > 0);
        }

        // The end of a found text belongs to the piece before it, not to the beginning of the next one.
        TextPointer Pointer(int index, bool isEnd)
        {
            int piece = pieces.FindLastIndex(p => isEnd ? p.At < index : p.At <= index);
            return pieces[piece].Start.GetPositionAtOffset(index - pieces[piece].At)!;
        }

        int Position(TextPointer pointer)
        {
            int piece = pieces.FindLastIndex(p => p.Start.CompareTo(pointer) <= 0);
            return piece < 0 ? 0 : pieces[piece].At + Math.Clamp(pieces[piece].Start.GetOffsetToPosition(pointer), 0, Length(piece));
        }

        int Length(int piece) => pieces[piece].Start.GetTextRunLength(LogicalDirection.Forward);
    }

    /// <summary>The first number for which something holds that then holds for all that follow, or the count.</summary>
    private static int First(int count, Func<int, bool> holds)
    {
        int low = 0;
        while (low < count)
        {
            int middle = (low + count) / 2;
            if (holds(middle)) count = middle; else low = middle + 1;
        }
        return low;
    }

    private void ShowSelection()
    {
        (Selection.Start.Parent as FrameworkContentElement)?.BringIntoView();
        UpdateLayout();
        // That can leave it half hidden at the edge. With the lines around it, it is easier to understand.
        Rect place = Selection.Start.GetCharacterRect(LogicalDirection.Forward);
        if (_scroll is null || place.IsEmpty) return;
        if (place.Top < 0 || place.Bottom > _scroll.ViewportHeight - 20) GoTo(Offset + place.Top - _scroll.ViewportHeight / 3);
    }

    // ---------------------------------------------------------------- blocks

    private void AddBlocks(BlockCollection target, IReadOnlyList<MdBlock> blocks, bool tight)
    {
        foreach (MdBlock block in blocks)
        {
            Block created = Create(block, tight);
            foreach (string anchor in block.Anchors) _anchors.TryAdd(anchor, created);
            target.Add(created);
        }
        if (tight && target.LastBlock is { } last) last.Margin = last.Margin with { Bottom = 0 };
    }

    private Block Create(MdBlock block, bool tight)
    {
        switch (block)
        {
            case MdHeading heading:
                var title = new Paragraph { FontSize = HeadingSizes[heading.Level - 1], FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, heading.Level < 3 ? 22 : 16, 0, 10) };
                if (heading.Level < 3) (title.BorderThickness, title.Padding) = (new Thickness(0, 0, 0, 1), new Thickness(0, 0, 0, 5));
                title.SetResourceReference(Block.BorderBrushProperty, "Ac.Line");
                AddInlines(title.Inlines, heading.Text);
                if (heading.Anchor.Length > 0) _anchors.TryAdd(heading.Anchor, title);
                return title;
            case MdCode code:
                var text = new Paragraph { FontFamily = new FontFamily(Theme.Current.Settings.MonoFont), FontSize = TextSize - 1.5, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 12) };
                text.SetResourceReference(TextElement.BackgroundProperty, "Ac.Field");
                string[] lines = code.Text.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    if (i > 0) text.Inlines.Add(new LineBreak());
                    text.Inlines.Add(new Run(lines[i]));
                }
                return text;
            case MdQuote quote:
                var section = new Section { BorderThickness = new Thickness(4, 0, 0, 0), Padding = new Thickness(14, 0, 0, 0), Margin = new Thickness(0, 0, 0, 12) };
                section.SetResourceReference(Block.BorderBrushProperty, "Ac.Tab");
                section.SetResourceReference(TextElement.ForegroundProperty, "Ac.Dim");
                AddBlocks(section.Blocks, quote.Blocks, tight: false);
                if (section.Blocks.LastBlock is { } last) last.Margin = last.Margin with { Bottom = 0 };
                return section;
            case MdList list: return CreateList(list);
            case MdTable table: return CreateTable(table);
            case MdRule:
                var rule = new Paragraph { FontSize = 1, BorderThickness = new Thickness(0, 0, 0, 2), Margin = new Thickness(0, 10, 0, 16) };
                rule.SetResourceReference(Block.BorderBrushProperty, "Ac.Line");
                return rule;
            default:
                var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, tight ? 2 : 12) };
                AddInlines(paragraph.Inlines, ((MdParagraph)block).Text);
                return paragraph;
        }
    }

    private List CreateList(MdList list)
    {
        // The list itself cannot count from 0. An item without a label has the plain number.
        bool labels = list.Items.Any(i => i.Label is not null) || list.Ordered && list.Start < 1, tasks = !labels && list.Items.Any(i => i.Done is not null);
        var result = new List { MarkerStyle = tasks || labels ? TextMarkerStyle.None : list.Ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc, StartIndex = Math.Max(1, list.Start), Margin = new Thickness(0, 0, 0, 12), Padding = new Thickness(tasks ? 6 : labels ? 16 : 28, 0, 0, 0), MarkerOffset = 8 };
        for (int i = 0; i < list.Items.Count; i++)
        {
            MdItem item = list.Items[i];
            var row = new ListItem { Margin = new Thickness(0, 0, 0, list.Loose ? 0 : 3) };
            AddBlocks(row.Blocks, item.Blocks, tight: !list.Loose);
            if (labels && row.Blocks.FirstBlock is Paragraph text)
            {
                var label = new Run((item.Label ?? (list.Ordered ? $"{list.Start + i}." : "•")) + "\u2002");
                if (text.Inlines.FirstInline is { } start) text.Inlines.InsertBefore(start, label); else text.Inlines.Add(label);
                // The other lines begin below the text and not below its label.
                double width = Measure(label.Text, FontWeights.Normal);
                (text.Margin, text.TextIndent) = (text.Margin with { Left = width }, -width);
            }
            if (tasks)
            {
                // Only what can be read: ticking it would change the file.
                if (row.Blocks.FirstBlock is not Paragraph first) { first = new Paragraph { Margin = new Thickness(0) }; if (row.Blocks.FirstBlock is { } before) row.Blocks.InsertBefore(before, first); else row.Blocks.Add(first); }
                var box = new Run(item.Done switch { true => "☑  ", false => "☐  ", null => "•  " }) { FontFamily = new FontFamily("Segoe UI Symbol") };
                if (first.Inlines.FirstInline is { } start) first.Inlines.InsertBefore(start, box); else first.Inlines.Add(box);
            }
            result.ListItems.Add(row);
        }
        return result;
    }

    private Table CreateTable(MdTable table)
    {
        var result = new Table { CellSpacing = 0, Margin = new Thickness(0, 0, 0, 14), BorderThickness = new Thickness(1, 1, 0, 0) };
        result.SetResourceReference(Block.BorderBrushProperty, "Ac.Line");
        var group = new TableRowGroup();
        result.RowGroups.Add(group);
        var pictures = new List<(Image Image, int Column, int Span)>();
        if (table.Header.Any(c => c.Count > 0)) AddRow(table.Header, 0);
        for (int r = 0; r < table.Rows.Count; r++) AddRow(table.Rows[r], r + 1);

        // The document control can only share the width evenly. As wide as their texts looks better, so the longest ones are measured, and the pictures of a Word document.
        double[] widths = table.Columns.Select((_, c) =>
        {
            var cells = table.Rows.Prepend(table.Header).Where((_, r) => Span(r, c) == 1).Select(r => r[c]).ToList();
            double text = cells.Select(LongestLine).OrderByDescending(t => t.Length).Take(3).Append("").Max(t => Measure(t, FontWeights.SemiBold));
            double picture = cells.SelectMany(cell => MdBlock.Images([new MdParagraph(cell)])).Where(i => _page?.Pictures.ContainsKey(i.Source) == true).Select(i => Math.Min(i.Width ?? 0, 4000)).Append(0).Max();
            return Math.Max(text, picture) + 2 * SmallPadding + 14;
        }).ToArray();
        foreach (double _ in widths) result.Columns.Add(new TableColumn());
        _tables.Add((result, widths, pictures));
        return result;

        int Span(int r, int c) => table.Spans?[r][c] ?? 1;

        // A cell from a Word document can have several paragraphs.
        static string LongestLine(IReadOnlyList<MdInline> cell) => !cell.Any(i => i is MdBreak) ? MdInline.PlainText(cell)
            : cell.Aggregate(new List<List<MdInline>> { new() }, (lines, i) => { if (i is MdBreak) lines.Add([]); else lines[^1].Add(i); return lines; }).Select(MdInline.PlainText).MaxBy(t => t.Length)!;

        void AddRow(IReadOnlyList<IReadOnlyList<MdInline>> cells, int r)
        {
            bool isHeader = r == 0;
            var row = new TableRow();
            if (isHeader) row.SetResourceReference(TextElement.BackgroundProperty, "Ac.Field");
            for (int c = 0; c < cells.Count; c++)
            {
                if (Span(r, c) == 0) continue;
                var text = new Paragraph { Margin = new Thickness(0) };
                int first = _images.Count;
                AddInlines(text.Inlines, cells[c]);
                for (int i = first; i < _images.Count; i++) pictures.Add((_images[i].Image, c, Span(r, c)));
                var cell = new TableCell(text)
                {
                    ColumnSpan = Span(r, c),
                    Padding = new Thickness(SmallPadding + 3, 4, SmallPadding + 3, 5), BorderThickness = new Thickness(0, 0, 1, 1), FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal,
                    TextAlignment = table.Columns[c] switch { MdAlign.Center => TextAlignment.Center, MdAlign.Right => TextAlignment.Right, _ => TextAlignment.Left },
                };
                cell.SetResourceReference(TableCell.BorderBrushProperty, "Ac.Line");
                row.Cells.Add(cell);
            }
            group.Rows.Add(row);
        }
    }

    private static double Measure(string text, FontWeight weight) =>
        new FormattedText(text.Length > 300 ? text[..300] : text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(TextFont, FontStyles.Normal, weight, FontStretches.Normal), TextSize, Brushes.White, 1).WidthIncludingTrailingWhitespace;

    /// <summary>Columns as wide as their texts. When there is not enough room, the wide ones share what the narrow ones leave.</summary>
    internal static double[] Fit(double[] wanted, double room)
    {
        double[] result = [.. wanted];
        if (wanted.Sum() <= room) return result;
        List<int> wide = [.. Enumerable.Range(0, wanted.Length)];
        while (true)
        {
            double share = Math.Max(40, room / wide.Count);
            List<int> narrow = wide.FindAll(c => wanted[c] <= share);
            if (narrow.Count == 0 || narrow.Count == wide.Count) break;
            foreach (int c in narrow) { room -= wanted[c]; wide.Remove(c); }
        }
        double sum = wide.Sum(c => wanted[c]);
        // A long text gets more room than a shorter one, but not all of it.
        double even = Math.Max(40, room / wide.Count);
        foreach (int c in wide) result[c] = Math.Max(40, (even + room * wanted[c] / sum) / 2);
        return result;
    }

    private void FitWidth()
    {
        double room = (ActualWidth - 2 * _edge) * 100 / Zoom - 56 - 24; // without the margins and the scroll bar
        if (room <= 0) return;
        foreach (var (image, _, _) in _images) image.MaxWidth = room;
        foreach (var (table, widths, pictures) in _tables)
        {
            double[] fitted = Fit(widths, room);
            for (int c = 0; c < fitted.Length; c++) table.Columns[c].Width = new GridLength(fitted[c]);
            // A picture with its own width would not get smaller, and would reach into the next column.
            foreach (var (image, column, span) in pictures) image.MaxWidth = Math.Max(10, fitted.Skip(column).Take(span).Sum() - 2 * (SmallPadding + 3) - 1);
        }
    }

    // ---------------------------------------------------------------- inside of a paragraph

    private void AddInlines(InlineCollection target, IReadOnlyList<MdInline> inlines)
    {
        foreach (MdInline inline in inlines) target.Add(Create(inline));
    }

    private Inline Create(MdInline inline)
    {
        switch (inline)
        {
            case MdText text: return new Run(text.Text);
            case MdBreak: return new LineBreak();
            case MdCodeSpan code:
                var run = new Run(code.Text) { FontFamily = new FontFamily(Theme.Current.Settings.MonoFont) };
                run.SetResourceReference(TextElement.BackgroundProperty, "Ac.Field");
                return run;
            case MdStyled styled:
                var span = new Span();
                switch (styled.Style)
                {
                    case MdStyle.Bold: span.FontWeight = FontWeights.Bold; break;
                    case MdStyle.Italic: span.FontStyle = FontStyles.Italic; break;
                    case MdStyle.Strike: span.TextDecorations = TextDecorations.Strikethrough; break;
                    case MdStyle.Underline: span.TextDecorations = TextDecorations.Underline; break;
                    default: (span.BaselineAlignment, span.FontSize) = (styled.Style == MdStyle.Superscript ? BaselineAlignment.Superscript : BaselineAlignment.Subscript, TextSize * 0.75); break;
                }
                AddInlines(span.Inlines, styled.Children);
                return span;
            case MdLink link:
                var target = new Hyperlink { ToolTip = link.Target };
                target.SetResourceReference(TextElement.ForegroundProperty, "Ac.Link");
                target.Click += (_, _) => Follow(link.Target);
                AddInlines(target.Inlines, link.Children);
                return target;
            case MdImage image: return CreateImage(image);
            default: throw new ArgumentOutOfRangeException(nameof(inline));
        }
    }

    private void Follow(string target)
    {
        if (target.StartsWith('#') && (GoToAnchor(Uri.UnescapeDataString(target[1..])) || target.Length == 1)) return;
        LinkClicked?.Invoke(target);
    }

    /// <summary>
    /// The file on this computer that a link or a picture means. Null for anything else, also for a share on another computer
    /// than the one the text is on: just showing a text must not make Windows sign in somewhere.
    /// </summary>
    internal static string? LocalFile(string target, string from)
    {
        if (target.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) target = target["file:///".Length..];
        else if (HasScheme(target)) return null;
        int end = target.IndexOfAny(['?', '#']);
        string name = Uri.UnescapeDataString(end < 0 ? target : target[..end]);
        if (name.Length == 0 || name.Contains('\0') || PathUtil.Parent(from) is not { } directory) return null;
        string path = PathUtil.Full(name, directory);
        return PathUtil.IsRemote(path) && PathUtil.Root(path) != PathUtil.Root(from) ? null : path;
    }

    /// <summary>True for "https:" and the like, but not for a drive.</summary>
    internal static bool HasScheme(string target) => target.IndexOf(':') is > 1 and var colon && target.AsSpan(0, colon).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+-.") < 0;

    // ---------------------------------------------------------------- pictures

    private Inline CreateImage(MdImage image)
    {
        if (_page?.Pictures.ContainsKey(image.Source) != true) return Missing(image.Alt, image.Source);
        var control = new Image { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, ToolTip = image.Alt.Length > 0 ? image.Alt : null };
        if (image.Width is { } width) (control.Width, control.StretchDirection) = (Math.Min(width, 4000), StretchDirection.Both);
        _images.Add((control, image.Source, image.Alt));
        return new InlineUIContainer(control);
    }

    /// <summary>Stands for a picture that is not shown.</summary>
    private static Run Missing(string alt, string source)
    {
        var run = new Run(alt.Length > 0 ? $"[{alt}]" : "[picture]") { FontStyle = FontStyles.Italic, ToolTip = source };
        run.SetResourceReference(TextElement.ForegroundProperty, "Ac.Dim");
        return run;
    }

    /// <summary>
    /// Loads one after the other, but shows several together: every change to the text lays all of it out again.
    /// </summary>
    private async Task LoadImagesAsync()
    {
        if (_images.Count == 0 || _page is not { } page) return;
        const int patience = 400;
        var cancel = _loading = new CancellationTokenSource();
        var loaded = new List<(IEnumerable<(Image Image, string Source, string Alt)> Images, BitmapSource? Bitmap)>();
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        long shown = Environment.TickCount64;
        foreach (var same in _images.ToArray().GroupBy(i => i.Source))
        {
            // A small one is not needed in full size. Twice as fine is enough to enlarge the text.
            double? width = same.Any(i => double.IsNaN(i.Image.Width)) ? null : Math.Clamp(same.Max(i => i.Image.Width) * dpi * 2, 200, LargestPicture);
            BitmapSource? bitmap = await Task.Run(() => page.Pictures[same.Key]() is { } full ? Reduce(full, width) : null);
            if (cancel.IsCancellationRequested) return;
            loaded.Add((same, bitmap));
            if (Environment.TickCount64 - shown < patience) continue;
            ShowLoaded(loaded);
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (cancel.IsCancellationRequested) return;
            shown = Environment.TickCount64;
        }
        ShowLoaded(loaded);
    }

    private void ShowLoaded(List<(IEnumerable<(Image Image, string Source, string Alt)> Images, BitmapSource? Bitmap)> loaded)
    {
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        foreach (var (images, bitmap) in loaded)
            foreach (var (image, source, alt) in images)
                if (bitmap is not null)
                {
                    image.Source = bitmap;
                    if (double.IsNaN(image.Width)) image.MaxHeight = bitmap.PixelHeight / dpi; // one image pixel per device pixel, not larger
                }
                else if (image.Parent is InlineUIContainer { SiblingInlines: { } inlines } container)
                {
                    inlines.InsertBefore(container, Missing(alt, source));
                    inlines.Remove(container);
                }
        loaded.Clear();
    }

    /// <summary>A text can hold a hundred photos. In full size they would take gigabytes.</summary>
    /// <param name="width">In pixels, when it is known how wide the picture is shown. Then the width decides, so that a tall one stays sharp.</param>
    private static BitmapSource Reduce(BitmapSource bitmap, double? width)
    {
        double scale = Math.Min(width is { } wanted ? wanted / bitmap.PixelWidth : (double)LargestPicture / Math.Max(bitmap.PixelWidth, bitmap.PixelHeight),
            Math.Sqrt(MostPixels / ((double)bitmap.PixelWidth * bitmap.PixelHeight)));
        if (scale >= 1) return bitmap;
        var small = new CachedBitmap(new TransformedBitmap(bitmap, new ScaleTransform(scale, scale)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        small.Freeze();
        return small;
    }
}
