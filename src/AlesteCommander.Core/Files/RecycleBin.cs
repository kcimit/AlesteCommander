using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AlesteCommander.Core.Files;

/// <summary>
/// What was deleted, read from the directories in which Windows keeps it. There, "$R1A2B3C.txt" is the file and "$I1A2B3C.txt" tells its old path.
/// The shell would know the same, but takes long for a full bin.
/// </summary>
public static class RecycleBin
{
    private const string Stored = "$R", Info = "$I";

    /// <summary>For tests, which must not touch the real bin.</summary>
    internal static Func<IEnumerable<string>> Folders { get; set; } = OfAllDrives;

    private static IEnumerable<string> OfAllDrives()
    {
        using var user = WindowsIdentity.GetCurrent();
        foreach (DriveInfo drive in DriveInfo.GetDrives())
            if (drive.DriveType == DriveType.Fixed) yield return $@"{drive.Name}$Recycle.Bin\{user.User}";
    }

    /// <summary>The name of an item is its old path, its date that of the deletion. FullPath is where it is now.</summary>
    internal static Listing List(CancellationToken ct) => Places.Page(Places.RecycleBin, LocationKind.Bin, Folders().SelectMany(f => Read(f, ct)));

    internal static List<FileItem> Read(string folder, CancellationToken ct)
    {
        List<FileItem> all;
        try { all = NativeFind.List(folder, ct); }
        // Nothing was deleted on this drive yet, or it is locked.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        var stored = all.Where(i => i.Name.StartsWith(Stored, StringComparison.OrdinalIgnoreCase)).ToDictionary(i => i.Name[Stored.Length..], StringComparer.OrdinalIgnoreCase);
        var leadsHere = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        // Files without the other half are leftovers, which Windows does not show either.
        return [.. all.Where(i => i.Name.StartsWith(Info, StringComparison.OrdinalIgnoreCase) && stored.ContainsKey(i.Name[Info.Length..]))
            .AsParallel().WithCancellation(ct).Select(i => Item(i, stored[i.Name[Info.Length..]], path => OnDrive(folder[0], path, leadsHere))).OfType<FileItem>()];
    }

    /// <summary>
    /// An external drive may have had another letter when the file was deleted, and that letter may belong to another drive now. What lies in the bin
    /// of a drive goes back to this drive. Only a path that still leads there under its old letter stays as it is, such as one through a directory
    /// in which the drive is mounted.
    /// </summary>
    internal static string OnDrive(char drive, string path, ConcurrentDictionary<string, bool> leadsHere)
    {
        if (char.ToUpperInvariant(path[0]) == char.ToUpperInvariant(drive)) return path;
        return leadsHere.GetOrAdd(Path.GetDirectoryName(path) ?? path, LeadsHere) ? path : drive + path[1..];

        bool LeadsHere(string directory)
        {
            if (PathUtil.IsRemote(directory)) return false; // that computer may be switched off, and its files have no bin
            for (string? d = directory; d is not null; d = PathUtil.Parent(d))
                if (NativeFind.FinalPath(d) is { } final) return final.Length > 1 && final[1] == ':' && char.ToUpperInvariant(final[0]) == char.ToUpperInvariant(drive);
            return false;
        }
    }

    private static FileItem? Item(FileItem info, FileItem stored, Func<string, string> onDrive)
    {
        byte[] data;
        try { data = File.ReadAllBytes(PathUtil.Extended(info.FullPath)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        if (Parse(data) is not var (size, deleted, path)) return null;
        return new FileItem
        {
            Name = onDrive(path), FullPath = stored.FullPath, Length = size, ModifiedUtcTicks = deleted, ReparseTag = stored.ReparseTag,
            Attributes = stored.Attributes & ~(FileAttributes.Hidden | FileAttributes.System), // everything in the bin is to be seen
            CalculatedSize = stored.IsDirectory ? size : FileItem.SizeUnknown,
        };
    }

    /// <summary>Version 1 has room for 260 characters, version 2 (since Windows 10) tells the length of the path.</summary>
    internal static (long Size, long DeletedUtcTicks, string Path)? Parse(ReadOnlySpan<byte> data)
    {
        const int header = 24;
        if (data.Length < header + 4) return null;
        long version = BinaryPrimitives.ReadInt64LittleEndian(data);
        if (version is not (1 or 2)) return null;
        ReadOnlySpan<char> path = MemoryMarshal.Cast<byte, char>(data[(version == 1 ? header : header + 4)..]);
        int end = path.IndexOf('\0');
        if (end >= 0) path = path[..end];
        if (path.Length < 4 || path[1] != ':' || path[2] != '\\') return null;
        return (Math.Max(0, BinaryPrimitives.ReadInt64LittleEndian(data[8..])), NativeFind.Ticks(BinaryPrimitives.ReadInt64LittleEndian(data[16..])), path.ToString());
    }

    /// <summary>Takes items that were restored or deleted for good out of the list of Windows. Those that are still there stay.</summary>
    public static void Forget(IEnumerable<FileItem> items)
    {
        foreach (FileItem item in items)
        {
            string name = PathUtil.FileName(item.FullPath);
            if (!name.StartsWith(Stored, StringComparison.OrdinalIgnoreCase) || NativeFind.Get(item.FullPath) is not null) continue;
            try { File.Delete(PathUtil.Extended(Path.Combine(Path.GetDirectoryName(item.FullPath)!, Info + name[Stored.Length..]))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // then it is a leftover that nobody sees
        }
    }
}
