using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Rename;

public enum CaseStyle { Unchanged, Upper, Lower, FirstUpper, EachWordUpper }

public sealed record RenamePreset
{
    public string Name { get; init; } = "";
    public string NameMask { get; init; } = "[N]";
    public string ExtensionMask { get; init; } = "[E]";
    public string Find { get; init; } = "";
    public string Replace { get; init; } = "";
    public bool Regex { get; init; }
    public bool CaseSensitive { get; init; }
    public bool OnlyFirst { get; init; }
    public CaseStyle NameCase { get; init; }
    public CaseStyle ExtensionCase { get; init; }
    public int CounterStart { get; init; } = 1;
    public int CounterStep { get; init; } = 1;
    public int CounterWidth { get; init; } = 1;
}

public sealed record RenameRow(FileItem Item, string NewName, string? Error)
{
    /// <summary>In search results and in the flat view the name of an item is a path. Only its last part is renamed.</summary>
    public string OldName => PathUtil.FileName(Item.FullPath);
    public bool Changes => NewName != OldName;
}

/// <summary>Multi-rename with the placeholders of Double Commander: [N], [N2:5], [E], [C], [P], [YYYY], [MM], [DD], [hh], [nn], [ss], [G].</summary>
public static partial class RenameEngine
{
    [GeneratedRegex(@"\[([^\[\]]+)\]")]
    private static partial Regex Placeholder();

    /// <summary>What Validate says about a name that something else has already.</summary>
    public const string Exists = "Already exists";

