using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using AlesteCommander.Core.Files;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Core.Operations;

/// <summary>
/// Does for an operation what needs the rights of an administrator, in a second process of the program that Windows has given these rights. It ends with the operation.
/// It takes only small steps: one file or one empty directory at a time. All reading and copying stays with the operation, because an administrator does not see the network drives of the user.
/// </summary>
public sealed partial class Administrator : IDisposable
{
    /// <summary>Starts the program as such a helper. The name of the pipe follows.</summary>
    public const string Argument = "--as-administrator";

    private enum Job : byte { End, Stage, Put, CreateDirectory, Dress, ChangeCase, Delete, Recycle }

    private readonly NamedPipeServerStream _pipe;

    /// <summary>False when the helper has ended before its time, so that another one is needed.</summary>
    public bool IsThere { get; private set; } = true;

    private Administrator(NamedPipeServerStream pipe) => _pipe = pipe;

    // ---------------------------------------------------------------- what is denied

    private const uint ListDirectory = 0x1, AddFile = 0x2, AddSubdirectory = 0x4, ReadAttributes = 0x80, WriteAttributes = 0x100, DeleteRight = 0x00010000, ReadRights = 0x00020000, WriteRights = 0x00040000 | 0x00080000, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;

    /// <summary>True when only the rights are missing to make something in a directory of this PC.</summary>
    internal static bool IsClosed(string directory, bool forDirectories = false) => IsDenied(PathUtil.WithSlash(directory), forDirectories ? AddSubdirectory : AddFile, 0) && PlaceOfDirectory(directory) is not null;

    /// <summary>True when only the rights are missing to remove something on this PC.</summary>
    internal static bool IsRemovalDenied(string path) => IsDenied(path, DeleteRight, OpenReparsePoint) && PlaceOf(path) is not null;

    /// <summary>True when the user may write into a file, even if its directory is closed. A write protected one does not count.</summary>
    internal static bool MayWriteInto(string file) => !IsDenied(file, AddFile, 0); // the same number for files

    private static bool IsDenied(string path, uint access, uint flags)
    {
        const int accessDenied = 5;
        if (Environment.IsPrivilegedProcess || PathUtil.IsRemote(path)) return false;
        using SafeFileHandle file = CreateFile(PathUtil.Extended(path), access, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics | flags, 0);
        return Marshal.GetLastPInvokeError() == accessDenied && file.IsInvalid;
    }

    /// <summary>Where a directory really is. Null when that is on another computer, where being an administrator of this one does not help.</summary>
    internal static string? PlaceOfDirectory(string directory) => NativeFind.FinalPath(PathUtil.WithSlash(directory)) is { } place && !PathUtil.IsRemote(place) ? place : null;

    /// <summary>The same for a file. A link stays what it is, only the directories above it are resolved.</summary>
    internal static string? PlaceOf(string path) => Path.GetDirectoryName(path) is { } directory && PlaceOfDirectory(directory) is { } place ? PathUtil.Combine(place, PathUtil.FileName(path)) : null;

    // ---------------------------------------------------------------- the side of the operation

