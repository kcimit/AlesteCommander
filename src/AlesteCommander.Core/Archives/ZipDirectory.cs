using System.Buffers.Binary;
using System.IO;

namespace AlesteCommander.Core.Archives;

/// <summary>
/// The table of contents of a zip file, as it is stored. .NET keeps everything that it adds to an existing archive in memory, and can hold 2 GB of it.
/// So large files are written behind the entries that are there, as if the archive were new, and only the two tables are put together here.
/// The entries themselves are not looked at, so nothing about them can get lost.
/// </summary>
internal sealed class ZipDirectory
{
    private const uint EndSignature = 0x06054B50, End64Signature = 0x06064B50, Locator64Signature = 0x07064B50, EntrySignature = 0x02014B50, InExtraField = uint.MaxValue;
    private const int EntrySize = 46, PackedSize = 20, FullSize = 24, NameLength = 28, ExtraLength = 30, CommentLength = 32, HeaderOffset = 42;

    /// <summary>Where the table begins, which is also the end of the entries.</summary>
    public long Start { get; private init; }
    public List<byte[]> Records { get; } = [];
    private byte[] _comment = [];

    /// <summary>Null when the archive is damaged, or built in a way that is not understood here.</summary>
    public static ZipDirectory? Read(FileStream file)
    {
        if (ZipNames.FindDirectory(file) is not var (start, declared, data, comment)) return null;
        // Something was put before the archive without telling it, such as a program that extracts it.
        if (start != declared) return null;
        var directory = new ZipDirectory { Start = start, _comment = comment };
        for (int at = 0; at < data.Length;)
        {
            if (data.Length - at < EntrySize || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at)) != EntrySignature) return null;
            int size = EntrySize + Short(data, at + NameLength) + Short(data, at + ExtraLength) + Short(data, at + CommentLength);
            if (size > data.Length - at) return null;
            byte[] record = data[at..(at + size)];
            if (OffsetField(record) is not { } field || Offset(record, field) >= start) return null;
            directory.Records.Add(record);
            at += size;
        }
        return directory;
    }

    /// <summary>Makes one archive of an old one and what was written behind it, which has a table of its own at the end of the file.</summary>
    /// <param name="removed">Entries of the old archive that go.</param>
    /// <param name="progress">Called again and again with the bytes that were moved and those that have to be, the first time with none done. May throw to stop.</param>
    public static void Join(FileStream file, ZipDirectory old, IReadOnlySet<int> removed, Action<long, long> progress)
    {
        ZipDirectory added = Read(file) ?? throw new InvalidDataException("The archive could not be read again after writing.");
        Rewrite(file, old, removed, added.Records, added.Start, progress);
    }

    /// <summary>Takes entries out of an archive. The others are moved together, without unpacking or loading them.</summary>
    public static void Remove(FileStream file, ZipDirectory old, IReadOnlySet<int> removed, Action<long, long> progress) => Rewrite(file, old, removed, [], old.Start, progress);

    private static void Rewrite(FileStream file, ZipDirectory old, IReadOnlySet<int> removed, List<byte[]> added, long end, Action<long, long> progress)
    {
        List<byte[]> kept = [.. old.Records.Where((_, i) => !removed.Contains(i)), .. added];
        if (removed.Count > 0) end = CloseGaps(file, kept, [.. old.Records, .. added], end, progress);
        file.SetLength(end);
        file.Position = end;
        foreach (byte[] record in kept) file.Write(record);
        WriteEnd(file, end, file.Position - end, kept.Count, old._comment);
    }

    /// <summary>Moves the entries that stay to where removed ones have been, and returns their new end.</summary>
    private static long CloseGaps(FileStream file, List<byte[]> kept, List<byte[]> all, long end, Action<long, long> progress)
    {
        // An entry reaches up to the next one. That way it does not matter what stands between them.
        long[] starts = [.. all.Select(Offset).Distinct().Order(), end];
        ILookup<long, byte[]> records = kept.ToLookup(Offset);
        // What stands before the first gap stays where it is.
        int gap = Array.FindIndex(starts, s => !records.Contains(s));
        var entries = Enumerable.Range(gap, starts.Length - 1 - gap).Where(i => records.Contains(starts[i])).Select(i => (Start: starts[i], Length: starts[i + 1] - starts[i])).ToList();
        long target = starts[gap], moved = 0, total = entries.Sum(e => e.Length);
        progress(0, total);
        byte[] buffer = new byte[1 << 20];
        foreach (var (start, length) in entries)
        {
            for (long done = 0; done < length;)
            {
                int count = (int)Math.Min(buffer.Length, length - done);
                file.Position = start + done;
                file.ReadExactly(buffer, 0, count);
                file.Position = target + done;
                file.Write(buffer, 0, count);
                done += count;
                progress(moved += count, total);
            }
            foreach (byte[] record in records[start]) SetOffset(record, target);
            target += length;
        }
        return target;
    }

    private static void WriteEnd(FileStream file, long start, long size, int count, byte[] comment)
    {
        long end = file.Position;
        if (count >= ushort.MaxValue || start >= uint.MaxValue || size >= uint.MaxValue)
        {
            const int size64 = 56, uncounted = 12, version = 45;
            byte[] end64 = new byte[size64 + 20];
            Span<byte> locator = end64.AsSpan(size64);
            BinaryPrimitives.WriteUInt32LittleEndian(end64, End64Signature);
            BinaryPrimitives.WriteInt64LittleEndian(end64.AsSpan(4), size64 - uncounted);
            BinaryPrimitives.WriteUInt16LittleEndian(end64.AsSpan(12), version);
            BinaryPrimitives.WriteUInt16LittleEndian(end64.AsSpan(14), version);
            BinaryPrimitives.WriteInt64LittleEndian(end64.AsSpan(24), count);
            BinaryPrimitives.WriteInt64LittleEndian(end64.AsSpan(32), count);
            BinaryPrimitives.WriteInt64LittleEndian(end64.AsSpan(40), size);
            BinaryPrimitives.WriteInt64LittleEndian(end64.AsSpan(48), start);
            BinaryPrimitives.WriteUInt32LittleEndian(locator, Locator64Signature);
            BinaryPrimitives.WriteInt64LittleEndian(locator[8..], end);
            BinaryPrimitives.WriteUInt32LittleEndian(locator[16..], 1); // the only part
            file.Write(end64);
        }
        byte[] record = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(record, EndSignature);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(8), (ushort)Math.Min(count, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(10), (ushort)Math.Min(count, ushort.MaxValue));
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(12), (uint)Math.Min(size, uint.MaxValue));
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(16), (uint)Math.Min(start, uint.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(20), (ushort)comment.Length);
        file.Write(record);
        file.Write(comment);
    }

    // ---------------------------------------------------------------- where an entry begins

    private static long Offset(byte[] record) => Offset(record, OffsetField(record)!.Value);

    private static long Offset(byte[] record, (int At, bool IsLong) field) =>
        field.IsLong ? BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(field.At)) : BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(field.At));

    /// <summary>Entries only move forward in the file, so a small number stays one.</summary>
    private static void SetOffset(byte[] record, long offset)
    {
        var (at, isLong) = OffsetField(record)!.Value;
        if (isLong) BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(at), offset);
        else BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(at), (uint)offset);
    }

    /// <summary>Beyond 4 GB, the number stands in an extra field, behind the sizes that do not fit either. Null when it is missing there.</summary>
    private static (int At, bool IsLong)? OffsetField(byte[] record)
    {
        if (Int(record, HeaderOffset) != InExtraField) return (HeaderOffset, false);
        const ushort zip64 = 1;
        int at = EntrySize + Short(record, NameLength), end = at + Short(record, ExtraLength);
        while (end - at >= 4)
        {
            int size = Short(record, at + 2), before = (Int(record, FullSize) == InExtraField ? 8 : 0) + (Int(record, PackedSize) == InExtraField ? 8 : 0);
            if (Short(record, at) == zip64) return size >= before + 8 && at + 4 + size <= end ? (at + 4 + before, true) : null;
            at += 4 + size;
        }
        return null;
    }

    private static uint Int(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));
    private static int Short(byte[] data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));
}
