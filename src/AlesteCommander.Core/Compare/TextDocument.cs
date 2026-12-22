using System.IO;
using System.Text;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Core.Compare;

/// <param name="End">The line break as it is in the file, "" for a last line without one.</param>
public readonly record struct TextLine(string Text, string End);

/// <summary>What has to be put back to undo a change.</summary>
public sealed record TextEdit(TextDocument Document, int Start, int Count, IReadOnlyList<TextLine> Lines, object State);

/// <summary>A text file whose lines can be replaced. Encoding, mark and line breaks stay as they are, so saving changes nothing else.</summary>
public sealed class TextDocument
{
    private readonly bool _hasMark;
    private readonly (long, long)? _onDisk;
    /// <summary>Never changed, only replaced: a comparison that is still shown goes on using the lines it was made of.</summary>
    private List<TextLine> _lines = [];
    /// <summary>Identify the contents: every change makes a new object, and undoing it brings the old one back.</summary>
    private object _state = new(), _saved;

    public TextDocument(string path, byte[] bytes)
    {
        Path = path;
        _onDisk = NativeFind.Stamp(path);
        _saved = _state;
        Encoding = TextEncoding.Detect(bytes);
        byte[] mark = Encoding.GetPreamble();
        _hasMark = mark.Length > 0 && bytes.AsSpan().StartsWith(mark);
        string text = Encoding.GetString(bytes.AsSpan(_hasMark ? mark.Length : 0));
        for (int start = 0; start < text.Length;)
        {
            int end = text.AsSpan(start).IndexOfAny('\r', '\n');
            if (end < 0) { _lines.Add(new TextLine(text[start..], "")); break; }
            end += start;
            int next = text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? end + 2 : end + 1;
            _lines.Add(new TextLine(text[start..end], next - end == 2 ? "\r\n" : text[end] == '\r' ? "\r" : "\n"));
            start = next;
        }
        IsLossless = ToBytes().AsSpan().SequenceEqual(bytes);
    }

    public string Path { get; }
    public Encoding Encoding { get; }
    public IReadOnlyList<TextLine> Lines => _lines;
    public bool IsModified => _state != _saved;

    /// <summary>False when the file contains bytes that its encoding does not know. Saving would change them.</summary>
    public bool IsLossless { get; }

    /// <summary>The line break that this file uses.</summary>
    public string LineBreak => _lines.Find(l => l.End.Length > 0).End ?? "";

    public string EncodingName => Encoding.WebName + (_hasMark ? " with mark" : "");

    public bool IsChangedOnDisk => NativeFind.Stamp(Path) is var now && now != _onDisk && !(_ownStamp is { } own && own == now);
    private (long, long)? _ownStamp;

    /// <summary>Replaces lines. New ones get the line break of this file.</summary>
    public TextEdit Replace(int start, int count, IReadOnlyList<TextLine> lines)
    {
        string lineBreak = LineBreak is { Length: > 0 } own ? own : lines.FirstOrDefault(l => l.End.Length > 0).End ?? Environment.NewLine;
        bool atEnd = start + count == _lines.Count;
        var fresh = lines.Select((line, i) => line with { End = line.End.Length == 0 && atEnd && i == lines.Count - 1 ? "" : lineBreak }).ToList();
        // Lines that follow a last line without a break need one before them.
        if (start == _lines.Count && start > 0 && count == 0 && fresh.Count > 0 && _lines[start - 1].End.Length == 0)
        {
            start--;
            count = 1;
            fresh.Insert(0, _lines[start] with { End = lineBreak });
        }
        return Exchange(start, count, fresh, new object());
    }

    public void Undo(TextEdit edit) => Exchange(edit.Start, edit.Count, edit.Lines, edit.State);

    private TextEdit Exchange(int start, int count, IReadOnlyList<TextLine> lines, object state)
    {
        var undo = new TextEdit(this, start, lines.Count, _lines.GetRange(start, count), _state);
        var all = new List<TextLine>(_lines.Count - count + lines.Count);
        all.AddRange(_lines.GetRange(0, start));
        all.AddRange(lines);
        all.AddRange(_lines.GetRange(start + count, _lines.Count - start - count));
        _lines = all;
        _state = state;
        return undo;
    }

    private string Text()
    {
        var text = new StringBuilder();
        foreach (TextLine line in _lines) text.Append(line.Text).Append(line.End);
        return text.ToString();
    }

    private byte[] ToBytes() => [.. _hasMark ? Encoding.GetPreamble() : [], .. Encoding.GetBytes(Text())];

    /// <exception cref="InvalidOperationException">The text has characters that do not exist in the encoding of the file.</exception>
    public void Save()
    {
        string text = Text();
        if (Encoding.GetString(Encoding.GetBytes(text)) != text)
            throw new InvalidOperationException($"The copied text contains characters that do not exist in the encoding {Encoding.WebName} of this file. Nothing was saved: {Path}");
        byte[] bytes = ToBytes();
        // Writing over the old contents keeps attributes, permissions and links.
        using (var stream = new FileStream(PathUtil.Extended(Path), FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            stream.Write(bytes);
            stream.SetLength(bytes.Length);
        }
        _ownStamp = NativeFind.Stamp(Path);
        _saved = _state;
    }
}
