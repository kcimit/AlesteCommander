using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;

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
            error ?? (names[i].Length > LongNames.Most ? "Name too long" : !PathUtil.IsValidName(names[i]) ? "Invalid name"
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
    /// Renames all valid rows and overwrites nothing. A name that another row still has must become free first. So a chain such as 1 → 2, 2 → 3 begins at its end, and when a file keeps its name,
    /// those that wait for it keep theirs. Only a circle, such as two files that change places, needs a temporary name. Returns the performed renames, newest first, for undoing.
    /// </summary>
    public static (List<(string From, string To)> Done, List<string> Errors) Execute(IEnumerable<RenameRow> rows) => Execute(rows, MoveItem);

    /// <param name="move">Gives one file or directory a new path. Tests give their own, which loses the connection.</param>
    internal static (List<(string From, string To)> Done, List<string> Errors) Execute(IEnumerable<RenameRow> rows, Action<string, string> move)
    {
        var done = new List<(string From, string To)>();
        var errors = new List<string>();
        // What lies in a directory comes before the directory itself, because its path is only good until then.
        var work = rows.Where(r => r.Changes && r.Error is null)
            .Select(r => (From: r.Item.FullPath, To: PathUtil.Combine(Path.GetDirectoryName(r.Item.FullPath)!, r.NewName)))
            .OrderByDescending(w => w.From.Count(c => c == '\\')).ToList();
        var holders = Enumerable.Range(0, work.Count).ToLookup(i => work[i].From, StringComparer.OrdinalIgnoreCase);
        var (seen, isRenamed) = (new bool[work.Count], new bool[work.Count]);

        for (int start = 0; start < work.Count; start++)
        {
            var chain = new List<int>();
            int next = start;
            for (; next >= 0 && !seen[next]; next = Holder(next))
            {
                seen[next] = true;
                chain.Add(next);
            }
            if (chain.IndexOf(next) is >= 0 and var circle)
            {
                ChangePlaces(chain[circle..]);
                chain.RemoveRange(circle, chain.Count - circle);
            }
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                var (from, to) = work[chain[i]];
                if (Holder(chain[i]) is >= 0 and var holder && !isRenamed[holder] && NativeFind.Get(to) is not null) errors.Add(Kept(from, to, to));
                else if (isRenamed[chain[i]] = Move(from, to, from, to)) done.Add((from, to));
            }
        }
        done.Reverse();
        return (done, errors);

        // The row whose file still has the new name of this one, or -1. Directories of Linux can hold "a" beside "A", so the same letters come first.
        int Holder(int row) => holders[work[row].To].Where(h => h != row).OrderByDescending(h => work[h].From == work[row].To).FirstOrDefault(-1);

        // Each of these wants the name of the next one, and the last one that of the first. Either all get their new names or all keep the old ones.
        void ChangePlaces(List<int> circle)
        {
            var (first, target) = work[circle[0]];
            string aside = PathUtil.Combine(Path.GetDirectoryName(first)!, $"~{Guid.NewGuid().ToString("N")[..12]}{LongNames.EndingOf(PathUtil.FileName(first))}");
            List<(string From, string To)> steps = [(first, aside), .. circle.Skip(1).Reverse().Select(i => work[i]), (aside, target)];
            for (int step = 0; step < steps.Count; step++)
            {
                var (from, to) = steps[step];
                string failed = from == aside ? first : from;
                if (Move(from, to, failed, to == aside ? target : to)) continue;
                errors.AddRange(circle.Select(i => work[i]).Where(w => w.From != failed).Select(w => Kept(w.From, w.To, failed)));
                // What cannot go back counts as renamed, so that the panels find it, and "Undo" as well.
                for (int back = step - 1; back >= 0; back--)
                    if (!Move(steps[back].To, steps[back].From, steps[back].To, steps[back].From)) done.Add(steps[back]);
                return;
            }
            foreach (int i in circle) isRenamed[i] = true;
            done.AddRange(circle.Select(i => work[i]));
        }

        bool Move(string from, string to, string shownFrom, string shownTo)
        {
            try
            {
                move(from, to);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{PathUtil.FileName(shownFrom)} → {PathUtil.FileName(shownTo)}: {LongNames.Explain(e, to)}");
                return false;
            }
        }

        static string Kept(string from, string to, string other) => $"{PathUtil.FileName(from)} → {PathUtil.FileName(to)}: Not renamed, because \"{PathUtil.FileName(other)}\" keeps its name.";
    }

    private static void MoveItem(string from, string to)
    {
        string source = PathUtil.Extended(from), target = PathUtil.Extended(to);
        if (Directory.Exists(source)) Directory.Move(source, target);
        else File.Move(source, target);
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

    /// <summary>The file as it is now, for a question about both. Throws when it cannot take the place of the other one.</summary>
    public static FileItem MayReplace(FileItem file, FileItem old)
    {
        string own = PathUtil.FileName(file.FullPath);
        // The other name is its own as well when that is the short one, such as LONGNA~1.TXT.
        if (file.IsDirectory || old.IsDirectory || old.Name.Equals(own, StringComparison.OrdinalIgnoreCase)) throw new IOException($"\"{PathUtil.FileName(old.FullPath)}\" already exists.");
        if (file.IsLink && TransferOperation.LeadsTo(file, old)) throw new IOException($"\"{own}\" is a link to the file that it would replace: {old.FullPath}");
        return NativeFind.Find(file.FullPath) ?? throw new FileNotFoundException("Not found: " + file.FullPath);
    }

    /// <summary>Gives one file or directory a new name in its directory.</summary>
    /// <param name="old">The file with that name, as it was when the user agreed to replace it. Null when there was none.</param>
    public static void Rename(FileItem item, string target, FileItem? old)
    {
        string from = PathUtil.Extended(item.FullPath), to = PathUtil.Extended(target);
        if (item.IsDirectory) { Directory.Move(from, to); return; }
        if (old is null || NativeFind.Find(target) is not { } now) { File.Move(from, to); return; }
        if ((now.Length, now.ModifiedUtcTicks, now.IsDirectory) != (old.Length, old.ModifiedUtcTicks, false)) throw new IOException($"It was changed meanwhile, so it was not replaced: {target}");
        TransferOperation.Unprotect(now);
        try { File.Move(from, to, overwrite: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (NativeFind.Get(target) is not null) File.SetAttributes(to, now.Attributes);
            // Windows does not tell which of the two is meant.
            throw new IOException($"{PathUtil.FileName(target)} could not be replaced. One of the two files may be in use, or you may not have the rights.\n\n{e.Message}", e);
        }
    }
}
