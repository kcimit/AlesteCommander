using System.IO;
using System.Runtime.InteropServices;

namespace AlesteCommander.Core.Files;

/// <summary>Drives can be mounted in a directory of another one, so the letter of a path does not always tell where its files are.</summary>
public static partial class Volume
{
    /// <summary>"C:\", "C:\mounted\" or "\\server\share\". The path need not exist.</summary>
    public static string Of(string path)
    {
        char[] buffer = new char[path.Length + 16];
        if (!GetVolumePathName(PathUtil.Extended(path), buffer, buffer.Length)) return PathUtil.WithSlash(Path.GetPathRoot(path) ?? path);
        string volume = new(buffer, 0, Array.IndexOf(buffer, '\0'));
        return volume.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + volume[8..]
            : volume.StartsWith(@"\\?\", StringComparison.Ordinal) ? volume[4..] : volume;
    }

    /// <summary>Space for new files in a directory, which need not exist yet. Null when it is unknown.</summary>
    public static long? FreeSpace(string directory)
    {
        for (string? d = directory; d is not null; d = PathUtil.Parent(d))
            if (Directory.Exists(PathUtil.Extended(d))) return GetDiskFreeSpaceEx(PathUtil.WithSlash(PathUtil.Extended(d)), out long available, 0, 0) ? available : null;
        return null;
    }

    /// <summary>False for FAT and exFAT, which do not store who may do what. Windows then says that everybody may do everything.</summary>
    public static bool HasRights(string directory)
    {
        const int persistentRights = 0x8;
        return !GetVolumeInformation(PathUtil.WithSlash(Of(directory)), 0, 0, 0, 0, out int flags, 0, 0) || (flags & persistentRights) != 0;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformation(string root, nint name, int nameSize, nint serial, nint longestName, out int flags, nint system, int systemSize);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathName(string path, [Out] char[] volume, int length);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceEx(string directory, out long available, nint total, nint free);
}
