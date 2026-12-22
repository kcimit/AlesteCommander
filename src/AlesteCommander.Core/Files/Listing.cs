using System.IO;
using System.Runtime.InteropServices;
using AlesteCommander.Core.Archives;

namespace AlesteCommander.Core.Files;

/// <summary>
/// Server: the shares of a computer, or a list of computers, drives or places. Nothing can be created or changed there.
/// Bin: the recycle bin. Programs: what can be uninstalled. Their entries are no files that commands in general may work with.
/// </summary>
public enum LocationKind { Disk, Archive, Server, Results, Bin, Programs }

/// <summary>Contents of one place a panel can show.</summary>
public sealed record Listing(string Path, LocationKind Kind, List<FileItem> Items)
{
    /// <summary>The archive file itself, when Kind is Archive.</summary>
    public string? ArchiveFile { get; init; }

    /// <summary>Directory inside the archive, "" for its root.</summary>
    public string InnerPath { get; init; } = "";

    public bool IsFlat { get; init; }

    /// <summary>The directories that a flat listing is limited to, or null for all.</summary>
    public IReadOnlyList<string>? FlatRoots { get; init; }
}

public static partial class ListingService
{
    /// <summary>Lists a directory, an archive path such as c:\a.zip\docs, the shares of \\server, or one of the places behind \\.</summary>
    public static Listing List(string path, CancellationToken ct = default)
    {
        path = PathUtil.Normalize(path);
        if (Places.List(path, ct) is { } place) return place;
        if (PathUtil.IsServer(path)) return ListServer(path);
        if (ArchivePath.TrySplit(path, out string archive, out string inner)) return ListArchive(archive, inner, ct);

        var items = NativeFind.List(path, ct);
        NetworkPlaces.Remember([path]);
        if (PathUtil.Parent(path) is { } parent)
        {
            var self = NativeFind.Get(path);
            items.Add(FileItem.Parent(parent, self?.ModifiedUtcTicks ?? 0, self?.Attributes ?? 0));
        }
        return new Listing(path, LocationKind.Disk, items);
    }

