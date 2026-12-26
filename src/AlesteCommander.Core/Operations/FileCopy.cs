using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using AlesteCommander.Core.Files;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Core.Operations;

/// <summary>Copies one file with everything that belongs to it: times, attributes and alternate streams.</summary>
internal static partial class FileCopy
{
    public const int FailIfExists = 0x1, AllowDecrypted = 0x8, Symlink = 0x800;
    private const int ErrorRequestAborted = 1235;

    private delegate int CopyProgress(long total, long transferred, long streamSize, long streamTransferred,
        int stream, int reason, nint source, nint target, nint data);

    [LibraryImport("kernel32.dll", EntryPoint = "CopyFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CopyFileEx(string source, string target, CopyProgress progress, nint data, nint cancel, int flags);

    /// <param name="progress">Gets the bytes done so far. It may wait, and when it cancels, nothing is left of the copy.</param>
    public static void Run(string source, string target, int flags, Action<long> progress)
    {
        bool isCancelled = false;
        CopyProgress callback = (_, transferred, _, _, _, _, _, _, _) =>
        {
            try { progress(transferred); }
            catch (OperationCanceledException) { isCancelled = true; return 1; }
            return 0;
        };
        bool ok = CopyFileEx(PathUtil.Extended(source), PathUtil.Extended(target), callback, 0, 0, flags);
        int error = Marshal.GetLastPInvokeError();
        GC.KeepAlive(callback);
        if (ok) return;
        if (error == ErrorRequestAborted && isCancelled) throw new OperationCanceledException();
        throw Failure(error, target);
    }

    /// <summary>
    /// Has Windows write a new file to the drive now, before it takes the place of another one. Otherwise a power cut soon afterwards
    /// can leave its name without contents, and the old file is gone.
    /// </summary>
    public static void Flush(string path)
    {
        const int invalidFunction = 1, notSupported = 50, invalidParameter = 87;
        string full = PathUtil.Extended(path);
        FileAttributes attributes = File.GetAttributes(full);
        // The copy of a write protected file is so as well, and this needs the right to write.
        bool isProtected = attributes.HasFlag(FileAttributes.ReadOnly);
        if (isProtected) File.SetAttributes(full, attributes & ~FileAttributes.ReadOnly);
        try
        {
            using SafeFileHandle file = File.OpenHandle(full, FileMode.Open, FileAccess.Write, FileShare.Read);
            RandomAccess.FlushToDisk(file);
        }
        catch (IOException e) when (Code(e) is invalidFunction or notSupported or invalidParameter) { } // some network drives do not know this
        finally { if (isProtected) File.SetAttributes(full, attributes); }
    }

    /// <summary>The number that Windows has for an error.</summary>
    public static int Code(IOException error) => error.HResult & 0xFFFF;

    public static IOException Failure(int error, string path) =>
        new($"{LongNames.Explain(new Win32Exception(error).Message, error, path)} ({path})", unchecked((int)0x80070000) | error);
}
