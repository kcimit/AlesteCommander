using System.IO;
using System.Text;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Operations;

/// <summary>One source and the exact path it should end up at.</summary>
public sealed record TransferItem(string Source, string Target);

public static class TargetPath
{
    /// <summary>
    /// Interprets the text of the copy dialog. A directory (existing, or ending in a backslash) receives the items,
    /// a mask such as *.bak renames them, and any other text is the new name of a single item.
    /// </summary>
    /// <param name="isDirectory">Tells whether a directory exists, where Windows does not know that.</param>
    public static List<TransferItem> Resolve(IReadOnlyList<string> sources, string target, string baseDirectory, Func<string, bool>? isDirectory = null)
    {
        isDirectory ??= path => Directory.Exists(PathUtil.Extended(path));
        target = Environment.ExpandEnvironmentVariables(target.Trim().Trim('"')).Replace('/', '\\');
        if (target.Length == 0) throw new ArgumentException("Enter a target path.");
        string last = target[(target.LastIndexOf('\\') + 1)..];
        string? mask = null;
        string directory = PathUtil.Full(target, baseDirectory);
        if (last.AsSpan().IndexOfAny('*', '?') >= 0)
        {
            directory = PathUtil.Parent(directory)!;
            mask = last is "*.*" or "*" ? null : last;
        }
        else if (last.Length > 0 && sources.Count == 1 && !isDirectory(directory))
        {
            // A new name is typed, so it may not end in what Windows cannot handle.
            return [new TransferItem(sources[0], directory.TrimEnd('.', ' '))];
        }
        return sources
            .Select(s => new TransferItem(s, PathUtil.Combine(directory, mask is null ? PathUtil.FileName(s) : ApplyMask(PathUtil.FileName(s), mask))))
            .ToList();
    }

    /// <summary>Name and extension are masked separately: "photo.jpg" with "*_old.*" gives "photo_old.jpg".</summary>
    public static string ApplyMask(string name, string mask)
    {
        int nameDot = name.LastIndexOf('.'), maskDot = mask.LastIndexOf('.');
        if (maskDot < 0) return Fill(name, mask);
        string stem = nameDot > 0 ? name[..nameDot] : name;
        string extension = nameDot > 0 ? name[(nameDot + 1)..] : "";
        string newExtension = Fill(extension, mask[(maskDot + 1)..]);
        string newStem = Fill(stem, mask[..maskDot]);
        return newExtension.Length == 0 ? newStem : $"{newStem}.{newExtension}";
    }

    private static string Fill(string text, string mask)
    {
        var result = new StringBuilder();
        int position = 0;
        foreach (char c in mask)
        {
            if (c == '*')
            {
                if (position < text.Length) result.Append(text, position, text.Length - position);
                position = text.Length;
            }
            else if (c == '?')
            {
                if (position < text.Length) result.Append(text[position++]);
            }
            else
            {
                result.Append(c);
                position++;
            }
        }
        return result.ToString();
    }
}
