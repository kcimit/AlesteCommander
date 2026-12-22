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

    private static SafeFileHandle Open(string path, FileOptions options) =>
        File.OpenHandle(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, options);
}
