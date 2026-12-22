using System.Globalization;
using System.Text;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Core.Compare;

/// <summary>A row of one side as it is displayed.</summary>
/// <param name="Label">Line number or offset.</param>
/// <param name="Changes">The parts of the text that are different from the other side.</param>
public sealed record CompareCell(string Label, string Text, IReadOnlyList<(int Start, int Length)> Changes);

/// <summary>A row with a text that was searched for, and where in it the text is on both sides.</summary>
public sealed record CompareHit(int Row, IReadOnlyList<(int Start, int Length)> Left, IReadOnlyList<(int Start, int Length)> Right);

/// <summary>Two files in rows that stand side by side. Nothing in here changes, so it can be searched in the background while it is shown.</summary>
public abstract class Comparison
{
    /// <summary>More are not marked in a single row.</summary>
    private const int MaxMatches = 10000;

    public abstract int RowCount { get; }

    /// <summary>Stretches of different rows, from top to bottom.</summary>
    public abstract IReadOnlyList<(int Row, int Count)> Differences { get; }

    /// <summary>Null where a side has nothing to show.</summary>
    public abstract CompareCell? Cell(int row, bool right);

    /// <summary>The text of a cell alone, which is much faster than all of it.</summary>
    protected abstract string? Text(int row, bool right);

    protected virtual CompareOptions Search => CompareOptions.IgnoreCase;

    /// <summary>The next row behind the given one that has the text on one of its sides. Goes on at the top; null when no row has it.</summary>
    public CompareHit? Find(string text, int after, CancellationToken ct = default)
    {
        for (int i = 1; i <= RowCount; i++)
        {
            if (i % 256 == 0) ct.ThrowIfCancellationRequested();
            int row = (after + i) % RowCount;
            var (left, right) = (Matches(Text(row, false), text), Matches(Text(row, true), text));
            if (left.Count + right.Count > 0) return new CompareHit(row, left, right);
        }
        return null;
    }

    private List<(int Start, int Length)> Matches(string? line, string text)
    {
        var matches = new List<(int, int)>();
        CompareInfo compare = CultureInfo.CurrentCulture.CompareInfo;
        for (int start = 0; line is not null && start < line.Length && matches.Count < MaxMatches;)
        {
            int found = compare.IndexOf(line.AsSpan(start), text, Search, out int length);
            if (found < 0) break;
            matches.Add((start + found, length));
            start += found + Math.Max(1, length);
        }
        return matches;
    }

    /// <summary>Index of the difference at the row, or -1 - index of the next one.</summary>
    public int DifferenceAt(int row)
    {
        int low = 0, high = Differences.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (Differences[middle].Row + Differences[middle].Count <= row) low = middle + 1; else high = middle;
        }
        return low < Differences.Count && Differences[low].Row <= row ? low : -1 - low;
    }
}

public sealed class TextComparison : Comparison
{
    private const int TabWidth = 8, MaxDetail = 20000;

    private readonly List<(int Left, int Right)> _rows = [];
    private readonly List<(int Row, int Count)> _differences = [];
    private readonly List<DiffBlock> _blocks;
    private readonly bool _ignoreCase, _ignoreSpace;
    /// <summary>As they were when the files were compared. The documents have others as soon as something was copied.</summary>
    private readonly IReadOnlyList<TextLine> _leftLines, _rightLines;

    public TextComparison(TextDocument left, TextDocument right, bool ignoreCase = false, bool ignoreSpace = false, CancellationToken ct = default)
    {
        (Left, Right, _ignoreCase, _ignoreSpace) = (left, right, ignoreCase, ignoreSpace);
        (_leftLines, _rightLines) = (left.Lines, right.Lines);
        _blocks = TextDiff.Compare(Keys(_leftLines), Keys(_rightLines), Comparer, ct);
        int x = 0, y = 0;
        foreach (DiffBlock block in _blocks)
        {
            while (x < block.Left) _rows.Add((x++, y++));
            int count = Math.Max(block.LeftCount, block.RightCount);
            _differences.Add((_rows.Count, count));
            for (int i = 0; i < count; i++) _rows.Add((i < block.LeftCount ? x++ : -1, i < block.RightCount ? y++ : -1));
        }
        while (x < _leftLines.Count) _rows.Add((x++, y++));
    }

    public TextDocument Left { get; }
    public TextDocument Right { get; }
    public override int RowCount => _rows.Count;
    public override IReadOnlyList<(int Row, int Count)> Differences => _differences;

    private StringComparer Comparer => _ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private List<string> Keys(IReadOnlyList<TextLine> lines) => lines.Select(l => _ignoreSpace && l.Text.AsSpan().ContainsAny(' ', '\t', '\u00A0') ? string.Concat(l.Text.Where(c => !char.IsWhiteSpace(c))) : l.Text).ToList();

    /// <summary>Takes the lines of one difference over to the other side.</summary>
    public TextEdit Copy(int difference, bool toRight)
    {
        var (left, leftCount, right, rightCount) = _blocks[difference];
        return toRight
            ? Right.Replace(right, rightCount, Left.Lines.Skip(left).Take(leftCount).ToList())
            : Left.Replace(left, leftCount, Right.Lines.Skip(right).Take(rightCount).ToList());
    }

    public override CompareCell? Cell(int row, bool right)
    {
        var (x, y) = _rows[row];
        int line = right ? y : x;
        if (line < 0) return null;
        IReadOnlyList<(int, int)> changes = [];
        if (x >= 0 && y >= 0 && DifferenceAt(row) >= 0) changes = Changes(_leftLines[x].Text, _rightLines[y].Text, right);
        return Display((line + 1).ToString(), (right ? _rightLines : _leftLines)[line].Text, changes);
    }

