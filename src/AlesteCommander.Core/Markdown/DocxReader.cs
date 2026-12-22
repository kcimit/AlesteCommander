using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace AlesteCommander.Core.Markdown;

/// <param name="Note">Why something is missing at the end. Null when everything was read.</param>
public sealed record DocxText(IReadOnlyList<MdBlock> Blocks, string? Note);

/// <summary>
/// Reads the text of a Word document into the same blocks as a Markdown file: headings, lists, tables, links and pictures, but not the layout of the pages.
/// Elements are looked up by their local names, because Word has two sets of namespaces for the same things.
/// </summary>
public sealed class DocxReader
{
    /// <summary>Elements inside of each other. Real documents stay far below, but a made-up one could use up the stack.</summary>
    private const int MaxDepth = 60;
    /// <summary>A small file can hold gigabytes.</summary>
    private const int LargestPart = 50_000_000, LargestPicture = 200_000_000;
    /// <summary>A paragraph takes time to lay out even when it is short. In characters.</summary>
    private const int ParagraphCost = 20;

    private readonly Dictionary<string, ZipArchiveEntry> _parts;
    private readonly string _mainPart;
    private readonly int _limit;
    private readonly CancellationToken _ct;
    private readonly Dictionary<string, Style> _styles = [];
    private readonly string? _usualStyle;
    private readonly Dictionary<(string?, string?), Format> _formats = [];
    private readonly Dictionary<string, (string List, XElement Element)> _numbers = [];
    private readonly Dictionary<string, XElement> _lists = [];
    private readonly Dictionary<string, int?[]> _counters = [];
    private readonly HashSet<string> _numbersSeen = [];
    private readonly List<Field> _fields = [];
    private readonly List<(string Kind, string Id)> _notes = [];
    private readonly Dictionary<(string Kind, string Id), int> _noteNumbers = [];
    /// <summary>The parts that belong to the main one, by the last word of their kind, such as "styles".</summary>
    private readonly Dictionary<string, string> _kinds = [];
    private Dictionary<string, string> _links;
    private int _length;

    private DocxReader(ZipArchive zip, int limit, CancellationToken ct)
    {
        (_limit, _ct) = (limit, ct);
        _parts = Parts(zip);
        // By its kind and not by its name: Office 365 sometimes calls it document2.xml.
        var root = new Dictionary<string, string>();
        Links("", root);
        _mainPart = root.GetValueOrDefault("officeDocument") is { } main && _parts.ContainsKey(main) ? main : "word/document.xml";
        if (!_parts.ContainsKey(_mainPart)) throw new InvalidDataException("This is not a Word document.");
        _links = Links(_mainPart, _kinds);
        foreach (XElement style in Load(Part("styles"))?.Elements().Where(e => Is(e, "style")) ?? [])
        {
            if (Value(style, "styleId") is not { } id) continue;
            _styles.TryAdd(id, new Style(Value(Child(style, "name")) ?? id, Value(Child(style, "basedOn")), style));
            if (_usualStyle is null && Value(style, "type") == "paragraph" && IsOn(Value(style, "default") ?? "0")) _usualStyle = id;
        }
        foreach (XElement element in Load(Part("numbering"))?.Elements() ?? [])
            if (Is(element, "abstractNum") && Value(element, "abstractNumId") is { } list) _lists.TryAdd(list, element);
            else if (Is(element, "num") && Value(element, "numId") is { } number && Value(Child(element, "abstractNumId")) is { } its) _numbers.TryAdd(number, (its, element));
    }

    /// <param name="limit">In characters. The rest of a longer document is left out.</param>
    /// <exception cref="InvalidDataException">It is no Word document, damaged, or has a password.</exception>
    public static DocxText Read(Stream file, int limit, CancellationToken ct)
    {
        // A document with a password is not a zip file but the older container of Office.
        Span<byte> start = stackalloc byte[4];
        if (file.ReadAtLeast(start, 4, throwOnEndOfStream: false) == 4 && start.SequenceEqual((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0]))
            throw new InvalidDataException("This document has a password, or was saved by an old version of Word.");
        file.Position = 0;
        try
        {
            using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            return new DocxReader(zip, limit, ct).Read();
        }
        catch (XmlException e) { throw new InvalidDataException("This Word document is damaged.", e); }
    }

