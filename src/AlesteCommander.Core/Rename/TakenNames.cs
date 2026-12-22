using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Rename;

/// <summary>The names in the directories of some files. They are read once, because asking for every new name takes seconds on a network drive.</summary>
public sealed class TakenNames
{
    private readonly Dictionary<string, HashSet<string>> _names = new(StringComparer.Ordinal);

    public static TakenNames Read(IEnumerable<FileItem> files, CancellationToken ct = default)
    {
        var result = new TakenNames();
        var roots = new Roots();
        foreach (string directory in files.Select(f => Path.GetDirectoryName(f.FullPath)).OfType<string>().Distinct())
        {
            ct.ThrowIfCancellationRequested();
            if (!roots.Answers(directory)) continue;
            try
            {
                var names = NativeFind.List(directory, ct).Select(i => i.Name).ToList();
                result._names[directory] = names.ToHashSet(CaseCounts(directory, names) ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            }
            // Renaming never overwrites, so it finds out itself what is in its way.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }

    public bool Contains(string path) => _names.TryGetValue(Path.GetDirectoryName(path) ?? "", out var names) && names.Contains(PathUtil.FileName(path));

    /// <summary>Directories of Linux can hold "readme" beside "README", and so can those of Windows that were set to it. One question tells.</summary>
    private static bool CaseCounts(string directory, List<string> names)
    {
        if (names.ToHashSet(StringComparer.OrdinalIgnoreCase).Count < names.Count) return true;
        if (names.Find(n => n.Any(char.IsAsciiLetter)) is not { } name) return false;
        string other = string.Concat(name.Select(c => char.IsAsciiLetter(c) ? (char)(c ^ 0x20) : c));
        return NativeFind.Stamp(PathUtil.Combine(directory, other)) is null;
    }
}
