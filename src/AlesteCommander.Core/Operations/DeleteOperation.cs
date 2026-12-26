using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Operations;

public enum DeleteMode { RecycleBin, Permanent, Wipe }

public sealed partial class DeleteOperation(IReadOnlyList<string> paths, DeleteMode mode) : FileOperation
{
    private const uint FoDelete = 3;
    private const ushort Silent = 0x4, NoConfirmation = 0x10, AllowUndo = 0x40, NoErrorUi = 0x400, WantNukeWarning = 0x4000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ShFileOp
    {
        public nint Window;
        public uint Function;
        public nint From, To;
        public ushort Flags;
        public int Aborted;
        public nint NameMappings, ProgressTitle;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHFileOperationW")]
    private static partial int SHFileOperation(ref ShFileOp operation);

    public override string Title => mode switch
    {
        DeleteMode.RecycleBin => "Recycle",
        DeleteMode.Wipe => "Wipe",
        _ => "Delete",
    };

    /// <summary>
    /// Only local fixed drives have a recycle bin; elsewhere the shell would delete for good without a word.
    /// It also misreads some names, and would recycle another item.
    /// </summary>
    public static bool HasRecycleBin(string path)
    {
        if (PathUtil.IsMisread(path)) return false;
        string root = PathUtil.Root(path);
        try { return root.Length == 2 && new DriveInfo(root).DriveType == DriveType.Fixed; }
        catch (Exception e) when (e is IOException or ArgumentException) { return false; }
    }

    protected override void Execute()
    {
        foreach (string path in paths) Touch(Path.GetDirectoryName(path));
        if (mode == DeleteMode.RecycleBin) { Recycle(); return; }

        CountTrees(paths, withBytes: mode == DeleteMode.Wipe);
        foreach (string path in paths)
        {
            FileItem? item = null;
            if (Attempt(path, () => item = NativeFind.Get(path) ?? throw new FileNotFoundException("Not found: " + path)))
                Delete(item!);
        }
    }

    /// <summary>For tests: moves a batch to the recycle bin, so that they need not fill the real one.</summary>
    internal Action<string[]> Recycler { get; init; } = RecycleBatch;

    private void Recycle()
    {
        SetTotals(paths.Count, 0);
        // Batches keep the recycle bin fast and still allow progress and cancelling.
        foreach (string[] batch in paths.Chunk(40))
        {
            Checkpoint();
            BeginFile(batch[0], 0);
            try
            {
                Recycler(Existing(batch));
                EndFile(batch.Length);
                continue;
            }
            // What is left goes one by one: a question is then about a single item, and Skip leaves only that one behind.
            catch (IOException) { }
            string[] left = Existing(batch);
            EndFile(batch.Length - left.Length);
            foreach (string path in left)
            {
                BeginFile(path, 0);
                AttemptRemoval(path, () => Recycler(Existing([path])), (administrator, place) => administrator.Recycle(place));
                EndFile();
            }
        }
    }

    private static string[] Existing(string[] paths) => [.. paths.Where(p => NativeFind.Get(p) is not null)];

    internal static void RecycleBatch(string[] batch)
    {
        if (batch.Length == 0) return;
        if (batch.FirstOrDefault(p => !HasRecycleBin(p)) is { } none)
            throw new IOException("This cannot go to the recycle bin, use Shift+Del to delete permanently: " + none);
        nint from = Marshal.StringToHGlobalUni(string.Join('\0', batch) + "\0\0");
        try
        {
            var operation = new ShFileOp
            {
                Function = FoDelete,
                From = from,
                Flags = Silent | NoConfirmation | AllowUndo | NoErrorUi | WantNukeWarning,
            };
            int error = SHFileOperation(ref operation);
            if (operation.Aborted != 0) throw new OperationCanceledException();
            string? left = batch.FirstOrDefault(p => NativeFind.Get(p) is not null);
            if (error == 0 && left is null) return;
            throw new IOException($"Could not be moved to the recycle bin (in use or access denied, code {error}): {left ?? batch[0]}");
        }
        finally
        {
            Marshal.FreeHGlobal(from);
        }
    }

    private bool Delete(FileItem item)
    {
        Checkpoint();
        string path = PathUtil.Extended(item.FullPath);
        // A link is removed, never what it points to.
        if (item.IsLink)
        {
            BeginFile(item.FullPath, 0);
            if (item is { IsReadOnly: true, IsDirectory: false } && !MayTouchProtected(item.FullPath)) { EndFile(); return false; }
            bool removed = AttemptRemoval(item.FullPath, () =>
            {
                if (item.IsReadOnly) File.SetAttributes(path, item.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal);
                if (item.IsDirectory) Directory.Delete(path, false);
                else File.Delete(path);
            });
            EndFile();
            return removed;
        }
        if (item.IsDirectory)
        {
            // Asked before the contents, because the answer counts for everything in the directory. Wiping needs the rights of the user.
            Rights rights = Rights.Own;
            if (mode != DeleteMode.Wipe && !Attempt(item.FullPath, () => rights = RightsToRemove(item.FullPath)) || rights == Rights.None) return false;
            List<FileItem> children = [];
            if (!Attempt(item.FullPath, () => children = NativeFind.List(item.FullPath, Token))) return false;
            bool empty = true;
            foreach (FileItem child in children) empty &= Delete(child);
            BeginFile(item.FullPath, 0);
            bool done = empty && AttemptRemoval(item.FullPath, () =>
            {
                if (item.IsReadOnly) File.SetAttributes(path, FileAttributes.Directory);
                Directory.Delete(path, false);
            });
            EndFile();
            return done;
        }

        BeginFile(item.FullPath, mode == DeleteMode.Wipe ? item.Length : 0);
        if (item.IsReadOnly && !MayTouchProtected(item.FullPath)) { EndFile(); return false; }
        // The helper only deletes, which is less than wiping.
        bool deleted = mode == DeleteMode.Wipe ? Attempt(item.FullPath, Remove) : AttemptRemoval(item.FullPath, Remove);
        EndFile();
        return deleted;

        void Remove()
        {
            if (item.IsReadOnly) File.SetAttributes(path, FileAttributes.Normal);
            if (mode == DeleteMode.Wipe) path = Overwrite(path);
            File.Delete(path);
        }
    }

    /// <summary>Overwrites the contents with random data and hides the old name. Returns the new path.</summary>
    private string Overwrite(string path)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
        {
            byte[] buffer = new byte[1 << 20];
            long left = stream.Length;
            while (left > 0)
            {
                Checkpoint();
                int count = (int)Math.Min(left, buffer.Length);
                RandomNumberGenerator.Fill(buffer.AsSpan(0, count));
                stream.Write(buffer, 0, count);
                left -= count;
                ReportFile(stream.Position);
            }
            stream.Flush(flushToDisk: true);
            stream.SetLength(0);
        }
        string renamed = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        File.Move(path, renamed);
        return renamed;
    }
}
