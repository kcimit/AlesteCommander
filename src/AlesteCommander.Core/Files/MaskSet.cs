using System.IO.Enumeration;

namespace AlesteCommander.Core.Files;

/// <summary>Double Commander style masks: "*.jpg;*.png|thumb*" (after the bar: exclusions).</summary>
public sealed class MaskSet
{
    private readonly string[] _include;
    private readonly string[] _exclude;

    public static readonly MaskSet All = new(["*"], []);

    private MaskSet(string[] include, string[] exclude)
    {
        _include = include;
        _exclude = exclude;
    }

    public bool MatchesEverything => _exclude.Length == 0 && _include.Contains("*");

    /// <param name="partial">Wrap masks without wildcards in asterisks, so "foto" finds "my foto.jpg".</param>
    public static MaskSet Parse(string? text, bool partial = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return All;
        int bar = text.IndexOf('|');
        string[] include = Split(bar < 0 ? text : text[..bar], partial);
        string[] exclude = bar < 0 ? [] : Split(text[(bar + 1)..], partial);
        return new MaskSet(include.Length == 0 ? ["*"] : include, exclude);
    }

    private static string[] Split(string text, bool partial) =>
        text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(mask => mask == "*.*" ? "*"
                : partial && mask.AsSpan().IndexOfAny('*', '?') < 0 ? $"*{mask}*"
                : mask)
            .ToArray();

    public bool Matches(string name)
    {
        foreach (string mask in _exclude)
            if (MatchesOne(mask, name)) return false;
        foreach (string mask in _include)
            if (MatchesOne(mask, name)) return true;
        return false;
    }

    private static bool MatchesOne(string mask, string name)
    {
        if (mask == "*") return true;
        // "*." means files without an extension.
        if (mask == "*.") return !name.Contains('.');
        return FileSystemName.MatchesSimpleExpression(mask, name, ignoreCase: true);
    }
}
