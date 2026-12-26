using System.IO;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Sync;

namespace AlesteCommander.Core.Search;

public enum MatchMode { Loose, Exact, ExactBase, Size, Content }

/// <summary>
/// Finds the files that have a counterpart among others. Follows CompareNames.exe, a helper program for Double Commander,
/// as of September 2025, with two differences: content is really compared, and a name that is only an extension (.gitignore)
/// does not match everything.
/// </summary>
public static class FileMatcher
{
    /// <summary>The part of a name that copies and numbered versions have in common: up to the last _ or else -, or else the first dot.</summary>
    internal static string CommonPart(string name)
    {
        int end = name.LastIndexOf('_');
        if (end <= 0) end = name.LastIndexOf('-');
        if (end <= 0) end = name.IndexOf('.');
        return end <= 0 ? name : name[..end];
    }

    /// <summary>Directories are compared by name in every mode.</summary>
    public static List<FileItem> Find(IReadOnlyList<FileItem> sources, IReadOnlyList<FileItem> candidates, MatchMode mode, CancellationToken ct)
    {
        var directories = sources.Where(s => s.IsDirectory).Select(s => s.Name.ToLowerInvariant()).ToArray();
        var files = sources.Where(s => !s.IsDirectory).ToList();
        Func<FileItem, bool> isMatch = mode switch
        {
            MatchMode.Exact => Exact(files, f => f.Name),
            MatchMode.ExactBase => Exact(files, f => f.BaseName),
            MatchMode.Size => Size(files),
            MatchMode.Content => Content(files, ct),
            _ => Loose(files),
        };
        var result = new List<FileItem>();
        foreach (FileItem candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (candidate.IsDirectory ? Contains(directories, candidate.Name.ToLowerInvariant()) : isMatch(candidate)) result.Add(candidate);
        }
        return result;
    }

    private static bool Contains(string[] texts, string part)
    {
        foreach (string text in texts)
            if (text.Contains(part, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>The name without any of its extensions: "a.tar.gz" is "a".</summary>
    private static string Bare(string name) => name.IndexOf('.') is >= 0 and var dot ? name[..dot] : name;

    /// <summary>
    /// Only whole names ignore the case. The common part is always lower case and is looked for in names as they are written, so
    /// that "IMG_1.jpg" does not match every other "IMG_" picture of a camera.
    /// </summary>
    private static Func<FileItem, bool> Loose(List<FileItem> files)
    {
        string[] names = files.Select(f => f.Name.ToLowerInvariant()).ToArray();
        string[] bare = files.Select(f => Bare(f.Name)).ToArray();
        string[] common = names.Select(CommonPart).ToArray();
        return candidate =>
        {
            string lower = candidate.Name.ToLowerInvariant(), name = Bare(candidate.Name);
            return Contains(names, lower) || (name.Length > 0 && (Contains(bare, name) || Contains(common, name))) || Contains(bare, CommonPart(lower));
        };
    }

    private static Func<FileItem, bool> Exact(List<FileItem> files, Func<FileItem, string> name)
    {
        var names = files.Select(name).ToHashSet(StringComparer.Ordinal);
        return candidate => names.Contains(name(candidate));
    }

    private static Func<FileItem, bool> Size(List<FileItem> files)
    {
        var sizes = files.Select(f => f.Length).ToHashSet();
        return candidate => sizes.Contains(candidate.Length);
    }

    private static Func<FileItem, bool> Content(List<FileItem> files, CancellationToken ct)
    {
        ILookup<long, FileItem> bySize = files.ToLookup(f => f.Length);
        return candidate => bySize[candidate.Length].Any(file =>
        {
            try { return DirectoryComparer.SameContent(file, candidate, ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } // a file that cannot be read is no match
        });
    }
}
