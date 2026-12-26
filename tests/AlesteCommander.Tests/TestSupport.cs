using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Tests;

/// <summary>A scratch directory that is removed after the test.</summary>
public sealed class TempDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("aleste-test-").FullName;

    private readonly List<string> _junctions = [];

    public string this[string relative] => System.IO.Path.Combine(Path, relative);

    public string File(string relative, string content = "data")
    {
        string path = this[relative];
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    /// <summary>A signal that never comes, for "waitfor /t 5". Two programs cannot wait for the same one, and the second would end at once.</summary>
    public static string Nobody => $"Aleste{Guid.NewGuid():N}";

    public string Dir(string relative) => Directory.CreateDirectory(this[relative]).FullName;

    /// <summary>The same directory by the administrative share, which counts as another volume. Null where that share is turned off.</summary>
    public string? Network(string relative) => $@"\\localhost\{Path[0]}${this[relative][2..]}" is var unc && Directory.Exists(unc) ? unc : null;

    /// <summary>Junctions need no privileges, unlike symbolic links.</summary>
    public string Junction(string relative, string target)
    {
        string path = this[relative];
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{path}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.True(Directory.Exists(path));
        _junctions.Add(path);
        return path;
    }

    /// <summary>A junction with any target, also one that Windows itself would refuse, such as another computer.</summary>
    public string MadeUpJunction(string relative, string target)
    {
        byte[] name = Encoding.Unicode.GetBytes(target);
        byte[] data = [.. BitConverter.GetBytes(FileItem.TagMountPoint), .. BitConverter.GetBytes((ushort)(name.Length + 12)), 0, 0, 0, 0, .. BitConverter.GetBytes((ushort)name.Length), .. BitConverter.GetBytes((ushort)(name.Length + 2)), 0, 0, .. name, 0, 0, 0, 0];
        string path = Dir(relative);
        using (SafeFileHandle handle = CreateFile(path, 0x40000000, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, 0x02200000, 0))
            Assert.True(DeviceIoControl(handle, 0x000900A4, data, data.Length, 0, 0, out _, 0), Marshal.GetLastPInvokeError().ToString());
        _junctions.Add(path);
        return path;
    }

    /// <summary>A second name for a file. Whoever writes to it changes the file, as with a symbolic link, which would need a privilege.</summary>
    public string HardLink(string relative, string file)
    {
        Assert.True(CreateHardLink(this[relative], file, 0));
        return this[relative];
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, nint output, int outputSize, out int returned, nint overlapped);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string name, string file, nint security);

    /// <summary>A new directory where "README" and "readme" are two files, as in Linux. Null where Windows does not allow it.</summary>
    public string? CaseSensitive(string relative)
    {
        string path = Dir(relative);
        const uint add = 0x2 | 0x4, deleteChild = 0x40, writeAttributes = 0x100;
        const int caseSensitiveInfo = 23;
        using SafeFileHandle handle = CreateFile(path, add | deleteChild | writeAttributes, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, 0x02000000, 0);
        return !handle.IsInvalid && SetFileInformationByHandle(handle, caseSensitiveInfo, 1u, sizeof(uint)) ? path : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, in uint flags, int size);

    public void Dispose()
    {
        foreach (string file in Directory.EnumerateFiles(Path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            System.IO.File.SetAttributes(file, FileAttributes.Normal);
        // Directory.Delete(recursive) fails on junctions, so they go first. Removing one leaves its target alone.
        foreach (string junction in _junctions.Where(Directory.Exists)) Directory.Delete(junction, recursive: false);
        // A virus scanner may still be looking at a new file. A handle that this program has leaked stays open and fails the test.
        for (int attempt = 0; ; attempt++)
            try { Directory.Delete(Path, recursive: true); return; }
            catch (IOException) when (attempt < 20) { Thread.Sleep(50); }
    }
}

/// <summary>Answers operation questions with fixed choices and counts them.</summary>
public sealed class FakePrompts : IOperationPrompts
{
    public ErrorChoice ErrorAnswer = ErrorChoice.Cancel;
    public ConflictChoice ConflictAnswer = ConflictChoice.Cancel;
    public ProtectedChoice ProtectedAnswer = ProtectedChoice.Cancel;
    public string? NewName;
    public Queue<string?> Passwords = new();
    public List<string> Errors = [];
    public int Conflicts, Protected;
    public List<string?> Notes = [];
    public bool Connects;
    /// <summary>The user agrees to all others.</summary>
    public string? Refused;
    public List<string> Places = [];

    /// <summary>What the user does about an error before answering.</summary>
    public Action? BeforeAnswer;

    public ErrorChoice OnError(FileOperation operation, string message, string path) { Errors.Add($"{message} [{path}]"); BeforeAnswer?.Invoke(); return ErrorAnswer; }
    /// <summary>Answers about administrator rights, one after another. When there are no more, the item is skipped.</summary>
    public Queue<ErrorChoice> DeniedAnswers = new();
    public List<string> Denied = [];
    /// <summary>What the user does in the window of Windows. Without an entry, they agree.</summary>
    public Queue<bool> Grants = new();
    public int Helpers;
    /// <summary>So many helpers are gone before they are needed.</summary>
    public int LostHelpers;

    public ErrorChoice OnDenied(FileOperation operation, string message, string path) { Denied.Add(path); return DeniedAnswers.Count > 0 ? DeniedAnswers.Dequeue() : ErrorChoice.Skip; }

    /// <summary>The helper is a thread here, and has no other rights than the test. See AdministratorTests.</summary>
    public Administrator? StartAdministrator(FileOperation operation, CancellationToken ct)
    {
        Administrator? helper = Administrator.Start(pipe =>
        {
            if (Grants.Count > 0 && !Grants.Dequeue()) return null;
            Helpers++;
            new Thread(() => Administrator.Serve(pipe)) { IsBackground = true }.Start();
            return Environment.ProcessId;
        }, ct);
        if (LostHelpers-- > 0) helper?.Dispose();
        return helper;
    }

    public LongNameChoice LongNameAnswer = LongNameChoice.Cancel;
    /// <summary>The shorter names that were proposed.</summary>
    public List<string> Shorter = [];

    public LongNameChoice OnLongName(FileOperation operation, string message, string path, string shorter) { Errors.Add($"{message} [{path}]"); Shorter.Add(shorter); return LongNameAnswer; }

    public (ConflictChoice, string?) OnConflict(FileOperation operation, Conflict conflict) { Conflicts++; Notes.Add(conflict.Note); return (ConflictAnswer, NewName); }
    public ProtectedChoice OnWriteProtected(FileOperation operation, string path) { Protected++; return ProtectedAnswer; }
    public bool MayChangeProtected(FileOperation operation, string archive) { Protected++; return ProtectedAnswer is ProtectedChoice.Yes or ProtectedChoice.All; }
    public string? AskPassword(FileOperation operation, string archive) => Passwords.Count > 0 ? Passwords.Dequeue() : null;
    public bool MayConnect(FileOperation operation, IReadOnlyList<string> places) { Places.AddRange(places); return Connects && !places.Contains(Refused); }
}

/// <summary>.NET cannot set a time after the year 9999, Windows can.</summary>
public static class FileTimes
{
    public const long Year19860 = 0x5000_0000_0000_0000L;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileTime(SafeFileHandle file, nint created, nint accessed, in long written);

    public static void Set(string path, long fileTime)
    {
        using SafeFileHandle handle = CreateFile(path, 0x100, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, 0x02000000, 0); // write attributes, also of a directory
        Assert.False(handle.IsInvalid);
        Assert.True(SetFileTime(handle, 0, 0, fileTime));
    }
}

public static class Run
{
    public static T Ok<T>(T operation) where T : FileOperation
    {
        operation.Run();
        Assert.True(operation.State == OperationState.Completed, $"{operation.State}: {operation.Error} {string.Join(" | ", (operation.Prompts as FakePrompts)?.Errors ?? [])}");
        return operation;
    }
}
