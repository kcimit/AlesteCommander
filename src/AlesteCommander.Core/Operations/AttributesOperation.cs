using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using AlesteCommander.Core.Files;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Core.Operations;

/// <summary>What "Change attributes" changes. Null leaves a value as it is.</summary>
public sealed record AttributeChange
{
    public bool? ReadOnly { get; init; }
    public bool? Hidden { get; init; }
    public bool? System { get; init; }
    public bool? Archive { get; init; }
    public DateTime? Created { get; init; }
    public DateTime? Modified { get; init; }
    public DateTime? Accessed { get; init; }
    /// <summary>Also everything inside the directories, but nothing behind a link.</summary>
    public bool Recursive { get; init; }

    public bool ChangesNothing => ReadOnly is null && Hidden is null && System is null && Archive is null && Created is null && Modified is null && Accessed is null;

    public bool ChangesTimes => Created is not null || Modified is not null || Accessed is not null;

    public FileAttributes Apply(FileAttributes attributes)
    {
        static FileAttributes Set(FileAttributes value, FileAttributes flag, bool? on) => on switch { true => value | flag, false => value & ~flag, null => value };
        return Set(Set(Set(Set(attributes, FileAttributes.ReadOnly, ReadOnly), FileAttributes.Hidden, Hidden), FileAttributes.System, System), FileAttributes.Archive, Archive);
    }
}

/// <summary>Changes attributes and times, as Double Commander's "Change attributes" does.</summary>
public sealed partial class AttributesOperation(IReadOnlyList<string> paths, AttributeChange change) : FileOperation
{
    private const uint WriteAttributes = 0x100, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const FileAttributes Pinned = (FileAttributes)0x80000, Unpinned = (FileAttributes)0x100000;

    /// <summary>The ones Windows lets a program set. Pinned and unpinned keep OneDrive files where they are.</summary>
    private const FileAttributes Settable = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.Temporary
        | FileAttributes.Offline | FileAttributes.NotContentIndexed | Pinned | Unpinned;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string name, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetFileTime(SafeFileHandle file, long* created, long* accessed, long* written);

    public override string Title => "Change attributes";

    protected override void Execute()
    {
        foreach (string path in paths)
        {
            CurrentFile = path;
            Touch(Path.GetDirectoryName(path));
            if (change.Recursive && NativeFind.Get(path) is { IsDirectory: true, IsLink: false })
            {
                var (_, files, directories) = ListingService.Measure(path, Token);
                AddTotals(files + directories + 1, 0);
            }
            else AddTotals(1, 0);
        }
        foreach (string path in paths)
        {
            FileItem? item = null;
            if (Attempt(path, () => item = NativeFind.Get(path) ?? throw new FileNotFoundException("Not found: " + path))) Change(item!);
        }
    }

    private void Change(FileItem item)
    {
        Checkpoint();
        // A link is changed itself, and what it points to is left alone.
        if (change.Recursive && item is { IsDirectory: true, IsLink: false })
        {
            List<FileItem> children = [];
            if (Attempt(item.FullPath, () => children = NativeFind.List(item.FullPath, Token)))
            {
                Touch(item.FullPath);
                foreach (FileItem child in children) Change(child);
            }
        }
        BeginFile(item.FullPath, 0);
        Attempt(item.FullPath, () => Apply(item));
        EndFile();
    }

    private void Apply(FileItem item)
    {
        string path = PathUtil.Extended(item.FullPath);
        // The times first: a file that becomes write protected still takes them, but it is clearer not to rely on that.
        if (change.ChangesTimes) SetTimes(path, change.Created, change.Accessed, change.Modified);
        FileAttributes after = change.Apply(item.Attributes);
        if (after != item.Attributes) File.SetAttributes(path, (after & Settable) is var kept && kept == 0 ? FileAttributes.Normal : kept);
    }

    /// <summary>All three at once, and of a link itself. Asks only for the right to change attributes, which write protected files give as well.</summary>
    internal static unsafe void SetTimes(string path, DateTime? created, DateTime? accessed, DateTime? modified)
    {
        using SafeFileHandle file = CreateFile(path, WriteAttributes, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics | OpenReparsePoint, 0);
        if (file.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        long c = created?.ToFileTime() ?? 0, a = accessed?.ToFileTime() ?? 0, m = modified?.ToFileTime() ?? 0;
        if (!SetFileTime(file, created is null ? null : &c, accessed is null ? null : &a, modified is null ? null : &m)) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
}