    public static List<RenameRow> Preview(IReadOnlyList<FileItem> items, RenamePreset preset, Func<string, bool>? exists = null)
    {
        Regex? find = null;
        string? patternError = null;
        if (preset.Find.Length > 0)
        {
            try
            {
                find = new Regex(preset.Regex ? preset.Find : Regex.Escape(preset.Find),
                    RegexOptions.CultureInvariant | (preset.CaseSensitive ? 0 : RegexOptions.IgnoreCase), TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException e) { patternError = e.Message; }
        }

        var names = new string[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            int counter = preset.CounterStart + i * preset.CounterStep;
            FileItem item = Plain(items[i]);
            string stem = Expand(preset.NameMask, item, counter, preset.CounterWidth);
            string extension = item.IsDirectory ? "" : Expand(preset.ExtensionMask, item, counter, preset.CounterWidth);
            string name = extension.Length > 0 ? $"{stem}.{extension}" : stem;
            if (find is not null)
            {
                string replacement = preset.Regex ? preset.Replace : preset.Replace.Replace("$", "$$");
                try { name = preset.OnlyFirst ? find.Replace(name, replacement, 1) : find.Replace(name, replacement); }
                catch (RegexMatchTimeoutException) { (find, patternError) = (null, "The pattern takes too long"); }
            }
            if (preset.NameCase != CaseStyle.Unchanged || preset.ExtensionCase != CaseStyle.Unchanged)
            {
                int dot = items[i].IsDirectory ? -1 : name.LastIndexOf('.');
                string head = dot > 0 ? name[..dot] : name, tail = dot > 0 ? name[(dot + 1)..] : "";
                name = Apply(head, preset.NameCase) + (tail.Length > 0 ? "." + Apply(tail, preset.ExtensionCase) : "");
            }
            names[i] = name;
        }
        return Validate(items, names, patternError, exists);
    }

    /// <summary>The same item under its file name alone, for lists that name their items by path.</summary>
    internal static FileItem Plain(FileItem item) => PathUtil.FileName(item.FullPath) == item.Name ? item : At(item, item.FullPath);

    private static FileItem At(FileItem item, string path) => new()
    {
        Name = PathUtil.FileName(path), FullPath = path, Length = item.Length, ModifiedUtcTicks = item.ModifiedUtcTicks, Attributes = item.Attributes, ReparseTag = item.ReparseTag,
    };

    /// <summary>Checks a list of new names, however it was made.</summary>
    /// <param name="exists">Tells whether there is something at a path. Without it the disk is asked for every new name.</param>
    public static List<RenameRow> Validate(IReadOnlyList<FileItem> items, IReadOnlyList<string> names, string? error = null, Func<string, bool>? exists = null)
    {
        exists ??= path => NativeFind.Get(path) is not null;
        static string Directory(FileItem item) => Path.GetDirectoryName(item.FullPath) ?? "";
        var targets = items.Select((item, i) => PathUtil.Combine(Directory(item), names[i])).ToList();
        var duplicates = targets.GroupBy(t => t, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sources = items.Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return items.Select((item, i) => new RenameRow(item, names[i],
            error ?? (!PathUtil.IsValidName(names[i]) ? "Invalid name"
                : duplicates.Contains(targets[i]) ? "Duplicate name"
                : names[i] != PathUtil.FileName(item.FullPath) && !sources.Contains(targets[i]) && exists(targets[i]) ? Exists
                : null))).ToList();
    }

    private static string Apply(string text, CaseStyle style)
    {
        CultureInfo culture = CultureInfo.CurrentCulture;
        return style switch
        {
            CaseStyle.Upper => text.ToUpper(culture),
            CaseStyle.Lower => text.ToLower(culture),
            CaseStyle.FirstUpper when text.Length > 0 => char.ToUpper(text[0], culture) + text[1..].ToLower(culture),
            CaseStyle.EachWordUpper => culture.TextInfo.ToTitleCase(text.ToLower(culture)),
            _ => text,
        };
    }

    private static string Expand(string mask, FileItem item, int counter, int width) => Placeholder().Replace(mask, match =>
    {
        string key = match.Groups[1].Value;
        DateTime time = item.Modified;
        string? date = key switch
        {
            "Y" => time.ToString("yy"), "YYYY" => time.ToString("yyyy"),
            "M" => time.Month.ToString(), "MM" => time.ToString("MM"), "MMM" => time.ToString("MMM"),
            "D" => time.Day.ToString(), "DD" => time.ToString("dd"), "DDD" => time.ToString("ddd"),
            "h" => time.Hour.ToString(), "hh" => time.ToString("HH"),
            "n" => time.Minute.ToString(), "nn" => time.ToString("mm"),
            "s" => time.Second.ToString(), "ss" => time.ToString("ss"),
            "G" => Guid.NewGuid().ToString(),
            "A" => item.FullPath.Replace(":", "").Replace('\\', '_'),
            _ => null,
        };
        if (date is not null) return date;
        string range = key[1..];
        return key[0] switch
        {
            'N' => Slice(item.BaseName, range) ?? match.Value,
            'E' => Slice(item.Extension, range) ?? match.Value,
            'P' => Slice(PathUtil.FileName(Path.GetDirectoryName(item.FullPath) ?? ""), range) ?? match.Value,
            'C' when range.Length == 0 => counter.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0'),
            _ => match.Value,
        };
    });

    /// <summary>"": everything, "3": one character, "2:5": a range, "2:": to the end. Negative positions count from the end.</summary>
    private static string? Slice(string text, string range)
    {
        if (range.Length == 0) return text;
        string[] parts = range.Split(':');
        if (parts.Length > 2 || !int.TryParse(parts[0], out int from)) return null;
        int to = from;
        if (parts.Length == 2)
        {
            if (parts[1].Length == 0) to = text.Length;
            else if (!int.TryParse(parts[1], out to)) return null;
        }
        if (from < 0) from = text.Length + from + 1;
        if (to < 0) to = text.Length + to + 1;
        from = Math.Max(1, from);
        to = Math.Min(text.Length, to);
        return to < from ? "" : text[(from - 1)..to];
    }

    /// <summary>
    /// Renames all valid rows. Names that are still taken by another row are reached through temporary ones,
    /// so swapping a.txt and b.txt works. Returns the performed renames, newest first, for undoing.
    /// </summary>
    public static (List<(string From, string To)> Done, List<string> Errors) Execute(IEnumerable<RenameRow> rows)
    {
        var done = new List<(string, string)>();
        var errors = new List<string>();
        var work = rows.Where(r => r.Changes && r.Error is null)
            .Select(r => (From: r.Item.FullPath, To: PathUtil.Combine(Path.GetDirectoryName(r.Item.FullPath)!, r.NewName))).ToList();
        var taken = work.Select(w => w.From).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var second = new List<(string Temporary, string From, string To)>();

        foreach (var (from, to) in work)
        {
            bool blocked = taken.Contains(to) && !from.Equals(to, StringComparison.OrdinalIgnoreCase);
            string target = blocked ? $"{from}.~{Guid.NewGuid():N}" : to;
            if (!Move(from, target, errors)) continue;
            if (blocked) second.Add((target, from, to));
            else done.Insert(0, (from, to));
        }
        foreach (var (temporary, from, to) in second)
        {
            if (Move(temporary, to, errors)) done.Insert(0, (from, to));
            else Move(temporary, from, errors);
        }
        return (done, errors);
    }

    /// <summary>Gives renamed files their old names back. Those that keep their new ones, for whatever reason, are in Left and can be tried again.</summary>
    public static (List<(string From, string To)> Done, List<string> Errors, List<(string From, string To)> Left) Undo(IReadOnlyList<(string From, string To)> renamed)
    {
        var roots = new Roots();
        var rows = new List<RenameRow>();
        var errors = new List<string>();
        foreach (var (from, to) in renamed)
        {
            if (roots.Answers(to) && NativeFind.Get(to) is { } item) rows.Add(new RenameRow(item, PathUtil.FileName(from), null));
            else errors.Add($"{PathUtil.FileName(to)} → {PathUtil.FileName(from)}: The file was not found.");
        }
        var (done, problems) = Execute(rows);
        var back = done.Select(d => d.From).ToHashSet(StringComparer.Ordinal);
        return (done, [.. errors, .. problems], renamed.Where(r => !back.Contains(r.To)).ToList());
    }

    /// <summary>
    /// The files as they are after renaming. Those that are gone are left out, but not when their whole drive or share does not answer:
    /// it may only be away for a moment.
    /// </summary>
    public static List<FileItem> ReadAgain(IReadOnlyList<FileItem> items, IReadOnlyList<(string From, string To)> renamed)
    {
        var roots = new Roots();
        var paths = Paths(renamed, items.Select(i => i.FullPath));
        return items.Select(i => Moved(i.FullPath, paths) is var path && roots.Answers(path) ? NativeFind.Get(path) : At(i, path)).OfType<FileItem>().ToList();
    }

    /// <summary>
    /// New paths by the old ones, for <see cref="Moved"/>. Upper and lower case do not count, unless there are paths that differ in nothing else, as in directories of Linux.
    /// </summary>
    /// <param name="files">The paths that will be looked up.</param>
    public static IReadOnlyDictionary<string, string> Paths(IReadOnlyList<(string From, string To)> renamed, IEnumerable<string> files)
    {
        static bool OnlyCase(IEnumerable<string> paths)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return !paths.Distinct().All(seen.Add);
        }
        var result = new Dictionary<string, string>(OnlyCase(renamed.Select(r => r.From)) || OnlyCase(files) ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var (from, to) in renamed) result.TryAdd(from, to);
        return result;
    }

    /// <summary>Where a file is after others were renamed: it moves along with the directories around it.</summary>
    /// <param name="renamed">New paths by the old ones. Only the last part of each has changed.</param>
    public static string Moved(string path, IReadOnlyDictionary<string, string> renamed)
    {
        string? parent = Path.GetDirectoryName(path);
        if (parent is null) return path;
        string there = Moved(parent, renamed), name = PathUtil.FileName(renamed.GetValueOrDefault(path, path));
        return there == parent && name == PathUtil.FileName(path) ? path : PathUtil.Combine(there, name);
    }

    private static bool Move(string from, string to, List<string> errors)
    {
        try
        {
            string source = PathUtil.Extended(from), target = PathUtil.Extended(to);
            if (Directory.Exists(source)) Directory.Move(source, target);
            else File.Move(source, target);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{PathUtil.FileName(from)} → {PathUtil.FileName(to)}: {e.Message}");
            return false;
        }
    }
}