    /// <param name="start">Starts the helper with the name of the pipe and returns the number of its process, or null when the user has refused.</param>
    public static Administrator? Start(Func<string, int?> start, CancellationToken ct)
    {
        string name = $"AlesteCommander-{Guid.NewGuid():N}";
        NamedPipeServerStream pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, WhoMayConnect());
        try
        {
            if (start(name) is not { } process) { pipe.Dispose(); return null; }
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
            patience.CancelAfter(TimeSpan.FromSeconds(30));
            try { pipe.WaitForConnectionAsync(patience.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The helper with administrator rights does not answer."); }
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int client) || client != process) throw new IOException("Another program has answered instead of the helper with administrator rights.");
            Send(pipe, null, WindowsIdentity.GetCurrent().User!.Value);
            return new Administrator(pipe);
        }
        catch { pipe.Dispose(); throw; }
    }

    /// <summary>The user, and administrators, because somebody else may have entered the password. Nobody from the network.</summary>
    private static PipeSecurity WhoMayConnect()
    {
        var rights = new PipeSecurity();
        rights.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        rights.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        rights.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return rights;
    }

    /// <summary>Makes a directory in another one that this user may write into. It is removed when the next one is made, or at the end.</summary>
    public string Stage(string directory) => Ask(Job.Stage, directory);

    /// <summary>Puts a finished copy from there in its place, with the rights that files have there.</summary>
    /// <param name="replace">Takes the place of an old file, and takes over its rights.</param>
    public void Put(string staged, string target, bool replace) => Ask(Job.Put, staged, target, replace ? "replace" : "");

    public void CreateDirectory(string path) => Ask(Job.CreateDirectory, path);
    public void Dress(string directory, long modifiedUtcTicks, FileAttributes attributes) => Ask(Job.Dress, directory, $"{modifiedUtcTicks}", $"{(int)attributes}");
    /// <summary>Gives a file or directory the same name with other upper and lower case.</summary>
    public void ChangeCase(string path, string name) => Ask(Job.ChangeCase, path, name);
    /// <summary>Deletes a file, a link or an empty directory for good.</summary>
    public void Delete(string path) => Ask(Job.Delete, path);
    public void Recycle(string path) => Ask(Job.Recycle, path);

    private string Ask(Job job, string first = "", string second = "", string third = "")
    {
        bool isDone;
        string answer;
        try
        {
            Send(_pipe, (byte)job, first, second, third);
            isDone = _pipe.ReadByte() switch { 1 => true, 0 => false, _ => throw new EndOfStreamException() };
            answer = Receive(_pipe);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            IsThere = false;
            throw new IOException("The helper with administrator rights has ended.", e);
        }
        return isDone ? answer : throw new IOException($"Not possible as administrator either: {answer}");
    }

    public void Dispose()
    {
        // The answer comes when the last temporary directory is gone.
        try { if (IsThere) Ask(Job.End); } catch (IOException) { }
        IsThere = false;
        _pipe.Dispose();
    }

    // ---------------------------------------------------------------- what goes through the pipe

    /// <summary>Texts go as they are: a name can hold signs that no encoding knows, and with others it would be the name of another file.</summary>
    private static void Send(Stream pipe, byte? head, params ReadOnlySpan<string> texts)
    {
        var message = new MemoryStream();
        if (head is { } first) message.WriteByte(first);
        foreach (string text in texts)
        {
            message.Write(BitConverter.GetBytes(text.Length));
            message.Write(MemoryMarshal.AsBytes(text.AsSpan()));
        }
        pipe.Write(message.GetBuffer(), 0, (int)message.Length);
        pipe.Flush();
    }

    private static string Receive(Stream pipe)
    {
        const int longest = 100_000;
        Span<byte> size = stackalloc byte[sizeof(int)];
        pipe.ReadExactly(size);
        int length = BitConverter.ToInt32(size);
        if (length is < 0 or > longest) throw new IOException("A message makes no sense.");
        var text = new char[length];
        pipe.ReadExactly(MemoryMarshal.AsBytes(text.AsSpan()));
        return new string(text);
    }

    // ---------------------------------------------------------------- the side of the helper

    /// <summary>For tests, which have no other rights: wraps every step of the helper.</summary>
    internal static Action<Action> Around { get; set; } = step => step();

    /// <summary>Works as the helper until the operation has ended, or its program.</summary>
    public static void Serve(string name)
    {
        // The program at the other end must not be able to act as this one.
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Anonymous);
        try
        {
            pipe.Connect(10_000);
            var helper = new Helper(Receive(pipe));
            try
            {
                while (pipe.ReadByte() is >= 0 and var job)
                {
                    // Always the whole message, also at the end: the pipe keeps nothing, so the other side waits until everything is read.
                    string first = Receive(pipe), second = Receive(pipe), third = Receive(pipe), answer = "";
                    if ((Job)job == Job.End) break;
                    bool isDone = true;
                    try { Around(() => answer = helper.Do((Job)job, first, second, third)); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException or InvalidOperationException or OperationCanceledException or FormatException)
                    {
                        (isDone, answer) = (false, e.Message);
                    }
                    Send(pipe, isDone ? (byte)1 : (byte)0, answer);
                }
            }
            finally { Around(helper.RemoveStage); }
            Send(pipe, 1, "");
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { } // the program has ended
    }

    /// <param name="user">Whose operation it is. The administrator can be another one.</param>
    private sealed class Helper(string user)
    {
        private string? _stage;

        public string Do(Job job, string first, string second, string third)
        {
            switch (job)
            {
                case Job.Stage: return Stage(first);
                case Job.Put: Put(first, second, third.Length > 0); break;
                case Job.CreateDirectory:
                    string above = first;
                    while (!Directory.Exists(PathUtil.Extended(above))) above = Path.GetDirectoryName(above) ?? throw new DirectoryNotFoundException("Not found: " + first);
                    using (HoldDirectory(above)) Directory.CreateDirectory(PathUtil.Extended(first));
                    break;
                case Job.Dress:
                    using (SafeFileHandle directory = Hold(first, ListDirectory | WriteAttributes))
                    {
                        if (long.Parse(second) is > 0 and var ticks) File.SetLastWriteTimeUtc(directory, new DateTime(ticks, DateTimeKind.Utc));
                        File.SetAttributes(directory, TransferOperation.ForDirectory((FileAttributes)int.Parse(third)));
                    }
                    break;
                case Job.ChangeCase:
                    if (!PathUtil.FileName(first).Equals(second, StringComparison.OrdinalIgnoreCase)) throw new IOException($"This is another name: {second}");
                    using (SafeFileHandle file = Hold(first, DeleteRight)) Rename(file, PathUtil.Combine(Path.GetDirectoryName(first)!, second), replace: false);
                    break;
                case Job.Delete: Erase(first); break;
                case Job.Recycle:
                    if (WindowsIdentity.GetCurrent().User!.Value != user) throw new IOException($"It would come into the recycle bin of another user. Use Shift+Del to delete it permanently: {first}");
                    using (HoldDirectory(DirectoryOf(first))) DeleteOperation.RecycleBatch([first]);
                    break;
                default: throw new NotSupportedException($"Unknown job {job}");
            }
            return "";
        }

        private string Stage(string directory)
        {
            if (_stage is not null && PathUtil.Same(Path.GetDirectoryName(_stage)!, directory)) return _stage;
            RemoveStage();
            using SafeFileHandle above = HoldDirectory(directory);
            string stage = TransferOperation.TemporaryIn(directory);
            Directory.CreateDirectory(PathUtil.Extended(stage));
            _stage = stage;
            try
            {
                using SafeFileHandle made = Hold(stage, ListDirectory | ReadRights | WriteRights);
                var rights = new DirectorySecurity();
                rights.SetSecurityDescriptorBinaryForm(RightsOf(made, stage, AccessRights));
                rights.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(user), FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                SetRights(made, stage, AccessRights, rights.GetSecurityDescriptorBinaryForm());
            }
            catch { RemoveStage(); throw; }
            return stage;
        }

        /// <summary>
        /// What is left in there are copies that did not get to their place. The originals are still where they were.
        /// The user may write here, so this may have become a link to another directory. Then only the link goes.
        /// </summary>
        public void RemoveStage()
        {
            if (_stage is not { } stage) return;
            _stage = null;
            var left = new List<string>();
            try { if (NativeFind.Get(stage) is { IsLink: false }) left.AddRange(NativeFind.List(stage).Select(i => i.FullPath)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            foreach (string path in left.Append(stage))
                try { Erase(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        private void Put(string staged, string target, bool replace)
        {
            string directory = Path.GetDirectoryName(target)!;
            if (_stage is null || !PathUtil.Same(Path.GetDirectoryName(staged)!, _stage) || !PathUtil.Same(Path.GetDirectoryName(_stage)!, directory)) throw new IOException($"This is no copy of the operation: {staged}");
            // Also keeps the target directory where it is, because that one is above it.
            using SafeFileHandle copy = Hold(staged, DeleteRight | ReadRights | WriteRights | WriteAttributes);
            try
            {
                FileAttributes kind = File.GetAttributes(copy);
                bool isDirectory = kind.HasFlag(FileAttributes.Directory), isLink = kind.HasFlag(FileAttributes.ReparsePoint);
                FileItem? old = NativeFind.Get(target);
                if (old is not null)
                {
                    if (!replace) throw new IOException($"Another program has just put a file there: {target}");
                    if (old.IsLink || old.IsDirectory || isDirectory) throw new IOException($"A link or directory is not replaced: {target}");
                    if (old.Attributes.HasFlag(FileAttributes.Encrypted)) throw new IOException($"The old file is encrypted, and only its owner can replace it: {target}");
                    if (old.Attributes.HasFlag(FileAttributes.Compressed) && !isLink) TransferOperation.Compress(PathUtil.Extended(staged)); // that would be the file behind the link
                    File.SetCreationTimeUtc(copy, File.GetCreationTimeUtc(PathUtil.Extended(target)));
                }
                // Whatever an administrator makes here has the right owner and rights. A file that was moved here would keep those of the temporary directory, and this user could change it.
                string sample = TransferOperation.TemporaryIn(directory);
                if (isDirectory) Directory.CreateDirectory(PathUtil.Extended(sample));
                else File.OpenHandle(PathUtil.Extended(sample), FileMode.CreateNew, FileAccess.Write).Dispose();
                try { CopyRights(sample, copy, staged, old?.FullPath); }
                finally { Erase(sample); }
                if (old is not null) TransferOperation.Unprotect(old);
                try { Rename(copy, target, replace: old is not null); }
                catch when (old is not null)
                {
                    File.SetAttributes(PathUtil.Extended(target), old.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive));
                    throw;
                }
            }
            catch
            {
                // It may have the rights of its place by now, and then the user could neither delete it nor copy there once more.
                try { Erase(copy, staged); } catch (IOException) { }
                throw;
            }
        }
    }

    // ---------------------------------------------------------------- files that stay where they are during a step

    private static string DirectoryOf(string path) => Path.GetDirectoryName(path) ?? throw new IOException($"This cannot be removed: {path}");

    /// <summary>
    /// Opens something itself, not what a link leads to, and makes sure that it is where the operation has said, because an administrator must not be led elsewhere.
    /// As long as it is open, nobody can move or exchange it or a directory above it, so its path stays true. To look first and then use the path would leave time for that.
    /// </summary>
    /// <param name="rights">One at least has to be about the contents or about deleting. Windows does not count the others as using it.</param>
    internal static SafeFileHandle Hold(string path, uint rights)
    {
        string directory = DirectoryOf(path);
        SafeFileHandle file = Open(path, rights | ReadAttributes, FileShare.ReadWrite, OpenReparsePoint);
        return Checked(file, Path.GetDirectoryName(NativeFind.FinalPath(file)), directory);
    }

    /// <summary>The same for a directory in which something is made or removed. That must not be a link itself.</summary>
    private static SafeFileHandle HoldDirectory(string directory)
    {
        SafeFileHandle file = Open(PathUtil.WithSlash(directory), ListDirectory | ReadAttributes, FileShare.ReadWrite, 0);
        return Checked(file, NativeFind.FinalPath(file), directory);
    }

    private static SafeFileHandle Checked(SafeFileHandle file, string? place, string directory)
    {
        if (PathUtil.Same(place ?? "", directory)) return file;
        file.Dispose();
        throw new IOException($"The directory leads to another place now: {directory}");
    }

    private static SafeFileHandle Open(string path, uint rights, FileShare share, uint flags)
    {
        SafeFileHandle file = CreateFile(PathUtil.Extended(path), rights, share, 0, FileMode.Open, BackupSemantics | flags, 0);
        int error = Marshal.GetLastPInvokeError();
        return file.IsInvalid ? throw FileCopy.Failure(error, path) : file;
    }

    /// <summary>Deletes a file, a link or an empty directory for good.</summary>
    private static void Erase(string path)
    {
        using SafeFileHandle file = Hold(path, DeleteRight);
        Erase(file, path);
    }

    private static unsafe void Erase(SafeFileHandle file, string path)
    {
        const int disposition = 4, dispositionEx = 21, delete = 0x1, atOnce = 0x2, evenReadOnly = 0x10;
        int flags = delete | atOnce | evenReadOnly;
        if (SetFileInformationByHandle(file, dispositionEx, &flags, sizeof(int))) return;
        byte yes = 1; // the way of older versions of Windows and of other file systems than NTFS
        if (!SetFileInformationByHandle(file, disposition, &yes, 1)) throw FileCopy.Failure(Marshal.GetLastPInvokeError(), path);
    }

    private static unsafe void Rename(SafeFileHandle file, string target, bool replace)
    {
        const int rename = 3, lengthOffset = 16, nameOffset = 20;
        string path = PathUtil.Extended(target);
        var info = new byte[nameOffset + (path.Length + 1) * sizeof(char)];
        info[0] = replace ? (byte)1 : (byte)0;
        BitConverter.TryWriteBytes(info.AsSpan(lengthOffset), path.Length * sizeof(char));
        MemoryMarshal.AsBytes(path.AsSpan()).CopyTo(info.AsSpan(nameOffset));
        fixed (byte* place = info)
            if (!SetFileInformationByHandle(file, rename, place, info.Length)) throw FileCopy.Failure(Marshal.GetLastPInvokeError(), target);
    }

    // ---------------------------------------------------------------- owner and rights

    private const int Owner = 0x1, Group = 0x2, AccessRights = 0x4, Label = 0x10; // the label says that only programs with administrator rights may write, as in "C:\"

    /// <summary>Gives a file the owner and the rights of a new one, as they are written there. A link gets them itself, not what it leads to.</summary>
    /// <param name="target">An old file whose rights count instead. Its owner does not: it often is Windows itself, and an administrator cannot give files away.</param>
    private static void CopyRights(string sample, SafeFileHandle file, string path, string? target)
    {
        // Both are read before anything is changed.
        var steps = target is null ? new[] { (What: Owner | Group | AccessRights | Label, Rights: RightsOf(sample, Owner | Group | AccessRights | Label)) }
            : [(Owner | Group, RightsOf(sample, Owner | Group)), (AccessRights | Label, RightsOf(target, AccessRights | Label))];
        foreach (var (what, rights) in steps) SetRights(file, path, what, rights);
    }

    private static byte[] RightsOf(string path, int what)
    {
        using SafeFileHandle file = Open(path, ReadRights, FileShare.ReadWrite | FileShare.Delete, OpenReparsePoint);
        return RightsOf(file, path, what);
    }

    private static unsafe byte[] RightsOf(SafeFileHandle file, string path, int what)
    {
        _ = GetKernelObjectSecurity(file, what, null, 0, out int size);
        var rights = new byte[size];
        fixed (byte* place = rights)
            return GetKernelObjectSecurity(file, what, place, size, out _) ? rights : throw FileCopy.Failure(Marshal.GetLastPInvokeError(), path);
    }

    private static unsafe void SetRights(SafeFileHandle file, string path, int what, byte[] rights)
    {
        const ushort hasSystemList = 0x10, keepInherited = 0x100;
        const int controlOffset = 2;
        ushort control = BitConverter.ToUInt16(rights, controlOffset);
        BitConverter.TryWriteBytes(rights.AsSpan(controlOffset), (ushort)(control | keepInherited));
        fixed (byte* place = rights)
            if (!SetKernelObjectSecurity(file, (control & hasSystemList) != 0 ? what : what & ~Label, place)) throw FileCopy.Failure(Marshal.GetLastPInvokeError(), path);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetFileInformationByHandle(SafeFileHandle file, int kind, void* info, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int process);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetKernelObjectSecurity(SafeFileHandle file, int what, byte* rights, int size, out int needed);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetKernelObjectSecurity(SafeFileHandle file, int what, byte* rights);
}