    /// <summary>The bytes of a picture, by the source that it has in the text. Null when it is not in the file.</summary>
    public static byte[]? ReadPicture(Stream file, string source)
    {
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (!Parts(zip).TryGetValue(source, out ZipArchiveEntry? entry) || entry.Length > LargestPicture) return null;
        using Stream stream = entry.Open();
        byte[] bytes = new byte[entry.Length];
        return stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) == bytes.Length ? bytes : null;
    }

    private bool IsFull => _length > _limit;

    private DocxText Read()
    {
        var flow = new Flow();
        string? note = null;
        try
        {
            // Piece by piece, so that of a very long document only the beginning gets into memory.
            using XmlReader reader = XmlReader.Create(_parts[_mainPart].Open(), Settings);
            while (reader.Read() && !(reader.NodeType == XmlNodeType.Element && reader.LocalName == "body")) { }
            if (reader.EOF) throw new InvalidDataException("This is not a Word document.");
            int depth = reader.Depth;
            reader.Read();
            while (!reader.EOF && reader.Depth > depth && note is null)
            {
                if (reader.NodeType != XmlNodeType.Element) { reader.Read(); continue; }
                ReadBlock(Take(reader, _ct), flow, 0);
                if (IsFull) note = "Only the beginning of this long document is shown.";
            }
        }
        catch (Exception e) when (e is XmlException or InvalidDataException && !flow.IsEmpty) { note = "The rest of this document is damaged, or too large."; }
        AddNotes(flow);
        List<MdBlock> blocks = flow.Finish();
        if (note is not null) blocks.AddRange([new MdRule(), new MdParagraph([new MdStyled(MdStyle.Italic, [new MdText(note)])])]);
        return new DocxText(blocks, note);
    }

    // ---------------------------------------------------------------- the parts of the file

    private static readonly XmlReaderSettings Settings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = LargestPart, IgnoreComments = true, IgnoreProcessingInstructions = true, CheckCharacters = false, CloseInput = true };

    private static Dictionary<string, ZipArchiveEntry> Parts(ZipArchive zip)
    {
        var parts = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in zip.Entries) parts.TryAdd(entry.FullName.Replace('\\', '/'), entry);
        return parts;
    }

    private XElement? Load(string part)
    {
        if (!_parts.TryGetValue(part, out ZipArchiveEntry? entry)) return null;
        // Without its styles or lists, a document can still be read.
        try { using XmlReader reader = XmlReader.Create(entry.Open(), Settings); reader.MoveToContent(); return Take(reader, _ct); }
        catch (Exception e) when (e is XmlException or InvalidDataException) { return null; }
    }

    /// <summary>
    /// The element at which the reader stands, with everything in it. XNode.ReadFrom would do the same, but with thousands of elements
    /// inside of each other it takes minutes. No real document goes as deep as those that are left out here.
    /// </summary>
    private static XElement Take(XmlReader reader, CancellationToken ct)
    {
        const int deepest = 300;
        int top = reader.Depth;
        XElement? first = null, parent = null;
        while (true)
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                ct.ThrowIfCancellationRequested();
                if (reader.Depth - top > deepest) { reader.Skip(); continue; }
                var element = new XElement(XName.Get(reader.LocalName, reader.NamespaceURI));
                bool isEmpty = reader.IsEmptyElement;
                while (reader.MoveToNextAttribute())
                    if (reader.Prefix != "xmlns" && reader.Name != "xmlns") element.Add(new XAttribute(XName.Get(reader.LocalName, reader.NamespaceURI), reader.Value));
                parent?.Add(element);
                first ??= element;
                if (!isEmpty) parent = element;
            }
            else if (reader.NodeType == XmlNodeType.EndElement) parent = parent?.Parent;
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace) parent?.Add(new XText(reader.Value));
            reader.Read();
            if (parent is null || reader.EOF) return first ?? new XElement("none");
        }
    }

    /// <summary>A part of the main one, such as its styles. Without a link of that kind, by its usual name.</summary>
    private string Part(string kind) => _kinds.TryGetValue(kind, out string? part) && _parts.ContainsKey(part) ? part : Resolve(_mainPart, kind + ".xml");

    /// <summary>What the names mean that a part uses for links and pictures: another part, or an address outside of the document.</summary>
    /// <param name="kinds">Gets the other parts by the last word of their kind.</param>
    private Dictionary<string, string> Links(string part, Dictionary<string, string>? kinds = null)
    {
        int slash = part.LastIndexOf('/') + 1;
        var links = new Dictionary<string, string>();
        foreach (XElement link in Load($"{part[..slash]}_rels/{part[slash..]}.rels")?.Elements() ?? [])
        {
            if (Value(link, "Id") is not { } id || Value(link, "Target") is not { } target) continue;
            bool isOutside = Value(link, "TargetMode") == "External";
            string to = isOutside ? target : Resolve(part, target);
            links.TryAdd(id, to);
            if (!isOutside && kinds is not null && Value(link, "Type") is { } kind) kinds.TryAdd(kind[(kind.LastIndexOf('/') + 1)..], to);
        }
        return links;
    }

    private static string Resolve(string part, string target)
    {
        if (target.StartsWith('#')) return target;
        var path = new List<string>();
        if (!target.StartsWith('/')) path.AddRange(part.Split('/')[..^1]);
        foreach (string name in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (name != "..") { if (name != ".") path.Add(name); }
            else if (path.Count > 0) path.RemoveAt(path.Count - 1);
        return string.Join('/', path);
    }

    // ---------------------------------------------------------------- elements

    private static bool Is(XElement element, string name) => element.Name.LocalName == name;
    private static XElement? Child(XElement? element, string name) => element?.Elements().FirstOrDefault(e => e.Name.LocalName == name);
    private static string? Value(XElement? element, string name = "val") => element?.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;
    private static int? Number(XElement? element, string name = "val") => int.TryParse(Value(element, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : null;
    private static bool IsOn(string value) => value is not ("0" or "false" or "off" or "none");
    /// <summary>Such as bold: on when the element is there, unless it says otherwise. Null when it is not there.</summary>
    private static bool? Switch(XElement? look, string name) => Child(look, name) is { } element ? IsOn(Value(element) ?? "1") : null;

    /// <summary>The same thing written for newer and for older programs. Taking both would show it twice.</summary>
    private static IEnumerable<XElement> OneOf(XElement alternatives) => (Child(alternatives, "Choice") ?? Child(alternatives, "Fallback"))?.Elements() ?? [];

    // ---------------------------------------------------------------- styles

    private sealed record Style(string Name, string? Parent, XElement Element);

    private readonly record struct Format(bool Bold, bool Italic, bool Strike, bool Underline, bool Superscript, bool Subscript, bool Hidden);

    /// <summary>A property from a style, or from the one that it is made from.</summary>
    private XElement? InStyle(string? id, string look, string property)
    {
        for (int i = 0; i < 20 && id is not null && _styles.TryGetValue(id, out Style? style); i++, id = style.Parent)
            if (Child(Child(style.Element, look), property) is { } found) return found;
        return null;
    }

    private Format FormatOf(XElement? look, string? paragraphStyle)
    {
        string? ownStyle = Value(Child(look, "rStyle"));
        if (!_formats.TryGetValue((paragraphStyle, ownStyle), out Format format))
        {
            string? place = Value(InStyle(ownStyle, "rPr", "vertAlign"));
            _formats[(paragraphStyle, ownStyle)] = format = new Format(On("b"), On("i"), On("strike"), On("u"), place == "superscript", place == "subscript", On("vanish"));
            bool On(string name) => (InStyle(ownStyle, "rPr", name) ?? InStyle(paragraphStyle, "rPr", name)) is { } element && IsOn(Value(element) ?? "1");
        }
        if (look is null) return format;
        string? raised = Value(Child(look, "vertAlign"));
        return new Format(Switch(look, "b") ?? format.Bold, Switch(look, "i") ?? format.Italic, Switch(look, "strike") ?? Switch(look, "dstrike") ?? format.Strike, Switch(look, "u") ?? format.Underline,
            raised is null ? format.Superscript : raised == "superscript", raised is null ? format.Subscript : raised == "subscript", Switch(look, "vanish") ?? format.Hidden);
    }

    /// <summary>1 to 6, or 0 for text that is no heading.</summary>
    private int HeadingLevel(XElement? look, string? style, string styleName)
    {
        if (styleName is "title" or "toc heading") return 1;
        if (Number(Child(look, "outlineLvl") ?? InStyle(style, "pPr", "outlineLvl")) is { } level) return level is >= 0 and < 9 ? Math.Min(level + 1, 6) : 0;
        return styleName.StartsWith("heading ", StringComparison.Ordinal) && int.TryParse(styleName[8..], out level) && level > 0 ? Math.Min(level, 6) : 0;
    }

    // ---------------------------------------------------------------- numbers of lists and headings

    /// <summary>Counts on. Null when the paragraph has neither a number nor a dot in front of it.</summary>
    private (int Level, bool Ordered, int Number, string Label, string List)? NextNumber(XElement? look, string? style)
    {
        XElement? own = Child(look, "numPr"), usual = InStyle(style, "pPr", "numPr");
        string? id = Value(Child(own, "numId")) ?? Value(Child(usual, "numId"));
        if (id is null or "0" || !_numbers.TryGetValue(id, out var number)) return null;
        string list = number.List;
        // A list can take its look from a style, which names another list.
        if (_lists.TryGetValue(list, out XElement? levels) && Value(Child(levels, "numStyleLink")) is { } link && Value(Child(InStyle(link, "pPr", "numPr"), "numId")) is { } other && _numbers.TryGetValue(other, out var target)) list = target.List;
        if (!_lists.TryGetValue(list, out levels)) return null;
        int level = Math.Clamp(Number(Child(own, "ilvl")) ?? Number(Child(usual, "ilvl"))
            ?? Number(levels.Elements().FirstOrDefault(l => Is(l, "lvl") && style is not null && Value(Child(l, "pStyle")) == style), "ilvl") ?? 0, 0, 8);

        if (!_counters.TryGetValue(list, out int?[]? counters)) _counters[list] = counters = new int?[9];
        if (_numbersSeen.Add(id))
            foreach (XElement change in number.Element.Elements().Where(e => Is(e, "lvlOverride")))
                if (Number(Child(change, "startOverride")) is { } first && Number(change, "ilvl") is { } at and >= 0 and <= 8) counters[at] = first - 1;
        for (int i = 0; i < level; i++) counters[i] ??= Start(i);
        int count = counters[level] is { } last ? last + 1 : Start(level);
        counters[level] = count;
        Array.Clear(counters, level + 1, 8 - level);

        XElement? definition = Level(level);
        if (Kind(level) == "bullet") return (level, false, 0, "", id);
        string text = Value(Child(definition, "lvlText")) ?? "";
        bool plain = Switch(definition, "isLgl") == true;
        var label = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
            if (text[i] == '%' && i + 1 < text.Length && text[i + 1] is >= '1' and <= '9') { int part = text[++i] - '1'; label.Append(Write(counters[part] ?? Start(part), plain ? "decimal" : Kind(part))); }
            else label.Append(text[i]);
        return label.ToString().Trim() is { Length: > 0 } result ? (level, true, count, result, id) : null;

        XElement? Level(int index) => number.Element.Elements().Where(e => Is(e, "lvlOverride") && Number(e, "ilvl") == index).Select(e => Child(e, "lvl")).FirstOrDefault(e => e is not null)
            ?? levels.Elements().FirstOrDefault(e => Is(e, "lvl") && Number(e, "ilvl") == index);
        string Kind(int index) => Value(Child(Level(index), "numFmt")) ?? "decimal";
        int Start(int index) => Number(Child(Level(index), "start")) ?? 1;
    }

    private static string Write(int number, string kind)
    {
        if (number > 0 && kind is "lowerLetter" or "upperLetter") return new string((char)((kind == "lowerLetter" ? 'a' : 'A') + (number - 1) % 26), Math.Min((number - 1) / 26 + 1, 10));
        if (number is > 0 and < 4000 && kind is "lowerRoman" or "upperRoman")
        {
            var roman = new StringBuilder();
            foreach (var (value, sign) in new[] { (1000, "m"), (900, "cm"), (500, "d"), (400, "cd"), (100, "c"), (90, "xc"), (50, "l"), (40, "xl"), (10, "x"), (9, "ix"), (5, "v"), (4, "iv"), (1, "i") })
                for (; number >= value; number -= value) roman.Append(sign);
            return kind == "lowerRoman" ? roman.ToString() : roman.ToString().ToUpperInvariant();
        }
        return kind switch { "none" => "", "decimalZero" => number.ToString("00", CultureInfo.InvariantCulture), _ => number.ToString(CultureInfo.InvariantCulture) };
    }

    // ---------------------------------------------------------------- blocks

    private sealed record Item(int Level, bool Ordered, int Number, string? Label, string List, MdBlock Text);

    /// <summary>Blocks one after the other. Word has no lists, only paragraphs with a level, so those are put together at the end of each list.</summary>
    private sealed class Flow
    {
        private readonly List<MdBlock> _blocks = [];
        private readonly List<Item> _items = [];
        private List<MdInline>? _contents;

        /// <summary>Names for the next block.</summary>
        public List<string> Anchors { get; } = [];
        public bool IsEmpty => _blocks.Count == 0 && _items.Count == 0;

        public void Add(MdBlock block)
        {
            EndList();
            _contents = null;
            _blocks.Add(Named(block));
        }

        public void Add(Item item)
        {
            _contents = null;
            _items.Add(item with { Text = Named(item.Text) });
        }

        /// <summary>A line of the table of contents. They stand close together.</summary>
        public void AddContents(int level, IReadOnlyList<MdInline> line)
        {
            if (_contents is null)
            {
                var lines = new List<MdInline>();
                Add(new MdParagraph(lines));
                _contents = lines;
            }
            else _contents.Add(new MdBreak());
            if (level > 1) _contents.Add(new MdText(new string(' ', Math.Min(level, 9) - 1)));
            _contents.AddRange(line);
        }

        public List<MdBlock> Finish()
        {
            EndList();
            return _blocks;
        }

        private MdBlock Named(MdBlock block)
        {
            if (Anchors.Count == 0) return block;
            block = block with { Anchors = [.. block.Anchors, .. Anchors] };
            Anchors.Clear();
            return block;
        }

        private void EndList()
        {
            for (int at = 0; at < _items.Count;) _blocks.Add(Take(ref at));
            _items.Clear();
        }

        /// <summary>One list, with everything deeper inside of it.</summary>
        private MdList Take(ref int at)
        {
            Item first = _items[at];
            var items = new List<MdItem>();
            while (at < _items.Count && _items[at] is var item && item.Level == first.Level && item.Ordered == first.Ordered && (item.List == first.List || !item.Ordered))
            {
                var blocks = new List<MdBlock> { item.Text };
                at++;
                while (at < _items.Count && _items[at].Level > first.Level) blocks.Add(Take(ref at));
                items.Add(new MdItem(blocks, null, item.Label));
            }
            return new MdList(first.Ordered, first.Number, false, items);
        }
    }

    private void ReadBlock(XElement element, Flow flow, int depth)
    {
        _ct.ThrowIfCancellationRequested();
        if (depth > MaxDepth || IsFull) return;
        switch (element.Name.LocalName)
        {
            case "p": ReadParagraph(element, flow, depth); break;
            case "tbl": ReadTable(element, flow, depth); break;
            case "bookmarkStart": if (Value(element, "name") is { } name) flow.Anchors.Add(name); break;
            case "sdt" or "sdtContent" or "customXml" or "smartTag" or "ins" or "moveTo": foreach (XElement child in element.Elements()) ReadBlock(child, flow, depth + 1); break;
            case "AlternateContent": foreach (XElement child in OneOf(element)) ReadBlock(child, flow, depth + 1); break;
        }
    }

    private void ReadParagraph(XElement element, Flow flow, int depth)
    {
        _length += ParagraphCost;
        XElement? look = Child(element, "pPr");
        string? style = Value(Child(look, "pStyle")) ?? _usualStyle;
        string styleName = style is not null && _styles.TryGetValue(style, out Style? known) ? known.Name.ToLowerInvariant() : "";
        int heading = HeadingLevel(look, style, styleName);
        var line = new Line(style, flow.Anchors);
        foreach (XElement child in element.Elements()) ReadInline(child, line, null, depth + 1);
        // Bold looks odd in a heading, which is bold itself.
        IReadOnlyList<MdInline> text = line.Finish(ignoreBold: heading > 0);
        bool isEmpty = string.IsNullOrWhiteSpace(MdInline.PlainText(text)), hasPicture = MdBlock.Images([new MdParagraph(text)]).Any();
        // Empty paragraphs are only there for distance.
        if (!isEmpty || hasPicture)
        {
            var number = NextNumber(look, style);
            if (heading > 0 && !isEmpty) flow.Add(new MdHeading(heading, number is { Ordered: true } n ? [new MdText(n.Label + " "), .. text] : text, ""));
            else if (number is var (level, ordered, count, label, list)) flow.Add(new Item(level, ordered, count, !ordered || label == $"{count}." ? null : label, list, new MdParagraph(text)));
            else if (styleName.StartsWith("toc ", StringComparison.Ordinal) && int.TryParse(styleName[4..], out int contents)) flow.AddContents(contents, text);
            else if (styleName is "quote" or "intense quote") flow.Add(new MdQuote([new MdParagraph(text)]));
            else flow.Add(new MdParagraph(text));
        }
        if (line.Boxes.Finish() is { Count: > 0 } boxes) flow.Add(new MdQuote(boxes));
    }

    // ---------------------------------------------------------------- tables

    private sealed record Cell(IReadOnlyList<MdBlock> Blocks, int Span, MdAlign Align);

    private void ReadTable(XElement element, Flow flow, int depth)
    {
        const int mostColumns = 64;
        var rows = new List<List<Cell>>();
        bool? hasHeader = null;
        foreach (XElement row in Inside(element, "tr", depth))
        {
            if (IsFull) break;
            XElement? look = Child(row, "trPr");
            if (Child(look, "del") is not null) continue;
            hasHeader ??= Switch(look, "tblHeader") == true || HasHeader(Child(element, "tblPr"));
            var cells = new List<Cell>();
            // Cells and rows take time to lay out even without any text, and a made-up file can have millions of them.
            int rowStart = _length;
            if (Number(Child(look, "gridBefore")) is { } before and > 0) cells.Add(new Cell([], Math.Min(before, mostColumns), MdAlign.None));
            foreach (XElement cell in Inside(row, "tc", depth))
            {
                if (IsFull) break;
                int cellStart = _length;
                var content = new Flow();
                foreach (XElement child in cell.Elements()) ReadBlock(child, content, depth + 1);
                if (_length == cellStart) _length += ParagraphCost;
                List<MdBlock> blocks = content.Finish();
                flow.Anchors.AddRange(content.Anchors);
                XElement? first = Child(Child(cell, "p"), "pPr");
                string? align = Value(Child(first, "jc") ?? InStyle(Value(Child(first, "pStyle")), "pPr", "jc"));
                cells.Add(new Cell(blocks, Math.Clamp(Number(Child(Child(cell, "tcPr"), "gridSpan")) ?? 1, 1, mostColumns), align switch { "center" => MdAlign.Center, "right" or "end" => MdAlign.Right, _ => MdAlign.None }));
            }
            if (cells.Count == 0) continue;
            if (_length == rowStart) _length += ParagraphCost;
            rows.Add(cells);
        }
        if (rows.Count == 0) return;
        // A frame around a part of the text, and not really a table.
        if (rows is [[var only]])
        {
            foreach (MdBlock block in only.Blocks) flow.Add(block);
            return;
        }

        int columns = Math.Min(rows.Max(r => r.Sum(c => c.Span)), mostColumns);
        var texts = new List<IReadOnlyList<IReadOnlyList<MdInline>>>();
        var spans = new List<IReadOnlyList<int>>();
        var aligns = new MdAlign?[columns];
        for (int r = 0; r < rows.Count; r++)
        {
            var text = new IReadOnlyList<MdInline>[columns];
            int[] span = new int[columns];
            Array.Fill(text, []);
            int c = 0;
            foreach (Cell cell in rows[r])
            {
                if (c >= columns) break;
                text[c] = Flatten(cell.Blocks);
                span[c] = Math.Min(cell.Span, columns - c);
                flow.Anchors.AddRange(cell.Blocks.SelectMany(b => b.Anchors));
                // A column stands to the right only when all of it does. The heading may be different.
                if (cell.Span == 1 && text[c].Count > 0 && (r > 0 || hasHeader != true)) aligns[c] = aligns[c] is null || aligns[c] == cell.Align ? cell.Align : MdAlign.None;
                c += cell.Span;
            }
            for (; c < columns; c++) span[c] = 1;
            texts.Add(text);
            spans.Add(span);
        }
        bool header = hasHeader == true && rows.Count > 1;
        flow.Add(new MdTable([.. aligns.Select(a => a ?? MdAlign.None)], header ? texts[0] : [.. Enumerable.Repeat<IReadOnlyList<MdInline>>([], columns)], header ? texts[1..] : texts)
        {
            Spans = spans.All(s => s.All(n => n == 1)) ? null : header ? spans : [Enumerable.Repeat(1, columns).ToArray(), .. spans],
        });
    }

    /// <summary>Rows or cells, also those in a form field and those that somebody has inserted.</summary>
    private static IEnumerable<XElement> Inside(XElement element, string name, int depth) => depth > MaxDepth ? [] : element.Elements().SelectMany(e =>
        Is(e, name) ? [e] : e.Name.LocalName is "sdt" or "sdtContent" or "customXml" or "ins" or "moveTo" ? Inside(e, name, depth + 1) : []);

    /// <summary>Word marks the first row of nearly every table as special. It only looks like that when the style of the table has a look for it.</summary>
    private bool HasHeader(XElement? look)
    {
        XElement? marks = Child(look, "tblLook");
        bool isSpecial = Value(marks, "firstRow") is { } first ? IsOn(first) : int.TryParse(Value(marks), NumberStyles.HexNumber, null, out int bits) && (bits & 0x20) != 0;
        string? style = Value(Child(look, "tblStyle"));
        for (int i = 0; isSpecial && i < 20 && style is not null && _styles.TryGetValue(style, out Style? known); i++, style = known.Parent)
            if (known.Element.Elements().Any(e => Is(e, "tblStylePr") && Value(e, "type") == "firstRow")) return true;
        return false;
    }

    /// <summary>A cell holds only text and pictures. What else Word has put there becomes lines.</summary>
    private static List<MdInline> Flatten(IEnumerable<MdBlock> blocks)
    {
        var result = new List<MdInline>();
        Append(blocks, "");
        return result;

        void Line(string start, IReadOnlyList<MdInline> text)
        {
            if (result.Count > 0) result.Add(new MdBreak());
            if (start.Length > 0) result.Add(new MdText(start));
            result.AddRange(text);
        }

        void Append(IEnumerable<MdBlock> list, string start)
        {
            foreach (MdBlock block in list)
                switch (block)
                {
                    case MdHeading heading: Line(start, [new MdStyled(MdStyle.Bold, heading.Text)]); break;
                    case MdParagraph paragraph: Line(start, paragraph.Text); break;
                    case MdQuote quote: Append(quote.Blocks, start); break;
                    case MdList items:
                        for (int i = 0; i < items.Items.Count; i++)
                        {
                            MdItem item = items.Items[i];
                            Append(item.Blocks.Take(1), start + (item.Label ?? (items.Ordered ? $"{items.Start + i}." : "•")) + " ");
                            Append(item.Blocks.Skip(1), start + ' ');
                        }
                        break;
                    case MdTable table:
                        foreach (var row in table.Rows.Prepend(table.Header))
                            if (row.Any(c => c.Count > 0)) Line(start, [.. row.Where(c => c.Count > 0).SelectMany((c, i) => i == 0 ? c : [new MdText("  |  "), .. c])]);
                        break;
                }
        }
    }

    // ---------------------------------------------------------------- inside of a paragraph

    /// <summary>A paragraph while it is read.</summary>
    private sealed class Line(string? style, List<string> anchors)
    {
        private readonly List<(MdInline Inline, Format Format, string? Link)> _pieces = [];

        public string? Style => style;
        public List<string> Anchors => anchors;
        /// <summary>What stands in text boxes that hang on this paragraph.</summary>
        public Flow Boxes { get; } = new();

        public void Add(MdInline inline, Format format, string? link) => _pieces.Add((inline, format, link));

        /// <summary>Word cuts a text into many pieces that look the same. They are put together again.</summary>
        public IReadOnlyList<MdInline> Finish(bool ignoreBold)
        {
            var result = new List<MdInline>();
            for (int i = 0; i < _pieces.Count;)
            {
                string? link = _pieces[i].Link;
                var inside = new List<MdInline>();
                while (i < _pieces.Count && _pieces[i].Link == link)
                {
                    Format format = _pieces[i].Format;
                    var same = new List<MdInline>();
                    var text = new StringBuilder();
                    for (; i < _pieces.Count && _pieces[i].Link == link && _pieces[i].Format == format; i++)
                    {
                        if (_pieces[i].Inline is MdText piece) { text.Append(piece.Text); continue; }
                        EndText();
                        same.Add(_pieces[i].Inline);
                    }
                    EndText();
                    if (ignoreBold) format = format with { Bold = false };
                    if (link is not null) format = format with { Underline = false }; // a link looks like one anyway
                    inside.AddRange(Styled(same, format));

                    void EndText()
                    {
                        if (text.Length > 0) same.Add(new MdText(text.ToString()));
                        text.Clear();
                    }
                }
                if (link is null) result.AddRange(inside); else result.Add(new MdLink(link, inside));
            }
            return result;
        }

        private static IReadOnlyList<MdInline> Styled(IReadOnlyList<MdInline> inlines, Format format)
        {
            foreach (var (isOn, kind) in new[] { (format.Superscript, MdStyle.Superscript), (format.Subscript, MdStyle.Subscript), (format.Strike, MdStyle.Strike), (format.Underline, MdStyle.Underline), (format.Italic, MdStyle.Italic), (format.Bold, MdStyle.Bold) })
                if (isOn) inlines = [new MdStyled(kind, inlines)];
            return inlines;
        }
    }

    /// <summary>Text that Word works out, such as a link or the number of a page. First comes how, and behind a separator the result.</summary>
    private sealed class Field
    {
        public StringBuilder Code { get; } = new();
        public bool HasResult { get; set; }
        public string? Link { get; set; }
    }

    private void ReadInline(XElement element, Line line, string? link, int depth)
    {
        if (depth > MaxDepth || IsFull) return;
        switch (element.Name.LocalName)
        {
            case "r": ReadRun(element, line, link, depth); return;
            case "bookmarkStart": if (Value(element, "name") is { } name) line.Anchors.Add(name); return;
            case "hyperlink":
                string? target = Value(element, "id") is { } id && _links.TryGetValue(id, out string? address) ? address : null;
                if (Value(element, "anchor") is { Length: > 0 } anchor) target += "#" + anchor;
                link = target ?? link;
                break;
            case "fldSimple": link = LinkOf(Value(element, "instr") ?? "") ?? link; break;
            case "oMath": ReadMath(element, line, FormatOf(null, line.Style), depth); return;
            case "AlternateContent": foreach (XElement child in OneOf(element)) ReadInline(child, line, link, depth + 1); return;
            case "ins" or "moveTo" or "smartTag" or "customXml" or "sdt" or "sdtContent" or "dir" or "bdo" or "oMathPara": break;
            default: return;
        }
        foreach (XElement child in element.Elements()) ReadInline(child, line, link, depth + 1);
    }

    private void ReadRun(XElement run, Line line, string? link, int depth)
    {
        _ct.ThrowIfCancellationRequested(); // a single paragraph can be very long
        XElement? look = Child(run, "rPr");
        Format format = FormatOf(look, line.Style);
        foreach (XElement element in run.Elements())
        {
            if (IsFull) return;
            switch (element.Name.LocalName)
            {
                case "fldChar":
                    switch (Value(element, "fldCharType"))
                    {
                        case "begin" when _fields.Count < MaxDepth: _fields.Add(new Field()); break;
                        case "separate" when _fields is [.., var field]: (field.HasResult, field.Link) = (true, LinkOf(field.Code.ToString())); break;
                        case "end" when _fields.Count > 0: _fields.RemoveAt(_fields.Count - 1); break;
                    }
                    continue;
                case "instrText": if (_fields is [.., { HasResult: false } open]) open.Code.Append(element.Value); continue;
            }
            if (format.Hidden || _fields.Exists(f => !f.HasResult)) continue;
            string? target = link ?? _fields.FindLast(f => f.Link is not null)?.Link;
            switch (element.Name.LocalName)
            {
                case "t": Add(Readable(element.Value, Value(Child(look, "rFonts"), "ascii"))); break;
                case "tab" or "ptab": Add("\t"); break;
                case "noBreakHyphen": Add("‑"); break;
                case "sym": if (int.TryParse(Value(element, "char"), NumberStyles.HexNumber, null, out int code)) Add(Symbol((char)code, Value(element, "font"))); break;
                case "br" when Value(element, "type") is null or "textWrapping": Break(); break;
                case "cr": Break(); break;
                case "footnoteReference" or "endnoteReference":
                    if (Value(element, "id") is not { } id) break;
                    var note = (element.Name.LocalName[..^"Reference".Length], id);
                    if (!_noteNumbers.TryGetValue(note, out int number))
                    {
                        _notes.Add(note);
                        _noteNumbers[note] = number = _notes.Count;
                    }
                    string mark = number.ToString(CultureInfo.InvariantCulture);
                    _length += mark.Length;
                    line.Add(new MdText(mark), format with { Superscript = true }, $"#note {number}");
                    break;
                case "drawing" or "pict" or "object": ReadDrawing(element, line, format, target, null, "", depth + 1); break;
                case "AlternateContent":
                    foreach (XElement child in OneOf(element))
                        if (child.Name.LocalName is "drawing" or "pict" or "object") ReadDrawing(child, line, format, target, null, "", depth + 1);
                        else if (Is(child, "t")) Add(child.Value);
                    break;
                case "ruby": foreach (XElement child in Child(element, "rubyBase")?.Elements() ?? []) ReadInline(child, line, target, depth + 1); break;
            }

            void Add(string text)
            {
                if (Fit(text) is { Length: > 0 } shown) line.Add(new MdText(shown), format, target);
            }

            void Break()
            {
                _length++;
                line.Add(new MdBreak(), format, target);
            }
        }
    }

    /// <summary>What still has room of a text, which is then counted. A single one can be longer than everything that is shown.</summary>
    private string Fit(string text)
    {
        int room = Math.Max(0, _limit - _length);
        if (text.Length <= room)
        {
            _length += text.Length;
            return text;
        }
        _length = _limit + 1;
        return text[..room];
    }

    /// <summary>The address in a field such as HYPERLINK "https://example.org" \l "place".</summary>
    private static string? LinkOf(string code)
    {
        code = code.Trim();
        if (!code.StartsWith("HYPERLINK", StringComparison.OrdinalIgnoreCase)) return null;
        string[] parts = code.Split('"');
        string? link = null;
        for (int i = 1; i < parts.Length; i += 2)
            if (parts[i - 1].Contains("\\l", StringComparison.OrdinalIgnoreCase)) link += "#" + parts[i];
            else if (!parts[i - 1].Contains('\\')) link = parts[i];
        return link;
    }

    // ---------------------------------------------------------------- pictures, notes, formulas and signs

    /// <param name="width">In pixels, from the element around it.</param>
    private void ReadDrawing(XElement element, Line line, Format format, string? link, double? width, string alt, int depth)
    {
        if (depth > MaxDepth || IsFull) return;
        const double unitsPerPixel = 9525;
        switch (element.Name.LocalName)
        {
            case "inline" or "anchor":
                if (Number(Child(element, "extent"), "cx") is { } size and > 0) width = size / unitsPerPixel;
                alt = Value(Child(element, "docPr"), "descr") ?? alt;
                break;
            // Several in one frame: each has its own size, in the measure of the frame.
            case "wgp" or "wpc" or "grpSp" or "group": width = null; break;
            case "shape" or "rect": width = WidthIn(Value(element, "style")) ?? width; break;
            case "blip" or "imagedata":
                string? id = Value(element, "embed") ?? Value(element, "id") ?? Value(element, "link");
                line.Add(new MdImage(id is not null && _links.TryGetValue(id, out string? source) ? source : "", alt.Length > 0 ? alt : Value(element, "title") ?? "", width), format, link);
                _length += ParagraphCost;
                return;
            case "chart": line.Add(new MdImage("", "chart", null), format, link); return;
            case "relIds": line.Add(new MdImage("", "diagram", null), format, link); return;
            case "txbxContent": foreach (XElement child in element.Elements()) ReadBlock(child, line.Boxes, depth + 1); return;
            case "AlternateContent": foreach (XElement child in OneOf(element)) ReadDrawing(child, line, format, link, width, alt, depth + 1); return;
        }
        foreach (XElement child in element.Elements()) ReadDrawing(child, line, format, link, width, alt, depth + 1);
    }

    /// <summary>The width in pixels from a text such as "width:120.5pt;height:30pt".</summary>
    private static double? WidthIn(string? style)
    {
        const string name = "width:";
        if (style?.Split(';').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith(name, StringComparison.Ordinal)) is not { } width || width.Length < name.Length + 3) return null;
        double factor = width[^2..] switch { "pt" => 96 / 72.0, "in" => 96, "cm" => 96 / 2.54, "mm" => 9.6 / 2.54, _ => 0 };
        return factor > 0 && double.TryParse(width[name.Length..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value > 0 ? value * factor : null;
    }

    /// <summary>Footnotes stand at the end, because there are no pages.</summary>
    private void AddNotes(Flow flow)
    {
        if (_notes.Count == 0) return;
        var parts = new Dictionary<string, (Dictionary<string, XElement> Notes, Dictionary<string, string> Links)>();
        flow.Add(new MdRule());
        _fields.Clear();
        _length = 0; // they are not left out because the text before them was long
        for (int i = 0; i < _notes.Count && !IsFull; i++) // a note can have notes itself
        {
            var (kind, id) = _notes[i];
            if (!parts.TryGetValue(kind, out var part))
            {
                string name = Part(kind + "s");
                part = ([], Links(name));
                foreach (XElement note in Load(name)?.Elements() ?? []) if (Value(note, "id") is { } its) part.Notes.TryAdd(its, note);
                parts[kind] = part;
            }
            _links = part.Links;
            var content = new Flow();
            if (part.Notes.TryGetValue(id, out XElement? found)) foreach (XElement child in found.Elements()) ReadBlock(child, content, 1);
            List<MdInline> text = Flatten(content.Finish());
            if (text is [MdText first, ..]) text[0] = new MdText(first.Text.TrimStart()); // there is a space after the number already
            flow.Add(new MdParagraph([new MdStyled(MdStyle.Superscript, [new MdText($"{i + 1}")]), new MdText(" "), .. text]) { Anchors = [$"note {i + 1}"] });
        }
    }

    /// <summary>A formula in one line, such as (a+b)/2.</summary>
    private void ReadMath(XElement element, Line line, Format format, int depth)
    {
        if (depth > MaxDepth || IsFull) return;
        switch (element.Name.LocalName)
        {
            case "t": Write(Fit(element.Value)); return;
            case "f": Group("num", format, true); Write("/"); Group("den", format, true); return;
            case "sSup": Group("e", format); Group("sup", format with { Superscript = true }); return;
            case "sSub": Group("e", format); Group("sub", format with { Subscript = true }); return;
            case "sSubSup": Group("e", format); Group("sub", format with { Subscript = true }); Group("sup", format with { Superscript = true }); return;
            case "rad": Group("deg", format with { Superscript = true }); Write("√"); Group("e", format, true); return;
            case "nary": Write(Value(Child(Child(element, "naryPr"), "chr")) ?? "∫"); Group("sub", format with { Subscript = true }); Group("sup", format with { Superscript = true }); Group("e", format); return;
            case "d":
                XElement? look = Child(element, "dPr");
                Write(Value(Child(look, "begChr")) ?? "(");
                bool isFirst = true;
                foreach (XElement part in element.Elements().Where(e => Is(e, "e")))
                {
                    if (!isFirst) Write(Value(Child(look, "sepChr")) ?? "|");
                    isFirst = false;
                    Each(part, format);
                }
                Write(Value(Child(look, "endChr")) ?? ")");
                return;
            default: Each(element, format); return;
        }

        void Write(string text) => line.Add(new MdText(text), format, null);
        void Each(XElement parent, Format look)
        {
            foreach (XElement child in parent.Elements()) ReadMath(child, line, look, depth + 1);
        }
        void Group(string name, Format look, bool brackets = false)
        {
            if (Child(element, name) is not { } part) return;
            brackets &= part.Descendants().Where(e => Is(e, "t")).Sum(e => e.Value.Length) > 1;
            if (brackets) Write("(");
            Each(part, look);
            if (brackets) Write(")");
        }
    }

    /// <summary>Signs from fonts such as Symbol mean nothing in any other font.</summary>
    private static string Readable(string text, string? font)
    {
        if (!text.AsSpan().ContainsAnyInRange('', '')) return text;
        var result = new StringBuilder();
        foreach (char c in text) if (c is >= '' and <= '') result.Append(Symbol(c, font)); else result.Append(c);
        return result.ToString();
    }

    private static string Symbol(char code, string? font)
    {
        const string capitals = "ΑΒΧΔΕΦΓΗΙϑΚΛΜΝΟΠΘΡΣΤΥςΩΞΨΖ", letters = "αβχδεφγηιϕκλμνοπθρστυϖωξψζ";
        bool isWingdings = font?.Contains("dings", StringComparison.OrdinalIgnoreCase) == true;
        if (code is < '' or > '' && !isWingdings && font != "Symbol") return code.ToString();
        int low = code & 0xFF;
        if (isWingdings)
            return low switch { 0xFC => "✓", 0xFB => "✗", 0xA8 or 0x6F or 0x71 => "☐", 0xFE => "☑", 0xFD => "☒", 0xE0 or 0xE8 or 0xF0 => "→", 0xDF or 0xE7 => "←", 0xE1 or 0xE9 => "↑", 0xE2 or 0xEA => "↓", 0xD8 => "➢", 0xA7 or 0x6E => "▪", 0x4A => "☺", _ => "•" };
        if (low is >= 'A' and <= 'Z') return capitals[low - 'A'].ToString();
        if (low is >= 'a' and <= 'z') return letters[low - 'a'].ToString();
        return low switch
        {
            0x22 => "∀", 0x24 => "∃", 0x27 => "∋", 0x2D => "−", 0x40 => "≅", 0x5E => "⊥", 0xA2 => "′", 0xA3 => "≤", 0xA5 => "∞", 0xAB => "↔", 0xAC => "←", 0xAD => "↑", 0xAE => "→", 0xAF => "↓",
            0xB0 => "°", 0xB1 => "±", 0xB2 => "″", 0xB3 => "≥", 0xB4 => "×", 0xB5 => "∝", 0xB6 => "∂", 0xB7 => "•", 0xB8 => "÷", 0xB9 => "≠", 0xBA => "≡", 0xBB => "≈", 0xBC => "…",
            0xC6 => "∅", 0xC7 => "∩", 0xC8 => "∪", 0xCC => "⊂", 0xCE => "∈", 0xCF => "∉", 0xD0 => "∠", 0xD1 => "∇", 0xD5 => "∏", 0xD6 => "√", 0xD7 => "⋅", 0xD9 => "∧", 0xDA => "∨",
            0xDB => "⇔", 0xDC => "⇐", 0xDE => "⇒", 0xE5 => "∑", 0xF2 => "∫", > 0x20 and < 0x7F => ((char)low).ToString(), _ => "•",
        };
    }
}
