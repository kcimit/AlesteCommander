using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Core.Archives;

/// <summary>
/// The names in a zip file. Old programs wrote them in the OEM code page, others in UTF-8 without saying so, and .NET and libarchive
/// each guess differently. Listing an archive and changing it must agree on the names, so both take them from here.
/// </summary>
internal static class ZipNames
{
    private const uint EndSignature = 0x06054B50, End64Signature = 0x06064B50, Locator64Signature = 0x07064B50, EntrySignature = 0x02014B50;
    private const int EndSize = 22, End64Size = 56, Locator64Size = 20, EntrySize = 46, LargestDirectory = 1 << 28;
    private const ushort Utf8Flag = 0x800, UnicodePathField = 0x7075;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <param name="AsRead">What libarchive makes of the name when it is told to use the OEM code page.</param>
    public sealed record Name(string Text, string AsRead);

    /// <summary>The entries of an opened archive with their paths as the listing shows them.</summary>
    /// <param name="file">A file with the same contents. The opened one may be locked.</param>
    public static List<(ZipArchiveEntry Entry, string Path)> Entries(ZipArchive zip, string file)
    {
        var entries = zip.Entries.ToList();
        var names = Read(file);
        if (names?.Count != entries.Count) names = null;
        return entries.Select((entry, i) => (entry, LibArchive.Clean(names?[i].Text ?? entry.FullName))).ToList();
    }

    /// <summary>All names in the order of the table of contents, which .NET keeps as well. Null when it cannot be read.</summary>
    public static List<Name>? Read(string archive)
    {
        try
        {
            using var file = new FileStream(PathUtil.Extended(archive), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            return FindDirectory(file) is { } directory ? Parse(directory.Data) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The table of contents, where it begins, where it should begin according to the archive, and the comment of the archive.</summary>
    internal static (long Start, long Declared, byte[] Data, byte[] Comment)? FindDirectory(FileStream file)
    {
        // The end record is followed by a comment of up to 64 KB.
        byte[] tail = new byte[Math.Min(file.Length, EndSize + ushort.MaxValue + Locator64Size)];
        ReadAt(file, file.Length - tail.Length, tail);
        int at = tail.Length - EndSize;
        while (at >= 0 && (Int32(tail, at) != EndSignature || at + EndSize + Int16(tail, at + 20) > tail.Length)) at--;
        if (at < 0) return null;

        long end = file.Length - tail.Length + at, size = Int32(tail, at + 12), declared = Int32(tail, at + 16);
        if (at >= Locator64Size && Int32(tail, at - Locator64Size) == Locator64Signature)
        {
            byte[] end64 = new byte[End64Size];
            long position = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(at - Locator64Size + 8));
            if (position < 0 || position > file.Length - End64Size) return null;
            ReadAt(file, position, end64);
            if (Int32(end64, 0) != End64Signature) return null;
            (end, size, declared) = (position, BinaryPrimitives.ReadInt64LittleEndian(end64.AsSpan(40)), BinaryPrimitives.ReadInt64LittleEndian(end64.AsSpan(48)));
        }
        if (size < 0 || size > Math.Min(end, LargestDirectory)) return null;
        byte[] directory = new byte[size];
        ReadAt(file, end - size, directory);
        return (end - size, declared, directory, tail.AsSpan(at + EndSize, Int16(tail, at + 20)).ToArray());
    }

    private static List<Name>? Parse(byte[] data)
    {
        var names = new List<Name>();
        for (int at = 0; at < data.Length;)
        {
            if (data.Length - at < EntrySize || Int32(data, at) != EntrySignature) return names;
            int name = Int16(data, at + 28), extra = Int16(data, at + 30), next = at + EntrySize + name + extra + Int16(data, at + 32);
            if (next > data.Length) return null;
            names.Add(Decode(data.AsSpan(at + EntrySize, name), data.AsSpan(at + EntrySize + name, extra), (Int16(data, at + 8) & Utf8Flag) != 0));
            at = next;
        }
        return names;
    }

    private static Name Decode(ReadOnlySpan<byte> name, ReadOnlySpan<byte> extra, bool isUtf8)
    {
        if (isUtf8) return Same(Encoding.UTF8.GetString(name));
        // WinRAR and Info-ZIP add the real name when the code page has no signs for it. It only counts while it belongs to the other one.
        while (extra.Length >= 4)
        {
            int size = BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
            if (size > extra.Length - 4) break;
            ReadOnlySpan<byte> field = extra.Slice(4, size);
            if (BinaryPrimitives.ReadUInt16LittleEndian(extra) == UnicodePathField && size > 5 && field[0] == 1
                && BinaryPrimitives.ReadUInt32LittleEndian(field[1..]) == Checksum(name)) return Same(Encoding.UTF8.GetString(field[5..]));
            extra = extra[(4 + size)..];
        }
        string oem = TextEncoding.Oem.GetString(name);
        if (!name.ContainsAnyExceptInRange((byte)0, (byte)0x7F)) return Same(oem);
        try { return new Name(StrictUtf8.GetString(name), oem); }
        catch (DecoderFallbackException) { return Same(oem); }

        static Name Same(string text) => new(text, text);
    }

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return ~crc;
    }

    private static void ReadAt(FileStream file, long position, byte[] buffer)
    {
        file.Position = position;
        file.ReadExactly(buffer);
    }

    private static uint Int32(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));
    private static int Int16(byte[] data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));
}