    protected override string? Text(int row, bool right) =>
        (right ? _rows[row].Right : _rows[row].Left) is >= 0 and var line ? Display("", (right ? _rightLines : _leftLines)[line].Text, []).Text : null;

    /// <summary>Compares two lines word by word.</summary>
    private List<(int Start, int Length)> Changes(string left, string right, bool wantRight)
    {
        if (left.Length > MaxDetail || right.Length > MaxDetail) return [(0, (wantRight ? right : left).Length)];
        var a = Words(left);
        var b = Words(right);
        var ranges = new List<(int Start, int Length)>();
        foreach (DiffBlock block in TextDiff.Compare(a.Select(w => left.Substring(w.Start, w.Length)).ToList(), b.Select(w => right.Substring(w.Start, w.Length)).ToList(), Comparer))
        {
            var (words, from, count) = wantRight ? (b, block.Right, block.RightCount) : (a, block.Left, block.LeftCount);
            if (count > 0) ranges.Add((words[from].Start, words[from + count - 1].Start + words[from + count - 1].Length - words[from].Start));
        }
        return ranges;
    }

    /// <summary>Letters and digits in a row belong together, every other character stands alone.</summary>
    private List<(int Start, int Length)> Words(string text)
    {
        var words = new List<(int, int)>();
        for (int i = 0; i < text.Length;)
        {
            int start = i++;
            if (_ignoreSpace && char.IsWhiteSpace(text[start])) continue;
            if (char.IsLetterOrDigit(text[start])) while (i < text.Length && char.IsLetterOrDigit(text[i])) i++;
            words.Add((start, i - start));
        }
        return words;
    }

    /// <summary>Expands tabs and makes control characters visible; the changes move along.</summary>
    private static CompareCell Display(string label, string text, IReadOnlyList<(int Start, int Length)> changes)
    {
        bool plain = true;
        foreach (char c in text) if (char.IsControl(c)) { plain = false; break; }
        if (plain) return new CompareCell(label, text, changes);
        var output = new StringBuilder(text.Length + 32);
        var columns = new int[text.Length + 1];
        for (int i = 0; i < text.Length; i++)
        {
            columns[i] = output.Length;
            if (text[i] == '\t') output.Append(' ', TabWidth - output.Length % TabWidth);
            else output.Append(char.IsControl(text[i]) ? '·' : text[i]);
        }
        columns[^1] = output.Length;
        return new CompareCell(label, output.ToString(), changes.Select(c => (columns[c.Start], columns[c.Start + c.Length] - columns[c.Start])).ToList());
    }
}

/// <summary>Files that are no text: 16 bytes per row, always compared at the same offset.</summary>
public sealed class BinaryComparison : Comparison
{
    private const int RowBytes = 16;

    private readonly byte[] _left, _right;
    private readonly List<(int Row, int Count)> _differences = [];

    public BinaryComparison(byte[] left, byte[] right, CancellationToken ct = default)
    {
        (_left, _right) = (left, right);
        int common = Math.Min(left.Length, right.Length), position = 0;
        while (position < common)
        {
            ct.ThrowIfCancellationRequested();
            position += left.AsSpan(position, common - position).CommonPrefixLength(right.AsSpan(position, common - position));
            if (position >= common) break;
            Add(position / RowBytes, 1);
            position = (position / RowBytes + 1) * RowBytes;
        }
        if (left.Length != right.Length) Add(common / RowBytes, RowCount - common / RowBytes);

        void Add(int row, int count)
        {
            if (_differences.Count > 0 && _differences[^1] is var last && last.Row + last.Count >= row) _differences[^1] = (last.Row, row + count - last.Row);
            else _differences.Add((row, count));
        }
    }

    public override int RowCount => (int)((Math.Max(_left.Length, _right.Length) + RowBytes - 1L) / RowBytes);
    public override IReadOnlyList<(int Row, int Count)> Differences => _differences;

    private const int TextStart = RowBytes * 3 + 2;

    /// <summary>Where the two digits of a byte stand. There is a gap in the middle.</summary>
    private static int Column(int index) => index * 3 + (index >= RowBytes / 2 ? 1 : 0);

    /// <summary>In a large file there are millions of rows, and the rules of a language would take most of the time.</summary>
    protected override CompareOptions Search => CompareOptions.OrdinalIgnoreCase;

    public override CompareCell? Cell(int row, bool right)
    {
        if (Text(row, right) is not { } text) return null;
        int start = row * RowBytes;
        byte[] own = right ? _right : _left, other = right ? _left : _right;
        var changes = new List<(int, int)>();
        for (int i = 0; i < Math.Min(RowBytes, own.Length - start); i++)
            if (start + i >= other.Length || own[start + i] != other[start + i]) changes.AddRange([(Column(i), 2), (TextStart + i, 1)]);
        return new CompareCell(start.ToString("X8"), text, changes);
    }

    protected override string? Text(int row, bool right)
    {
        byte[] own = right ? _right : _left;
        int start = row * RowBytes, count = Math.Min(RowBytes, own.Length - start);
        if (count <= 0) return null;
        Span<char> line = stackalloc char[TextStart + RowBytes];
        line.Fill(' ');
        for (int i = 0; i < count; i++) own[start + i].TryFormat(line[Column(i)..], out _, "X2");
        int length = TextStart + TextEncoding.Ansi.GetChars(own.AsSpan(start, count), line[TextStart..]);
        foreach (ref char c in line[TextStart..length]) if (char.IsControl(c)) c = '.';
        return new string(line[..length]);
    }
}
