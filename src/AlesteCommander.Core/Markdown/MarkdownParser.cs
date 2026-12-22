using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace AlesteCommander.Core.Markdown;

/// <summary>
/// Reads Markdown as GitHub shows it: headings, lists, tables, code, quotes, links, pictures, and the few HTML tags that are common in it.
/// Every text is valid. What is not understood stays as it is, so nothing of a file is hidden except comments.
/// </summary>
public sealed partial class MarkdownParser
{
    /// <summary>A file of nothing but "&gt;" must not use up the stack.</summary>
    private const int MaxDepth = 16;

    private readonly CancellationToken _ct;
    /// <summary>Targets that are written elsewhere in the text: "[name]: target".</summary>
    private readonly Dictionary<string, string> _targets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _anchors = [];
    /// <summary>During the first reading, which only looks for the targets: a link can stand before its target, and that one in a list or a quote.</summary>
    private bool _isLooking = true;

    private MarkdownParser(CancellationToken ct) => _ct = ct;

    public static IReadOnlyList<MdBlock> Parse(string text, CancellationToken ct = default)
    {
        var parser = new MarkdownParser(ct);
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++) lines[i] = SpacesForTabs(lines[i]);
        var blocks = new List<MdBlock>();
        int start = FrontMatter(lines, blocks);
        var rest = new ArraySegment<string>(lines, start, lines.Length - start);
        parser.Blocks(rest, 0);
        parser._isLooking = false;
        parser._anchors.Clear();
        blocks.AddRange(parser.Blocks(rest, 0));
        return blocks;
    }

    // ---------------------------------------------------------------- lines

    private static string SpacesForTabs(string line)
    {
        if (!line.Contains('\t')) return line;
        var text = new StringBuilder();
        foreach (char c in line)
            if (c == '\t') text.Append(' ', 4 - text.Length % 4); else text.Append(c);
        return text.ToString();
    }

    private static int Indent(string line)
    {
        int at = line.AsSpan().IndexOfAnyExcept(' ');
        return at < 0 ? line.Length : at;
    }

    private static bool IsBlank(string line) => string.IsNullOrWhiteSpace(line);

    private static bool Begins(string line, string with) => line.AsSpan().TrimStart().StartsWith(with, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^ {0,3}\[(?!\^)([^\[\]]{1,200})\]: *(<[^<>]*>|[^ ]+)( +(""[^""]*""|'[^']*'|\([^()]*\)))? *$")]
    private static partial Regex DefinitionLine { get; }

    private static (string Name, string Target)? Definition(string line) =>
        line.Length < 4000 && Begins(line, "[") && DefinitionLine.Match(line) is { Success: true } m ? (m.Groups[1].Value.Trim(), Unescape(m.Groups[2].Value.Trim('<', '>'))) : null;

    /// <summary>Data about the text that some programs put at the top, between two lines "---".</summary>
    private static int FrontMatter(string[] lines, List<MdBlock> blocks)
    {
        if (lines.Length < 3 || lines[0].TrimEnd() != "---" || !lines[1].Contains(':')) return 0;
        int end = Array.FindIndex(lines, 1, l => l.TrimEnd() is "---" or "...");
        if (end < 0) return 0;
        blocks.Add(new MdCode(string.Join('\n', lines[1..end]), "yaml"));
        return end + 1;
    }

    /// <summary>The line that opens a code block: its character, how many of them, and what follows.</summary>
    private static (char Mark, int Count, string Info)? Fence(string line)
    {
        int indent = Indent(line);
        if (indent > 3 || indent == line.Length || line[indent] is not ('`' or '~')) return null;
        char mark = line[indent];
        ReadOnlySpan<char> rest = line.AsSpan(indent).TrimStart(mark);
        int count = line.Length - indent - rest.Length;
        return count < 3 || (mark == '`' && rest.Contains('`')) ? null : (mark, count, rest.Trim().ToString());
    }

    private static int HeadingLevel(string line)
    {
        int indent = Indent(line), level = 0;
        if (indent > 3) return 0;
        while (indent + level < line.Length && line[indent + level] == '#') level++;
        return level is >= 1 and <= 6 && (indent + level == line.Length || line[indent + level] == ' ') ? level : 0;
    }

    private static bool IsRule(string line)
    {
        ReadOnlySpan<char> text = line.AsSpan().Trim();
        if (Indent(line) > 3 || text.Length < 3 || text[0] is not ('-' or '*' or '_')) return false;
        return text.Count(text[0]) >= 3 && !text.ContainsAnyExcept(text[0], ' ');
    }

    /// <summary>The beginning of a list item.</summary>
    /// <param name="Kind">Items with another one belong to another list.</param>
    /// <param name="Content">Column of the text. Lines that are indented as far belong to the item.</param>
    private readonly record struct Marker(char Kind, int Number, int Content, bool Empty);

    private static Marker? ItemMarker(string line)
    {
        int indent = Indent(line), at = indent, number = 0;
        if (indent > 3 || indent == line.Length || IsRule(line)) return null;
        while (at < line.Length && at - indent < 9 && char.IsAsciiDigit(line[at])) number = number * 10 + line[at++] - '0';
        if (at == line.Length || !(at == indent ? line[at] is '-' or '+' or '*' : line[at] is '.' or ')')) return null;
        char kind = line[at++];
        int spaces = line.AsSpan(at).IndexOfAnyExcept(' ');
        if (spaces < 0) return new Marker(kind, number, at + 1, true);
        return spaces == 0 ? null : new Marker(kind, number, at + (spaces > 4 ? 1 : spaces), false);
    }

    [GeneratedRegex("^ *<h([1-6])[ >]", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlHeading { get; }

    /// <summary>True for lines that end a paragraph although no empty line stands before them.</summary>
    private static bool Interrupts(string line) =>
        HeadingLevel(line) > 0 || IsRule(line) || Fence(line) is not null || HtmlHeading.IsMatch(line)
        || (Indent(line) < 4 && (Begins(line, ">") || Begins(line, "<!--")))
        || (ItemMarker(line) is { Empty: false } marker && (marker.Kind is '-' or '+' or '*' || marker.Number == 1));

    // ---------------------------------------------------------------- blocks

    private List<MdBlock> Blocks(IReadOnlyList<string> lines, int depth)
    {
        var blocks = new List<MdBlock>();
        int noEnd = 0;
        for (int i = 0; i < lines.Count;)
        {
            _ct.ThrowIfCancellationRequested();
            string line = lines[i];
            if (IsBlank(line)) i++;
            else if (Indent(line) >= 4) blocks.Add(IndentedCode(lines, ref i));
            else if (Fence(line) is var (mark, count, info)) blocks.Add(FencedCode(lines, ref i, mark, count, info));
            else if (HeadingLevel(line) is > 0 and var level)
            {
                // Signs at the end belong to the ones at the beginning, but "C#" keeps its own.
                string text = line.Trim()[level..].Trim(), open = text.TrimEnd('#');
                blocks.Add(Heading(level, open.Length == 0 || open.EndsWith(' ') ? open.TrimEnd() : text));
                i++;
            }
            else if (IsRule(line)) { blocks.Add(new MdRule()); i++; }
            else if (Begins(line, "<!--") && CommentEnd(lines, i, ref noEnd) is { } commentEnd) i = commentEnd;
            else if (HtmlHeading.Match(line) is { Success: true } html && HtmlEnd(lines, i, $"</h{html.Groups[1].Value}>") is { } headingEnd)
            {
                blocks.Add(Heading(html.Groups[1].Value[0] - '0', string.Join('\n', Slice(lines, i, headingEnd).Select(l => l.Trim()))));
                i = headingEnd;
            }
            else if (Begins(line, "<pre") && HtmlEnd(lines, i, "</pre>") is { } preEnd)
            {
                string text = AnyTag.Replace(string.Join('\n', Slice(lines, i, preEnd)), m => KnownTags.Contains(m.Groups[1].Value) ? "" : m.Value);
                blocks.Add(new MdCode(WebUtility.HtmlDecode(text).Trim('\n'), ""));
                i = preEnd;
            }
            else if (depth < MaxDepth && Begins(line, ">")) blocks.Add(Quote(lines, ref i, depth));
            else if (depth < MaxDepth && ItemMarker(line) is { } marker) blocks.Add(List(lines, ref i, marker, depth));
            else if (TableColumns(lines, i) is { } columns) blocks.Add(Table(lines, ref i, columns));
            else Paragraph(lines, ref i, blocks);
        }
        return blocks;
    }

    private static IEnumerable<string> Slice(IReadOnlyList<string> lines, int from, int to) => Enumerable.Range(from, to - from).Select(i => lines[i]);

    private MdHeading Heading(int level, string text)
    {
        IReadOnlyList<MdInline> inlines = Inlines(text);
        string anchor = string.Concat(MdInline.PlainText(inlines).Trim().ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_')).Replace(' ', '-');
        int used = _anchors.GetValueOrDefault(anchor);
        _anchors[anchor] = used + 1;
        return new MdHeading(level, inlines, used == 0 ? anchor : $"{anchor}-{used}");
    }

    private static MdCode IndentedCode(IReadOnlyList<string> lines, ref int i)
    {
        var code = new List<string>();
        for (; i < lines.Count && (IsBlank(lines[i]) || Indent(lines[i]) >= 4); i++) code.Add(lines[i].Length > 4 ? lines[i][4..] : "");
        while (IsBlank(code[^1])) code.RemoveAt(code.Count - 1);
        return new MdCode(string.Join('\n', code), "");
    }

    private static MdCode FencedCode(IReadOnlyList<string> lines, ref int i, char mark, int count, string info)
    {
        int indent = Indent(lines[i++]);
        var code = new List<string>();
        for (; i < lines.Count; i++)
        {
            if (Fence(lines[i]) is { Info: "" } end && end.Mark == mark && end.Count >= count) { i++; break; }
            code.Add(lines[i][Math.Min(indent, Indent(lines[i]))..]);
        }
        return new MdCode(string.Join('\n', code), info.Split(' ', 2)[0]);
    }

    /// <summary>The line behind a comment that takes whole lines. Null when text follows it, which the paragraph then shows, or when it has no end.</summary>
    /// <param name="noEnd">Up to this line, earlier searches have found no end. Many comments without one would otherwise take forever.</param>
    private static int? CommentEnd(IReadOnlyList<string> lines, int start, ref int noEnd)
    {
        const int longest = 2000;
        for (int i = Math.Max(start, noEnd); i < Math.Min(lines.Count, start + longest); noEnd = ++i)
        {
            int end = lines[i].IndexOf("-->", i == start ? lines[i].IndexOf("<!--", StringComparison.Ordinal) + 4 : 0, StringComparison.Ordinal);
            if (end >= 0) return IsBlank(lines[i][(end + 3)..]) ? i + 1 : null;
        }
        return null;
    }

    private static int? HtmlEnd(IReadOnlyList<string> lines, int start, string tag)
    {
        const int longest = 500;
        for (int i = start; i < Math.Min(lines.Count, start + longest); i++)
            if (lines[i].AsSpan().TrimEnd().EndsWith(tag, StringComparison.OrdinalIgnoreCase)) return i + 1;
        return null;
    }

    private MdQuote Quote(IReadOnlyList<string> lines, ref int i, int depth)
    {
        var inner = new List<string>();
        for (; i < lines.Count && !IsBlank(lines[i]); i++)
        {
            string line = lines[i], text = line.TrimStart();
            if (text[0] == '>' && Indent(line) < 4) inner.Add(text.StartsWith("> ", StringComparison.Ordinal) ? text[2..] : text[1..]);
            else if (IsBlank(inner[^1]) || Interrupts(line)) break;
            else inner.Add(text); // the rest of a paragraph may do without the sign
        }
        return new MdQuote(Blocks(inner, depth + 1));
    }

    private MdList List(IReadOnlyList<string> lines, ref int i, Marker first, int depth)
    {
        var items = new List<MdItem>();
        bool loose = false, blank = false;
        while (i < lines.Count && ItemMarker(lines[i]) is { } marker && marker.Kind == first.Kind)
        {
            loose |= blank;
            blank = false;
            var inner = new List<string> { marker.Empty ? "" : lines[i][marker.Content..] };
            for (i++; i < lines.Count; i++)
            {
                string line = lines[i];
                if (IsBlank(line)) { blank = true; inner.Add(""); continue; }
                if (Indent(line) >= marker.Content) inner.Add(line[marker.Content..]);
                else if (blank || ItemMarker(line) is not null || Interrupts(line)) break;
                else inner.Add(line.TrimStart());
                blank = false;
            }
            while (inner.Count > 1 && inner[^1].Length == 0) inner.RemoveAt(inner.Count - 1);
            bool? done = inner[0] is ['[', ' ' or 'x' or 'X', ']', ' ', ..] ? inner[0][1] != ' ' : null;
            if (done is not null) inner[0] = inner[0][4..];
            List<MdBlock> blocks = Blocks(inner, depth + 1);
            loose |= blocks.Count(b => b is MdParagraph) > 1;
            items.Add(new MdItem(blocks, done));
        }
        return new MdList(first.Kind is '.' or ')', first.Number, loose, items);
    }

    private void Paragraph(IReadOnlyList<string> lines, ref int i, List<MdBlock> blocks)
    {
        var text = new List<string>();
        bool isBehindTarget = false;
        for (; i < lines.Count && !IsBlank(lines[i]); i++)
        {
            string line = lines[i];
            if (text.Count > 0)
            {
                string mark = line.Trim();
                if (Indent(line) < 4 && (!mark.AsSpan().ContainsAnyExcept('=') || !mark.AsSpan().ContainsAnyExcept('-')))
                {
                    blocks.Add(Heading(mark[0] == '=' ? 1 : 2, string.Join('\n', text)));
                    i++;
                    return;
                }
                if (Interrupts(line) || TableColumns(lines, i) is not null) break;
            }
            else if (Definition(line) is var (name, target)) { _targets.TryAdd(name, target); isBehindTarget = true; continue; }
            // No text yet, so there is no paragraph that a heading or a list would have to end.
            else if (isBehindTarget && (Interrupts(line) || TableColumns(lines, i) is not null)) return;
            text.Add(line.TrimStart());
        }
        // Lines of nothing but tags leave nothing behind.
        if (Inlines(string.Join('\n', text)) is { Count: > 0 } inlines) blocks.Add(new MdParagraph(inlines));
    }

    // ---------------------------------------------------------------- tables

    private static List<string> Cells(string line)
    {
        ReadOnlySpan<char> text = line.AsSpan().Trim();
        if (text.StartsWith("|")) text = text[1..];
        var cells = new List<string>();
        var cell = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] == '|') { cell.Append('|'); i++; }
            else if (text[i] == '|') { cells.Add(cell.ToString().Trim()); cell.Clear(); }
            else cell.Append(text[i]);
        }
        if (cell.ToString().Trim() is { Length: > 0 } last) cells.Add(last);
        return cells;
    }

    /// <summary>The columns when a table begins here, which the line below the header tells.</summary>
    private static List<MdAlign>? TableColumns(IReadOnlyList<string> lines, int i)
    {
        if (i + 1 >= lines.Count || !lines[i].Contains('|') || lines[i + 1].AsSpan().ContainsAnyExcept("|:- ") || !lines[i + 1].Contains('-')) return null;
        var columns = new List<MdAlign>();
        foreach (string cell in Cells(lines[i + 1]))
        {
            if (cell.Trim(':') is not { Length: > 0 } dashes || dashes.AsSpan().ContainsAnyExcept('-')) return null;
            columns.Add((cell[0] == ':', cell[^1] == ':') switch { (true, true) => MdAlign.Center, (true, false) => MdAlign.Left, (false, true) => MdAlign.Right, _ => MdAlign.None });
        }
        return Cells(lines[i]).Count == columns.Count ? columns : null;
    }

    private MdTable Table(IReadOnlyList<string> lines, ref int i, List<MdAlign> columns)
    {
        IReadOnlyList<IReadOnlyList<MdInline>> header = Row(lines[i]);
        var rows = new List<IReadOnlyList<IReadOnlyList<MdInline>>>();
        for (i += 2; i < lines.Count && !IsBlank(lines[i]) && !Interrupts(lines[i]); i++)
        {
            _ct.ThrowIfCancellationRequested();
            rows.Add(Row(lines[i]));
        }
        return new MdTable(columns, header, rows);

        List<IReadOnlyList<MdInline>> Row(string line)
        {
            List<string> cells = Cells(line);
            return columns.Select((_, c) => c < cells.Count ? Inlines(cells[c]) : []).ToList();
        }
    }

    // ---------------------------------------------------------------- inside of a paragraph

    private IReadOnlyList<MdInline> Inlines(string text) => _isLooking ? [] : new InlineReader(this, text, 0, false).Read();

    private static bool IsProtected(char next) => char.IsAscii(next) && !char.IsAsciiLetterOrDigit(next) && next is > ' ' and not (char)127;

    /// <summary>Takes away the backslashes that protect signs, and reads "&amp;amp;" and the like.</summary>
    private static string Unescape(string text)
    {
        if (!text.AsSpan().ContainsAny('\\', '&')) return text;
        var result = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
            if (text[i] == '\\' && i + 1 < text.Length && IsProtected(text[i + 1])) result.Append(text[++i]);
            else if (Entity(text, i) is var (character, end)) { result.Append(character); i = end - 1; }
            else result.Append(text[i]);
        return result.ToString();
    }

    private static (string Character, int End)? Entity(string text, int at)
    {
        const int longest = 34;
        if (text[at] != '&') return null;
        int length = text.AsSpan(at, Math.Min(longest, text.Length - at)).IndexOf(';') + 1;
        if (length < 3) return null;
        string code = text.Substring(at, length), character = WebUtility.HtmlDecode(code);
        return character == code ? null : (character, at + length);
    }

    [GeneratedRegex(@"</?([a-zA-Z][a-zA-Z0-9]*)\b[^<>]*>")]
    private static partial Regex AnyTag { get; }

    [GeneratedRegex(@"^<(/?)([a-zA-Z][a-zA-Z0-9]*)([ \n/][^<>]*)?>$")]
    private static partial Regex WholeTag { get; }

    [GeneratedRegex(@"(?<![a-zA-Z-])([a-zA-Z-]+) *= *(?:""([^""]*)""|'([^']*)'|([^ \n""'>]+))")]
    private static partial Regex Attribute { get; }

    /// <summary>Only these are taken for HTML. Anything else in angle brackets, as in List&lt;T&gt;, is shown.</summary>
    private static readonly HashSet<string> KnownTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "abbr", "article", "b", "big", "blockquote", "br", "center", "code", "dd", "del", "details", "div", "dl", "dt", "em", "figcaption", "figure", "font", "footer", "h1", "h2", "h3", "h4", "h5", "h6",
        "header", "hr", "i", "img", "ins", "kbd", "li", "mark", "nav", "ol", "p", "picture", "pre", "s", "samp", "section", "small", "source", "span", "strike", "strong", "sub", "summary", "sup", "table",
        "tbody", "td", "tfoot", "th", "thead", "tr", "tt", "u", "ul", "var",
    };

    private static string? Value(string attributes, string name) =>
        Attribute.Matches(attributes).FirstOrDefault(m => m.Groups[1].Value.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } m ? WebUtility.HtmlDecode(m.Groups[2].Value + m.Groups[3].Value + m.Groups[4].Value) : null;
}
