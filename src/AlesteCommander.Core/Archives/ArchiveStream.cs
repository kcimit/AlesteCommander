using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Archives;

/// <summary>
/// The file behind an archive, for the callbacks of libarchive. When the library opens files itself, every program that is started
/// in the meantime inherits them and keeps the archive locked until it ends. Files opened by .NET are not inherited.
/// </summary>
internal sealed unsafe partial class ArchiveStream : IDisposable
{
    private const string Dll = "archiveint.dll";
    private const int BlockSize = 1 << 18, Ok = 0, Fatal = -30;

    [LibraryImport(Dll)] private static partial int archive_read_set_read_callback(nint a, delegate* unmanaged[Cdecl]<nint, nint, byte**, nint> read);
    [LibraryImport(Dll)] private static partial int archive_read_set_skip_callback(nint a, delegate* unmanaged[Cdecl]<nint, nint, long, long> skip);
    [LibraryImport(Dll)] private static partial int archive_read_set_seek_callback(nint a, delegate* unmanaged[Cdecl]<nint, nint, long, int, long> seek);
    [LibraryImport(Dll)] private static partial int archive_read_set_callback_data(nint a, nint data);
    [LibraryImport(Dll)] private static partial int archive_read_open1(nint a);
    [LibraryImport(Dll)] private static partial int archive_write_set_bytes_in_last_block(nint a, int bytes);
    [LibraryImport(Dll)] private static partial int archive_write_open(nint a, nint data, nint open, delegate* unmanaged[Cdecl]<nint, nint, byte*, nuint, nint> write, nint close);

    private readonly FileStream _file;
    private readonly byte* _buffer;
    private GCHandle _self;

    public ArchiveStream(string path, bool write)
    {
        try
        {
            _file = write
                ? new FileStream(PathUtil.Extended(path), FileMode.Create, FileAccess.Write, FileShare.Read, BlockSize)
                : new FileStream(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        }
        catch (UnauthorizedAccessException e) { throw new ArchiveException(e.Message); }
        _buffer = (byte*)NativeMemory.Alloc(BlockSize);
        _self = GCHandle.Alloc(this);
    }

    /// <summary>What went wrong in a callback. The library only learns that something did.</summary>
    public Exception? Error { get; private set; }

    public int OpenRead(nint a)
    {
        archive_read_set_read_callback(a, &Read);
        archive_read_set_skip_callback(a, &Skip);
        archive_read_set_seek_callback(a, &Seek);
        archive_read_set_callback_data(a, GCHandle.ToIntPtr(_self));
        return archive_read_open1(a);
    }

    public int OpenWrite(nint a)
    {
        archive_write_set_bytes_in_last_block(a, 1); // no padding, as for every ordinary file
        return archive_write_open(a, GCHandle.ToIntPtr(_self), 0, &Write, 0);
    }

    /// <summary>Writes what is still in memory. Errors must not get lost in Dispose.</summary>
    public void Flush() => _file.Flush();

    /// <summary>Only after the library has released the archive, as that may still write.</summary>
    public void Dispose()
    {
        if (!_self.IsAllocated) return;
        _self.Free();
        NativeMemory.Free(_buffer);
        _file.Dispose();
    }

    /// <summary>Exceptions must not pass through the library.</summary>
    private static long Guard(nint data, Func<ArchiveStream, long> action)
    {
        var stream = (ArchiveStream)GCHandle.FromIntPtr(data).Target!;
        try { return action(stream); }
        catch (Exception e)
        {
            stream.Error ??= e;
            return Fatal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Read(nint a, nint data, byte** buffer)
    {
        *buffer = ((ArchiveStream)GCHandle.FromIntPtr(data).Target!)._buffer;
        return (nint)Guard(data, static s => s._file.Read(new Span<byte>(s._buffer, BlockSize)));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long Skip(nint a, nint data, long count) => Guard(data, s =>
    {
        long skipped = Math.Clamp(s._file.Length - s._file.Position, 0, count);
        s._file.Position += skipped;
        return skipped;
    });

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long Seek(nint a, nint data, long offset, int origin) => Guard(data, s => s._file.Seek(offset, (SeekOrigin)origin));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Write(nint a, nint data, byte* bytes, nuint count) => (nint)Guard(data, s =>
    {
        s._file.Write(new ReadOnlySpan<byte>(bytes, (int)count));
        return (long)count;
    });
}
