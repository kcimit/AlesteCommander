using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Core.Files;

/// <summary>
/// File comments in the descript.ion format shared by Double Commander, Total Commander and 4DOS. A comment is one line. The sign 4 begins what a program
/// adds to it, first its own mark. Behind the mark of comments with several lines, "\n" is a line break and "\\" a backslash. In all others, "D:\new" is a path.
/// </summary>
public static partial class Descriptions
{
    public const string FileName = "descript.ion";

    private const char Addition = '\u0004', SeveralLines = '\u00C2';

    /// <param name="Raw">The bytes of the line with its end. Lines that nobody changes are written back exactly like this.</param>
    /// <param name="Text">The line without the mark and its end.</param>
    /// <param name="Name">Empty when the line holds no comment.</param>
    private sealed record Line(byte[] Raw, string Text, bool IsMarked, string End, string Name = "", string Comment = "");

    private sealed record Contents(Encoding Encoding, byte[] Mark, List<Line> Lines);

    public static Dictionary<string, string> Read(string directory)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Line line in Load(directory)?.Lines ?? [])
            if (line.Name.Length > 0) result[line.Name] = line.Comment;
        return result;
    }

    public static void Write(string directory, string name, string comment)
    {
        var (encoding, mark, lines) = Load(directory) ?? new Contents(TextEncoding.Utf8Bom, TextEncoding.Utf8Bom.GetPreamble(), []);
        int at = lines.FindIndex(IsOld);
        lines.RemoveAll(IsOld);
        if (!string.IsNullOrWhiteSpace(comment))
        {
            comment = comment.Trim().Replace("\r\n", "\n");
            bool isMarked = comment.Contains('\n');
            string text = (name.Contains(' ') ? $"\"{name}\"" : name) + " " + (isMarked ? comment.Replace("\\", @"\\").Replace("\n", @"\n") : comment);
            if (encoding.GetString(encoding.GetBytes(text)) != text)
            {
                // The old encoding has no signs for the new comment, so the file changes to one that has.
                (encoding, mark) = (TextEncoding.Utf8Bom, TextEncoding.Utf8Bom.GetPreamble());
                lines = lines.ConvertAll(l => l with { Raw = Bytes(l, encoding) });
            }
            var line = new Line([], text, isMarked, "\r\n");
            lines.Insert(at < 0 ? lines.Count : at, line with { Raw = Bytes(line, encoding) });
        }

        string path = PathUtil.Extended(Path.Combine(directory, FileName));
        if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
        if (lines.TrueForAll(l => string.IsNullOrWhiteSpace(l.Text)))
        {
            File.Delete(path);
            return;
        }
        using (var output = new MemoryStream())
        {
            output.Write(mark);
            for (int i = 0; i < lines.Count; i++)
            {
                output.Write(lines[i].Raw);
                if (i < lines.Count - 1 && lines[i].End.Length == 0) output.Write(encoding.GetBytes("\r\n"));
            }
            File.WriteAllBytes(path, output.ToArray());
        }
        File.SetAttributes(path, FileAttributes.Hidden);

        bool IsOld(Line line) => line.Name.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The mark is a byte that stands for no letter, whatever the encoding makes of it.</summary>
    private static byte[] Bytes(Line line, Encoding encoding) =>
    [
        .. encoding.GetBytes(line.Text),
        .. !line.IsMarked ? [] : encoding is UnicodeEncoding ? encoding.GetBytes([Addition, SeveralLines]) : [(byte)Addition, (byte)SeveralLines],
        .. encoding.GetBytes(line.End),
    ];

    private static Contents? Load(string directory)
    {
        string path = PathUtil.Extended(Path.Combine(directory, FileName));
        // This file is found and not chosen, and what is changed goes back into it.
        if (NativeFind.Get(Path.Combine(directory, FileName)) is { } file && Links.WhyClosed(file) is { } closed) throw new IOException(closed);
        if (!File.Exists(path)) return null;
        byte[] bytes = File.ReadAllBytes(path);
        Encoding encoding = FindEncoding(bytes, directory);
        byte[] mark = encoding.GetPreamble();
        if (!bytes.AsSpan().StartsWith(mark)) mark = [];

        // Wide characters contain line feeds as single bytes, so such a file is split as text.
        var lines = new List<Line>();
        if (encoding is UnicodeEncoding)
            foreach (string text in Split(encoding.GetString(bytes, mark.Length, bytes.Length - mark.Length).ToCharArray(), '\n').Select(l => new string(l)))
                lines.Add(Parse(encoding.GetBytes(text), text));
        else
            foreach (byte[] raw in Split(bytes[mark.Length..], (byte)'\n'))
                lines.Add(Parse(raw, encoding.GetString(raw)));
        return new Contents(encoding, mark, lines);
    }

    private static IEnumerable<T[]> Split<T>(T[] all, T end) where T : IEquatable<T>
    {
        for (int start = 0; start < all.Length;)
        {
            int at = Array.IndexOf(all, end, start), next = at < 0 ? all.Length : at + 1;
            yield return all[start..next];
            start = next;
        }
    }

    private static Line Parse(byte[] raw, string text)
    {
        string line = text.TrimEnd('\r', '\n'), lineEnd = text[line.Length..];
        // Each encoding makes another sign of the mark.
        bool isMarked = line is [.., Addition, _];
        if (isMarked) line = line[..^2];
        int end = line.StartsWith('"') ? line.IndexOf('"', 1) : line.IndexOf(' ');
        if (end <= 0) return new Line(raw, line, isMarked, lineEnd);
        string comment = line[(end + 1)..].Trim();
        if (isMarked) comment = Escape().Replace(comment, m => m.Value == @"\n" ? "\n" : "\\");
        return new Line(raw, line, isMarked, lineEnd, line[(line[0] == '"' ? 1 : 0)..end], comment);
    }

    [GeneratedRegex(@"\\[n\\]")]
    private static partial Regex Escape();

    private static Encoding FindEncoding(byte[] bytes, string directory)
    {
        // The mark of 4DOS is no valid UTF-8, whatever the rest of the file is.
        byte[] plain = [.. Split(bytes, (byte)0x04).SelectMany((part, i) => i > 0 && part[0] == 0xC2 ? part[1..] : part)];
        Encoding encoding = TextEncoding.Detect(plain);
        if (encoding.CodePage != TextEncoding.Ansi.CodePage) return encoding;

        // DOS programs, and Windows programs on request, use the OEM code page. The files named in there tell which one it is.
        Encoding oem = TextEncoding.Oem;
        foreach (byte[] raw in Split(bytes, (byte)'\n').Where(l => l.AsSpan().ContainsAnyExceptInRange((byte)0, (byte)0x7F)))
        {
            string inOem = Parse(raw, oem.GetString(raw)).Name, inAnsi = Parse(raw, encoding.GetString(raw)).Name;
            if (inOem == inAnsi || inOem.Length == 0) continue;
            if (Exists(inAnsi)) return encoding;
            if (Exists(inOem)) return oem;
        }

        // Otherwise the letters do: OEM has them where ANSI has quotation marks and other signs that do not stand inside a word.
        int oemLetters = 0, ansiLetters = 0;
        for (int i = 1; i < bytes.Length - 1; i++)
        {
            if (!IsLetter(bytes[i - 1]) || !IsLetter(bytes[i + 1])) continue;
            if (bytes[i] is (>= 0x80 and <= 0x89) or 0x8B or 0x8D or 0x8F or 0x90 or (>= 0x93 and <= 0x95) or 0x98 or 0x9B or (>= 0xA0 and <= 0xA5)) oemLetters++;
            else if (bytes[i] >= 0xC0) ansiLetters++;
        }
        return oemLetters > 0 && oemLetters >= ansiLetters ? oem : encoding;

        static bool IsLetter(byte b) => b >= 0x80 || char.IsAsciiLetter((char)b);
        bool Exists(string name) => name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && NativeFind.Get(PathUtil.Combine(directory, name)) is not null;
    }
}
