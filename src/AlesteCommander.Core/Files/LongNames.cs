using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;

namespace AlesteCommander.Core.Files;

/// <summary>
/// Names that are too long. Windows counts characters, but Linux, and so every phone and most servers, counts the bytes of UTF-8: a Cyrillic letter has two of them, a Chinese one three.
/// </summary>
public static class LongNames
{
    /// <summary>So many characters or bytes are possible.</summary>
    public const int Most = 255;

    public static int Bytes(string name) => Encoding.UTF8.GetByteCount(name);

    /// <summary>For Linux.</summary>
    public static bool IsTooLong(string name) => Bytes(name) > Most;

    public static string ForDevice(string name) => $"The name is too long for a phone or camera: it has {Bytes(name)} bytes, and {Most} are possible. Letters that are not English take two bytes or more.";

    public static string ForWindows(string name) => $"The name is too long: it has {name.Length} characters, and {Most} are possible.";

    /// <summary>The first part of the name, with the same ending.</summary>
    /// <param name="number">From 2 on, it is added as in "name (2).ext".</param>
    public static string Shorten(string name, int number = 1)
    {
        string ending = EndingOf(name), end = (number > 1 ? $" ({number})" : "") + ending;
        int left = Most - Bytes(end);
        var kept = new StringBuilder();
        // Nothing is cut in the middle of what is one letter on the screen.
        for (TextElementEnumerator letters = StringInfo.GetTextElementEnumerator(name[..^ending.Length]); letters.MoveNext() && (left -= Bytes(letters.GetTextElement())) >= 0;) kept.Append(letters.GetTextElement());
        return (kept.ToString().TrimEnd(' ', '.') is { Length: > 0 } start ? start : "_") + end;
    }

    /// <summary>In "1. A long title. And more" the last dot begins no ending.</summary>
    internal static string EndingOf(string name) => Path.GetExtension(name) is { Length: > 1 and <= 10 } ending && !ending.Contains(' ') ? ending : "";

    /// <summary>What to say about an error. Windows only has "syntax is incorrect" for names that are too long, and servers have even less.</summary>
    /// <param name="path">What was to be made, or something else of the same name.</param>
    public static string Explain(Exception error, string path) =>
        Explain(error.Message, error is Win32Exception e ? e.NativeErrorCode : (error.HResult & 0xFFFF0000) == 0x80070000 ? error.HResult & 0xFFFF : 0, path);

    internal static string Explain(string message, int error, string path)
    {
        const int noFile = 2, noPath = 3, wrongParameter = 87, overflow = 111, wrongName = 123, wrongPath = 161, tooLong = 206;
        if (error is not (noFile or noPath or wrongParameter or overflow or wrongName or wrongPath or tooLong)) return message;
        string name = path.Split('\\').MaxBy(Bytes)!;
        return name.Length > Most ? ForWindows(name)
            : IsTooLong(name) && !message.Contains(MayBe) ? $"{message}\n\n{MayBe}: it has {Bytes(name)} bytes, and the drives of many servers and of Linux only allow {Most}. Letters that are not English take two bytes or more."
            : message;
    }

    private const string MayBe = "The name may be too long";
}
