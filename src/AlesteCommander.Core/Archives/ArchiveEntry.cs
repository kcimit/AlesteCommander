using System.Collections.Concurrent;
using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Archives;

/// <param name="Path">Relative path with backslashes and no trailing separator.</param>
/// <param name="LinkTarget">For a link, which has no data of its own: the path of the entry it leads to, or any other text when that lies outside.</param>
public sealed record ArchiveEntry(string Path, bool IsDirectory, long Size, DateTime ModifiedUtc, bool IsEncrypted = false, string? LinkTarget = null);

public static class ArchivePath
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "zip", "zipx", "jar", "7z", "rar", "tar", "gz", "tgz", "bz2", "tbz", "tbz2", "xz", "txz", "zst", "tzst",
        "lzma", "tlz", "iso", "cab", "lzh", "lha", "cpio", "xar", "rpm", "deb", "ar", "nupkg", "cbz", "cbr",
    };

    public static bool IsArchive(string fileName)
    {
        int dot = fileName.LastIndexOf('.');
        return dot > 0 && Extensions.Contains(fileName[(dot + 1)..]);
    }

    /// <summary>Only plain zip files can be changed in place.</summary>
    public static bool IsWritable(string archive) =>
        System.IO.Path.GetExtension(archive).ToLowerInvariant() is ".zip" or ".jar" or ".cbz" or ".nupkg";

    /// <summary>True for the entry itself and everything below it. Archives from other systems can hold "Makefile" and "makefile", so the case counts.</summary>
    public static bool IsInside(string entryPath, string selected) =>
        entryPath.StartsWith(selected, StringComparison.Ordinal) && (entryPath.Length == selected.Length || entryPath[selected.Length] == '\\');

    /// <summary>Splits c:\a\b.zip\docs\x into the archive file and the path inside it.</summary>
    public static bool TrySplit(string path, out string archive, out string inner)
    {
        archive = inner = "";
        if (Directory.Exists(PathUtil.Extended(path))) return false;
        string current = path.TrimEnd('\\');
        while (current.Length > 3)
        {
            if (File.Exists(PathUtil.Extended(current)))
            {
                archive = current;
                inner = path.Length > current.Length ? path[(current.Length + 1)..].TrimEnd('\\') : "";
                return true;
            }
            if (Directory.Exists(PathUtil.Extended(current))) return false;
            int slash = current.LastIndexOf('\\');
            if (slash < 0) return false;
            current = current[..slash];
        }
        return false;
    }
}

/// <summary>Keeps the tables of contents of recently opened archives, so moving around inside them is instant.</summary>
public static class ArchiveCatalog
{
    private sealed record Cached(long Length, long Ticks, IReadOnlyList<ArchiveEntry> Entries);
    private static readonly ConcurrentDictionary<string, Cached> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ArchiveEntry> Get(string archive, CancellationToken ct = default)
    {
        FileItem file = NativeFind.Get(archive) ?? throw new FileNotFoundException("Archive not found", archive);
        if (Cache.TryGetValue(archive, out Cached? cached) && cached.Length == file.Length && cached.Ticks == file.ModifiedUtcTicks)
            return cached.Entries;
        var entries = LibArchive.List(archive, ct);
        if (Cache.Count > 16) Cache.Clear();
        Cache[archive] = new Cached(file.Length, file.ModifiedUtcTicks, entries);
        return entries;
    }
}
