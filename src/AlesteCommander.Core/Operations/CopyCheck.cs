using System.IO;
using System.Runtime.InteropServices;
using AlesteCommander.Core.Files;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Core.Operations;

/// <summary>Compares a copy with its original. The copy is read from the drive itself, as the cache of Windows still holds what was meant to be written.</summary>
internal static unsafe class CopyCheck
{
    // Without the cache, Windows reads only whole sectors to addresses that are multiples of them. No drive has sectors of more than 4 KB.
    private const int Block = 1 << 20, Sector = 1 << 12;
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    /// <param name="progress">Gets the number of bytes that were compared so far. May throw to cancel.</param>
    public static bool IsSame(string original, string copy, Action<long> progress)
    {
        using SafeFileHandle source = Open(original, FileOptions.SequentialScan), target = Open(copy, NoBuffering);
        long length = RandomAccess.GetLength(source);
        if (RandomAccess.GetLength(target) != length) return false;
        void* memory = NativeMemory.AlignedAlloc(2 * Block, Sector);
        try
        {
            Span<byte> a = new(memory, Block), b = new((byte*)memory + Block, Block);
            for (long position = 0; position < length; position += Block)
            {
                int size = (int)Math.Min(Block, length - position);
                if (RandomAccess.Read(source, a, position) < size || RandomAccess.Read(target, b, position) < size || !a[..size].SequenceEqual(b[..size])) return false;
                progress(position + size);
            }
            return true;
        }
        finally { NativeMemory.AlignedFree(memory); }
    }

    /// <summary>
    /// True when a file holds nothing but parts of the original, and not all of it, as an interrupted copy does: what was not written is missing or zero.
    /// Files of more than 2 MB are only compared in places, which is enough to tell them from another file.
    /// </summary>
    public static bool IsPart(string original, string copy)
    {
        const int size = 1 << 16, places = 32;
        using SafeFileHandle source = Open(original, FileOptions.None), target = Open(copy, FileOptions.None);
        long length = RandomAccess.GetLength(target);
        if (length > RandomAccess.GetLength(source)) return false;
        bool isWhole = length == RandomAccess.GetLength(source);
        byte[] a = new byte[size], b = new byte[size];
        for (int i = 0; i <= places; i++)
        {
            long position = Math.Max(0, length - size) / places * i;
            if (i == places) position = Math.Max(0, length - size);
            int count = (int)Math.Min(size, length - position);
            if (RandomAccess.Read(source, a.AsSpan(0, count), position) < count || RandomAccess.Read(target, b.AsSpan(0, count), position) < count) return false;
            for (int j = 0; j < count; j++)
            {
                if (a[j] == b[j]) continue;
                if (b[j] != 0) return false;
                isWhole = false;
            }
            if (length <= size) break;
        }
        return !isWhole;
    }

    /// <summary>The same as IsSame for a file on a device, which is one of the two.</summary>
    public static bool IsSame(Stream onDevice, string file, Action<long> progress)
    {
        using SafeFileHandle other = Open(file, NoBuffering);
        long length = RandomAccess.GetLength(other);
        void* memory = NativeMemory.AlignedAlloc(2 * Block, Sector);
        try
        {
            Span<byte> a = new(memory, Block), b = new((byte*)memory + Block, Block);
            for (long position = 0; ; position += Block)
            {
                int size = (int)Math.Min(Block, length - position);
                // One byte more than expected at the end, so that a longer file is noticed.
                int read = onDevice.ReadAtLeast(size < Block ? a[..(size + 1)] : a, Math.Min(size + 1, Block), throwOnEndOfStream: false);
                if (read != size || (size > 0 && RandomAccess.Read(other, b, position) < size) || !a[..size].SequenceEqual(b[..size])) return false;
                if (size < Block) return true;
                progress(position + size);
            }
        }
        finally { NativeMemory.AlignedFree(memory); }
    }

    private static SafeFileHandle Open(string path, FileOptions options) =>
        File.OpenHandle(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, options);
}
