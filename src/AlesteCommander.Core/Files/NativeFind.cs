using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Core.Files;

/// <summary>Directory enumeration through FindFirstFileEx with large fetches. Reports reparse tags, which the BCL hides.</summary>
public static unsafe partial class NativeFind
{
    private const int FindExInfoBasic = 1;
    private const int FindFirstExLargeFetch = 2;
    private const int ErrorFileNotFound = 2;
    private const int ErrorNoMoreFiles = 18;
    private static readonly nint InvalidHandle = -1;

    [StructLayout(LayoutKind.Sequential)]
    private struct FindData
    {
        public uint Attributes;
        public uint CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint SizeHigh, SizeLow;
        public uint Reserved0, Reserved1;
        public fixed char FileName[260];
        public fixed char Alternate[14];
    }

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindFirstFileEx(string name, int level, FindData* data, int searchOp, nint filter, int flags);

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextFileW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextFile(nint handle, FindData* data);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint handle);

    /// <summary>Lists the direct children of a directory, without "." and "..".</summary>
    public static List<FileItem> List(string directory, CancellationToken ct = default)
    {
        var result = new List<FileItem>(256);
        string prefix = PathUtil.WithSlash(directory);
        FindData data;
        nint handle = FindFirstFileEx(PathUtil.Extended(prefix + "*"), FindExInfoBasic, &data, 0, 0, FindFirstExLargeFetch);
        if (handle == InvalidHandle)
        {
            int error = Marshal.GetLastPInvokeError();
            // The root of an empty volume has neither "." nor "..".
            if (error == ErrorFileNotFound && PathUtil.IsRoot(directory)) return result;
            throw IoError(error, directory);
        }
        try
        {
            do
            {
                ct.ThrowIfCancellationRequested();
                if (IsDots(&data)) continue;
                string name = new(data.FileName);
                result.Add(Create(&data, name, prefix + name));
            }
            while (FindNextFile(handle, &data));

            int error = Marshal.GetLastPInvokeError();
            if (error != ErrorNoMoreFiles) throw IoError(error, directory);
        }
        finally
        {
            FindClose(handle);
        }
        return result;
    }

    /// <summary>Returns the item at the path, or null when nothing exists there.</summary>
    public static FileItem? Get(string path) => Get(path, out _);

    /// <summary>The same, but throws when the computer did not answer. That is no proof that nothing is there.</summary>
    public static FileItem? Find(string path)
    {
        FileItem? item = Get(path, out int error);
        return item is null && Connection.IsLost(error) ? throw IoError(error, path) : item;
    }

    private static FileItem? Get(string path, out int error)
    {
        error = 0;
        path = path.TrimEnd('\\');
        if (path.EndsWith(':') || path.Length == 0)
        {
            var root = new DirectoryInfo(path + "\\");
            return root.Exists
                ? new FileItem { Name = path, FullPath = path + "\\", Attributes = FileAttributes.Directory, ModifiedUtcTicks = Stamp(path + "\\") is { } stamp ? Ticks(stamp.FileTime) : 0 }
                : null;
        }
        // FindFirstFile would treat these as wildcards and return an unrelated file.
        if (path.AsSpan(path.LastIndexOf('\\') + 1).IndexOfAny('*', '?') >= 0) return null;

        FindData data;
        nint handle = FindFirstFileEx(PathUtil.Extended(path), FindExInfoBasic, &data, 0, 0, 0);
        if (handle == InvalidHandle)
        {
            error = Marshal.GetLastPInvokeError();
            // UNC share roots cannot be found by name, but they do exist as directories.
            return PathUtil.IsRoot(path) && Directory.Exists(path)
                ? new FileItem { Name = path, FullPath = path, Attributes = FileAttributes.Directory }
                : null;
        }
        FindClose(handle);
        return Create(&data, new string(data.FileName), path);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeData
    {
        public uint Attributes;
        public uint CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint SizeHigh, SizeLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileAttributesExW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileAttributesEx(string name, int level, AttributeData* data);

    /// <summary>
    /// Time and size, which tell whether a file has changed. Null when it does not exist. Its directory, which Get asks, can still hold the old ones
    /// while another program writes. .NET throws for times after the year 9999, so this is the time as Windows counts it.
    /// </summary>
    public static (long FileTime, long Length)? Stamp(string path)
    {
        AttributeData data;
        if (!GetFileAttributesEx(PathUtil.Extended(path), 0, &data)) return null;
        return (((long)data.WriteHigh << 32) | data.WriteLow, ((long)data.SizeHigh << 32) | data.SizeLow);
    }

    private const uint BackupSemantics = 0x02000000;
    private const int VolumeNameDos = 0, VolumeNameGuid = 1;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, int length, int flags);

    /// <summary>Where a path really leads, with every link on the way resolved. Null when it cannot be opened, as behind a broken link.</summary>
    public static string? FinalPath(string path)
    {
        using SafeFileHandle file = CreateFile(PathUtil.Extended(path), 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics, 0);
        return file.IsInvalid ? null : FinalPath(file);
    }

    /// <summary>The same for something that is open already.</summary>
    internal static string? FinalPath(SafeFileHandle file)
    {
        // A volume without a drive letter has only its own name.
        foreach (int kind in new[] { VolumeNameDos, VolumeNameGuid })
        {
            var buffer = new char[300];
            int length = GetFinalPathNameByHandle(file, buffer, buffer.Length, kind);
            if (length >= buffer.Length) length = GetFinalPathNameByHandle(file, buffer = new char[length], buffer.Length, kind);
            if (length <= 0 || length >= buffer.Length) continue;
            string final = new(buffer, 0, length);
            return final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + final[8..]
                : kind == VolumeNameDos && final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final[4..] : final;
        }
        return null;
    }

    private const uint OpenReparsePoint = 0x00200000, GetReparsePoint = 0x000900A8;
    private const int ErrorNotAReparsePoint = 4390, LargestReparseData = 16 * 1024;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle file, uint code, nint input, int inputLength, byte* output, int outputLength, out int returned, nint overlapped);

    /// <summary>
    /// Where a link leads, maybe relative to its own directory. Opens only the link. Null when nobody can tell, and empty when it is none.
    /// .NET leaves out the beginning of some targets, so that one on another computer looks like a name beside the link.
    /// </summary>
    public static string? LinkTarget(string path)
    {
        using SafeFileHandle file = CreateFile(PathUtil.Extended(path), 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics | OpenReparsePoint, 0);
        if (file.IsInvalid) return null;
        var buffer = new byte[LargestReparseData];
        int length;
        fixed (byte* output = buffer)
            if (!DeviceIoControl(file, GetReparsePoint, 0, 0, output, buffer.Length, out length, 0)) return Marshal.GetLastPInvokeError() == ErrorNotAReparsePoint ? "" : null;
        return TargetIn(buffer.AsSpan(0, length));
    }

    /// <param name="data">As Windows keeps it with the link, or as another computer sends it: it can be made up.</param>
    internal static string? TargetIn(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16) return null;
        uint tag = BitConverter.ToUInt32(data);
        if (tag is not (FileItem.TagSymlink or FileItem.TagMountPoint)) return "";
        // Behind the tag and two lengths: place and length of the target and of the text that is shown for it, and only for symbolic links whether it is relative.
        int names = tag == FileItem.TagSymlink ? 20 : 16, start = names + BitConverter.ToUInt16(data[8..]), length = BitConverter.ToUInt16(data[10..]);
        if (length == 0 || start + length > data.Length) return null;
        string name = Encoding.Unicode.GetString(data.Slice(start, length));
        return tag == FileItem.TagSymlink && (data[16] & 1) != 0 ? name : FromKernel(name);
    }

    /// <summary>The usual path for one as the kernel of Windows writes it. What is neither a drive nor a share begins with "\\?\" then, which nobody takes for a local path.</summary>
    private static string FromKernel(string name)
    {
        if (!name.StartsWith(@"\??\", StringComparison.Ordinal)) return PathUtil.Combine(@"\\?\GLOBALROOT", name.TrimStart('\\'));
        name = name[4..];
        return name.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + name[4..]
            : name.Length > 1 && name[1] == ':' && char.IsAsciiLetter(name[0]) ? name : @"\\?\" + name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length, Capacity;
        public char* Text;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Size;
        public nint Root;
        public UnicodeString* Name;
        public uint Flags;
        public nint Security, Quality;
    }

    [LibraryImport("ntdll.dll")]
    private static partial uint NtOpenFile(out nint file, uint access, ObjectAttributes* name, nint* status, FileShare share, uint options);

    /// <summary>
    /// True when Windows gets to the last name of a path without following a link. For directories that one may go through but not look at: such a one can be a link
    /// that nobody sees. Stops at the first link, so it asks no other computer than that of the path. False as well when nobody can tell.
    /// </summary>
    public static bool HasNoLinkOnTheWay(string path)
    {
        const uint ignoreCase = 0x40, stopAtLinks = 0x1000, readAttributes = 0x80, synchronize = 0x100000, synchronous = 0x20, forBackup = 0x4000;
        const uint accessDenied = 0xC0000022, nameNotFound = 0xC0000034, pathNotFound = 0xC000003A;
        // For the kernel, a drive letter is a link as well. A share has a name that is none, and its root may be closed. The others begin at their root.
        string? name = path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? path[7..] : PathUtil.IsUnc(path) && !path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[1..] : null;
        string root = PathUtil.WithSlash(Links.RootOf(path));
        if (name is null && path.Length <= root.Length) return false;
        using SafeFileHandle? start = name is not null ? null : CreateFile(PathUtil.Extended(root), 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics, 0);
        if (start is { IsInvalid: true }) return false;
        name = name is null ? path[root.Length..] : @"\Device\Mup" + name;
        if (name.Length >= short.MaxValue) return false;
        fixed (char* text = name)
        {
            var unicode = new UnicodeString { Length = (ushort)(name.Length * 2), Capacity = (ushort)(name.Length * 2), Text = text };
            var attributes = new ObjectAttributes { Size = sizeof(ObjectAttributes), Root = start?.DangerousGetHandle() ?? 0, Name = &unicode, Flags = ignoreCase | stopAtLinks };
            nint* status = stackalloc nint[2];
            uint result = NtOpenFile(out nint file, readAttributes | synchronize, &attributes, status, FileShare.ReadWrite | FileShare.Delete, synchronous | forBackup | OpenReparsePoint);
            if (result == 0) new SafeFileHandle(file, ownsHandle: true).Dispose();
            // With these errors, it has come as far as anybody else would.
            return result is 0 or accessDenied or nameNotFound or pathNotFound;
        }
    }

    private static bool IsDots(FindData* d) =>
        d->FileName[0] == '.' && (d->FileName[1] == 0 || (d->FileName[1] == '.' && d->FileName[2] == 0));

    private static FileItem Create(FindData* d, string name, string fullPath)
    {
        long fileTime = ((long)d->WriteHigh << 32) | d->WriteLow;
        return new FileItem
        {
            Name = name,
            FullPath = fullPath,
            Length = ((long)d->SizeHigh << 32) | d->SizeLow,
            ModifiedUtcTicks = Ticks(fileTime),
            Attributes = (FileAttributes)d->Attributes,
            ReparseTag = (d->Attributes & (uint)FileAttributes.ReparsePoint) != 0 ? d->Reserved0 : 0,
        };
    }

    /// <summary>
    /// A file time as DateTime ticks. Windows keeps times up to the year 30828, DateTime only up to 9999,
    /// and a later time would make every date of the item throw.
    /// </summary>
    internal static long Ticks(long fileTime) =>
        fileTime <= 0 ? 0 : fileTime > DateTime.MaxValue.Ticks - FirstTime ? DateTime.MaxValue.Ticks : fileTime + FirstTime;

    /// <summary>1601-01-01 in ticks, where the file times of Windows begin.</summary>
    internal const long FirstTime = 504911232000000000L;

    internal static Exception IoError(int error, string path)
    {
        string message = $"{new Win32Exception(error).Message.TrimEnd('.', '\r', '\n')}: {path}";
        return error switch
        {
            2 => new FileNotFoundException(message, path),
            3 or 15 => new DirectoryNotFoundException(message),
            53 or 67 => new DirectoryNotFoundException(message) { HResult = unchecked((int)0x80070000) | error },
            5 => new UnauthorizedAccessException(message),
            _ => new IOException(message, unchecked((int)0x80070000) | error),
        };
    }
}