    /// <summary>All files below the directories, named by their relative path. Links are not followed.</summary>
    public static Listing ListFlat(string path, IReadOnlyList<string>? roots, Action<int>? progress, CancellationToken ct)
    {
        path = PathUtil.Normalize(path);
        var items = new List<FileItem>();
        string prefix = PathUtil.WithSlash(path);
        var pending = new Stack<string>(roots is { Count: > 0 } ? roots.Reverse() : [path]);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            List<FileItem> children;
            try { children = NativeFind.List(pending.Pop(), ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (FileItem child in children)
            {
                if (child.IsDirectory)
                {
                    if (!child.IsLink) pending.Push(child.FullPath);
                    continue;
                }
                items.Add(new FileItem
                {
                    Name = child.FullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? child.FullPath[prefix.Length..] : child.FullPath,
                    FullPath = child.FullPath,
                    Length = child.Length,
                    ModifiedUtcTicks = child.ModifiedUtcTicks,
                    Attributes = child.Attributes,
                    ReparseTag = child.ReparseTag,
                });
            }
            progress?.Invoke(items.Count);
        }
        items.Add(FileItem.Parent(path, 0, 0));
        return new Listing(path, LocationKind.Disk, items) { IsFlat = true, FlatRoots = roots };
    }

    /// <summary>A directory as it is written in the archive. A typed path may differ from that in upper and lower case.</summary>
    internal static string InnerDirectory(IReadOnlyList<ArchiveEntry> entries, string inner)
    {
        string? similar = null;
        foreach (ArchiveEntry entry in entries)
        {
            string path = entry.Path;
            if (path.Length > inner.Length ? path[inner.Length] != '\\' : path.Length < inner.Length || !entry.IsDirectory) continue;
            if (path.StartsWith(inner, StringComparison.Ordinal)) return inner;
            if (similar is null && path.StartsWith(inner, StringComparison.OrdinalIgnoreCase)) similar = path[..inner.Length];
        }
        // Not there yet, but a directory above it may be.
        int slash = inner.LastIndexOf('\\');
        return similar ?? (slash < 0 ? inner : InnerDirectory(entries, inner[..slash]) + inner[slash..]);
    }

    private static Listing ListArchive(string archive, string inner, CancellationToken ct)
    {
        IReadOnlyList<ArchiveEntry> entries = ArchiveCatalog.Get(archive, ct);
        inner = InnerDirectory(entries, inner);
        var items = new Dictionary<string, FileItem>(); // "Makefile" and "makefile" are two files in an archive from another system
        string prefix = inner.Length == 0 ? "" : inner + "\\";
        string full = PathUtil.WithSlash(inner.Length == 0 ? archive : PathUtil.Combine(archive, inner));
        bool found = inner.Length == 0;
        foreach (ArchiveEntry entry in entries)
        {
            if (!entry.Path.StartsWith(prefix, StringComparison.Ordinal))
            {
                found |= entry.IsDirectory && entry.Path == inner;
                continue;
            }
            found = true;
            string rest = entry.Path[prefix.Length..];
            if (rest.Length == 0) continue;
            int slash = rest.IndexOf('\\');
            // Many archives have no entries for their directories, so they are derived from the files.
            string name = slash < 0 ? rest : rest[..slash];
            bool directory = slash >= 0 || entry.IsDirectory;
            if (slash >= 0 && items.ContainsKey(name)) continue;
            items[name] = new FileItem
            {
                Name = name,
                FullPath = full + name,
                InnerPath = prefix + name,
                Length = directory ? 0 : entry.Size,
                ModifiedUtcTicks = entry.ModifiedUtc.Ticks,
                Attributes = directory ? FileAttributes.Directory : FileAttributes.Normal,
            };
        }
        if (!found) throw new DirectoryNotFoundException($"Not found in the archive: {inner}");

        var list = items.Values.ToList();
        string parent = inner.Length == 0
            ? PathUtil.Parent(archive)!
            : inner.Contains('\\') ? PathUtil.Combine(archive, inner[..inner.LastIndexOf('\\')]) : archive;
        list.Add(FileItem.Parent(parent, NativeFind.Get(archive)?.ModifiedUtcTicks ?? 0, 0));
        return new Listing(full.TrimEnd('\\'), LocationKind.Archive, list) { ArchiveFile = archive, InnerPath = inner };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShareInfo
    {
        public nint Name;
        public uint Type;
        public nint Remark;
    }

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetShareEnum(string server, int level, out nint buffer, int maxLength, out int read, out int total, ref int resume);

    [LibraryImport("netapi32.dll")]
    private static partial int NetApiBufferFree(nint buffer);

    private static Listing ListServer(string server)
    {
        int resume = 0;
        int error = NetShareEnum(server, 1, out nint buffer, -1, out int read, out _, ref resume);
        if (error != 0) throw NativeFind.IoError(error, server);
        var items = new List<FileItem>();
        try
        {
            int size = Marshal.SizeOf<ShareInfo>();
            for (int i = 0; i < read; i++)
            {
                var share = Marshal.PtrToStructure<ShareInfo>(buffer + i * size);
                if ((share.Type & 0xFF) != 0) continue; // printers, devices, IPC$
                string name = Marshal.PtrToStringUni(share.Name)!;
                items.Add(new FileItem
                {
                    Name = name,
                    FullPath = PathUtil.Combine(server, name),
                    Attributes = FileAttributes.Directory | (name.EndsWith('$') ? FileAttributes.Hidden : 0),
                });
            }
        }
        finally
        {
            NetApiBufferFree(buffer);
        }
        NetworkPlaces.Remember([server]);
        items.Add(FileItem.Parent(Places.Network, 0, 0));
        return new Listing(server, LocationKind.Server, items);
    }

    /// <summary>Total size and counts of a directory tree. Links are not followed.</summary>
    public static (long Bytes, int Files, int Directories) Measure(string directory, CancellationToken ct)
    {
        long bytes = 0;
        int files = 0, directories = 0;
        var pending = new Stack<string>([directory]);
        while (pending.Count > 0)
        {
            List<FileItem> children;
            try { children = NativeFind.List(pending.Pop(), ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (FileItem child in children)
            {
                if (!child.IsDirectory) { bytes += child.Length; files++; continue; }
                directories++;
                if (!child.IsLink) pending.Push(child.FullPath);
            }
        }
        return (bytes, files, directories);
    }
}
