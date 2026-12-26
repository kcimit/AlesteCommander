using System.IO;
using System.Runtime.InteropServices;
using AlesteCommander.Core.Archives;
using AlesteCommander.Core.Devices;

namespace AlesteCommander.Core.Files;

/// <summary>
/// Server: the shares of a computer, or a list of computers, drives or places. Nothing can be created or changed there.
/// Bin: the recycle bin. Programs: what can be uninstalled. Their entries are no files that commands in general may work with.
/// Device: a directory on a phone or camera, or its storages. Only few commands know how to get at these files.
/// </summary>
public enum LocationKind { Disk, Archive, Server, Results, Bin, Programs, Device }

/// <summary>Contents of one place a panel can show.</summary>
public sealed record Listing(string Path, LocationKind Kind, List<FileItem> Items)
{
    /// <summary>The archive file itself, when Kind is Archive.</summary>
    public string? ArchiveFile { get; init; }

    /// <summary>Directory inside the archive, "" for its root.</summary>
    public string InnerPath { get; init; } = "";

    public bool IsFlat { get; init; }

    /// <summary>
    /// True for what a search has found on a device, from different directories. Its kind stays Device, because the commands go by that. The path is that of the search.
    /// </summary>
    public bool IsFoundOnDevice { get; init; }

    public bool IsFound => Kind == LocationKind.Results || IsFoundOnDevice;

    /// <summary>Free bytes on a device. Drives are asked by the panel itself.</summary>
    public long? FreeSpace { get; init; }

    /// <summary>For how many milliseconds a device was busy with this, without the time that it was busy with something else before.</summary>
    public long? Took { get; init; }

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
        if (DeviceFiles.IsPath(directory)) return DeviceFiles.Measure(directory, ct);
        using var ahead = new ReadAhead(NativeFind.List, ct);
        return Measure(directory, ahead, null);
    }

    /// <param name="found">Told after every directory, how many files are in it and how large they are together.</param>
    internal static (long Bytes, int Files, int Directories) Measure(string directory, ReadAhead ahead, Action<int, long>? found)
    {
        long bytes = 0;
        int files = 0, directories = 0;
        var pending = new Stack<string>([directory]);
        while (pending.Count > 0)
        {
            List<FileItem> children;
            try { children = ahead.List(pending.Pop()); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            var (size, count) = (0L, 0);
            // The first one has to be on top, because that is the one that is read ahead.
            foreach (FileItem child in Enumerable.Reverse(children))
            {
                if (!child.IsDirectory) { size += child.Length; count++; continue; }
                directories++;
                if (!child.IsLink) pending.Push(child.FullPath);
            }
            (bytes, files) = (bytes + size, files + count);
            found?.Invoke(count, size);
        }
        return (bytes, files, directories);
    }

    /// <summary>The same for directories inside an archive, all in one go, by their paths in there. Only its table of contents is read.</summary>
    public static Dictionary<string, (long Bytes, int Files, int Directories)> MeasureInside(string archive, IEnumerable<string> directories, CancellationToken ct)
    {
        const long directory = -1;
        var sizes = new Dictionary<string, long>(); // of two entries with one name the last one counts, as in the list
        foreach (ArchiveEntry entry in ArchiveCatalog.Get(archive, ct))
        {
            ct.ThrowIfCancellationRequested();
            sizes[entry.Path] = entry.IsDirectory ? directory : entry.Size;
            // Many archives have no entries for their directories.
            for (int slash = entry.Path.LastIndexOf('\\'); slash > 0 && sizes.TryAdd(entry.Path[..slash], directory); slash = entry.Path.LastIndexOf('\\', slash - 1)) { }
        }
        var result = directories.Distinct().ToDictionary(d => d, _ => (Bytes: 0L, Files: 0, Directories: 0));
        foreach (var (path, size) in sizes)
        {
            ct.ThrowIfCancellationRequested();
            for (int slash = path.LastIndexOf('\\'); slash > 0; slash = path.LastIndexOf('\\', slash - 1))
                if (result.TryGetValue(path[..slash], out var sum))
                    result[path[..slash]] = size == directory ? sum with { Directories = sum.Directories + 1 } : sum with { Bytes = sum.Bytes + size, Files = sum.Files + 1 };
        }
        return result;
    }
}
