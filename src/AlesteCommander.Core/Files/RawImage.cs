using System.Buffers.Binary;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Core.Files;

/// <param name="Orientation">As in EXIF, 1 to 8. Null when the file itself does not tell; the JPEG may still do.</param>
public sealed record RawPreview(byte[] Jpeg, int Width, int Height, ushort? Orientation);

/// <summary>
/// Camera raw files contain the picture as a finished JPEG beside the sensor data, often in full size. It is there at once,
/// looks as the camera made it, and needs no knowledge of the many raw formats: the largest JPEG in the file is the one.
/// </summary>
public static class RawImage
{
    private const int Block = 1 << 20, HeadSize = 1 << 16, FullSize = 6_000_000;

    private static readonly HashSet<string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        "3fr", "arw", "cr2", "cr3", "crw", "dcr", "dng", "erf", "fff", "iiq", "kdc", "mef", "mos", "mrw", "nef", "nrw",
        "orf", "pef", "raf", "raw", "rw2", "rwl", "sr2", "srf", "srw", "x3f",
    };

    public static bool IsRaw(string path) => Types.Contains(Path.GetExtension(path).TrimStart('.'));

    /// <summary>The largest embedded JPEG, or null when there is none.</summary>
    public static RawPreview? ReadPreview(string path)
    {
        using SafeFileHandle file = File.OpenHandle(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
        byte[] buffer = new byte[Block];
        (long Start, long Data, int Width, int Height) best = default;
        long position = 0;
        while ((position = Find(file, [0xFF, 0xD8, 0xFF], position, buffer)) >= 0)
        {
            var (data, width, height) = ReadHeader(file, position);
            if (data == 0) { position += 2; continue; }
            if ((long)width * height > (long)best.Width * best.Height) best = (position, data, width, height);
            if ((long)width * height >= FullSize) break; // nothing better will follow, and the rest of the file may be 100 MB
            position = data; // thumbnails inside of this JPEG are of no interest
        }
        if (best.Data == 0) return null;

        long end = Find(file, [0xFF, 0xD9], best.Data, buffer);
        byte[] jpeg = new byte[(end < 0 ? RandomAccess.GetLength(file) : end + 2) - best.Start];
        for (int read = 0; read < jpeg.Length;)
        {
            int count = RandomAccess.Read(file, jpeg.AsSpan(read), best.Start + read);
            if (count == 0) break;
            read += count;
        }
        return new RawPreview(jpeg, best.Width, best.Height, ReadOrientation(file));
    }

    private static long Find(SafeFileHandle file, ReadOnlySpan<byte> pattern, long from, byte[] buffer)
    {
        while (true)
        {
            int count = RandomAccess.Read(file, buffer, from);
            if (count < pattern.Length) return -1;
            int at = buffer.AsSpan(0, count).IndexOf(pattern);
            if (at >= 0) return from + at;
            from += count - pattern.Length + 1; // the pattern may lie across two blocks
        }
    }

    /// <summary>Start of the image data and the size, or zeros for anything that is no ordinary JPEG, such as the sensor data of Canon and Adobe.</summary>
    private static (long Data, int Width, int Height) ReadHeader(SafeFileHandle file, long start)
    {
        Span<byte> segment = stackalloc byte[10];
        int width = 0, height = 0;
        long position = start + 2;
        for (int i = 0; i < 100; i++)
        {
            int count = RandomAccess.Read(file, segment, position);
            if (count < 4 || segment[0] != 0xFF) return default;
            int marker = segment[1], length = BinaryPrimitives.ReadUInt16BigEndian(segment[2..]);
            if (marker == 0xFF) { position++; continue; }
            if (length < 2) return default;
            switch (marker)
            {
                case 0xC0 or 0xC1 or 0xC2:
                    if (count < 9 || segment[4] != 8) return default;
                    (height, width) = (BinaryPrimitives.ReadUInt16BigEndian(segment[5..]), BinaryPrimitives.ReadUInt16BigEndian(segment[7..]));
                    break;
                case 0xDA:
                    return width > 0 && height > 0 ? (position + 2 + length, width, height) : default;
                case 0xC4 or 0xDB or 0xDD or 0xFE or (>= 0xE0 and <= 0xEF):
                    break;
                default:
                    return default;
            }
            position += 2 + length;
        }
        return default;
    }

    private static ushort? ReadOrientation(SafeFileHandle file)
    {
        byte[] head = new byte[HeadSize];
        Span<byte> bytes = head.AsSpan(0, RandomAccess.Read(file, head, 0));
        if (bytes.Length < 16) return null;
        // Most formats are TIFF files. Canon's CR3 is built like a video and has the same directory in the box CMT1.
        if (!bytes[4..8].SequenceEqual("ftyp"u8)) return FromDirectory(bytes);
        int box = bytes.IndexOf("CMT1"u8);
        return box < 0 ? null : FromDirectory(bytes[(box + 4)..]);
    }

    private static ushort? FromDirectory(ReadOnlySpan<byte> tiff)
    {
        const int orientation = 0x0112;
        bool little = tiff.StartsWith("II"u8);
        if (!little && !tiff.StartsWith("MM"u8)) return null;
        uint start = Number(tiff, 4, 4);
        if (start > tiff.Length - 2) return null;
        int entries = (int)Number(tiff, (int)start, 2);
        for (int i = 0; i < entries; i++)
        {
            int at = (int)start + 2 + i * 12;
            if (at + 12 > tiff.Length) return null;
            if (Number(tiff, at, 2) == orientation) return (ushort)Number(tiff, at + 8, 2) is >= 1 and <= 8 and var value ? value : null;
        }
        return null;

        uint Number(ReadOnlySpan<byte> data, int at, int size)
        {
            if (at + size > data.Length) return uint.MaxValue;
            data = data[at..];
            return size == 2
                ? little ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data)
                : little ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt32BigEndian(data);
        }
    }
}
