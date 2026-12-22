using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AlesteCommander.Core.Search;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Core.Files;

public enum ChecksumKind { Sha256, Sha512, Sha384, Sha1, Md5, Crc32 }

/// <param name="Path">Where the file is expected.</param>
/// <param name="IsElsewhere">It lies on another computer than the list. A list can be made up, and must not connect to anything by itself. Links on the way are not known here.</param>
/// <param name="From">The directory of the list. Null for a file that the user has chosen.</param>
public sealed record ChecksumEntry(string Name, string Path, string Hash, ChecksumKind Kind, bool IsElsewhere = false, string? From = null);

/// <summary>The contents of a file such as SHA256SUMS or photos.sfv.</summary>
/// <param name="NotUnderstood">Number of lines that are neither a checksum nor a comment.</param>
public sealed record ChecksumList(IReadOnlyList<ChecksumEntry> Entries, int NotUnderstood);

/// <summary>Calculates checksums, and reads and writes files with them.</summary>
public static partial class Checksums
{
    /// <summary>In bytes. That is enough for some millions of files; a larger one, which can be made up, would take all memory.</summary>
    internal const long LargestList = 512L << 20;

    /// <summary>In files. A made-up list of very short lines takes twenty times more memory than space on the drive, so the size alone is no limit.</summary>
    internal const int MostEntries = 3_000_000;

    /// <summary>In characters. No path is longer, not even with its checksum.</summary>
    private const int LongestLine = 1 << 16;

    private static readonly (ChecksumKind Kind, string Title, string Extension, int Length)[] Kinds =
    [
        (ChecksumKind.Sha256, "SHA-256", ".sha256", 64), (ChecksumKind.Sha512, "SHA-512", ".sha512", 128), (ChecksumKind.Sha384, "SHA-384", ".sha384", 96),
        (ChecksumKind.Sha1, "SHA-1", ".sha1", 40), (ChecksumKind.Md5, "MD5", ".md5", 32), (ChecksumKind.Crc32, "CRC-32 (sfv)", ".sfv", 8),
    ];

    public static IEnumerable<ChecksumKind> All => Kinds.Select(k => k.Kind);
    public static string Title(ChecksumKind kind) => Kinds.First(k => k.Kind == kind).Title;
    public static string Extension(ChecksumKind kind) => Kinds.First(k => k.Kind == kind).Extension;

    private static ChecksumKind? OfLength(int length) => Kinds.Where(k => k.Length == length).Select(k => (ChecksumKind?)k.Kind).FirstOrDefault();

    [GeneratedRegex(@"\.sfv$|(?:^|[-_.])(?:(?:md5|sha(?:1|256|384|512)?)(?:sums?)?|checksums?)(?:\.txt)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ListName();

    /// <summary>True for "disk.iso.sha256", "photos.sfv", "SHA256SUMS", "md5sum.txt" and the like.</summary>
    public static bool IsList(string fileName) => ListName().IsMatch(fileName);

    // ---------------------------------------------------------------- calculating

    /// <param name="progress">Gets the number of bytes that were read so far. May throw to cancel.</param>
    public static string Of(string path, ChecksumKind kind, Action<long>? progress = null)
    {
        using SafeFileHandle file = File.OpenHandle(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
        using IncrementalHash? hash = kind == ChecksumKind.Crc32 ? null : IncrementalHash.CreateHash(kind switch
        {
            ChecksumKind.Sha512 => HashAlgorithmName.SHA512, ChecksumKind.Sha384 => HashAlgorithmName.SHA384, ChecksumKind.Sha1 => HashAlgorithmName.SHA1,
            ChecksumKind.Md5 => HashAlgorithmName.MD5, _ => HashAlgorithmName.SHA256,
        });
        uint crc = ~0u;
        byte[] buffer = new byte[1 << 20];
        long position = 0;
        for (int read; (read = RandomAccess.Read(file, buffer, position)) > 0;)
        {
            ReadOnlySpan<byte> data = buffer.AsSpan(0, read);
            if (hash is null) crc = Crc(crc, data); else hash.AppendData(data);
            position += read;
            progress?.Invoke(position);
        }
        return hash is null ? (~crc).ToString("x8") : Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Eight tables, so that eight bytes are done at once.</summary>
    private static readonly uint[][] Tables = MakeTables();

    private static uint[][] MakeTables()
    {
        var tables = new uint[8][];
        for (int t = 0; t < 8; t++)
        {
            tables[t] = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint value = t == 0 ? i : tables[t - 1][i];
                if (t == 0) for (int bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? value >> 1 ^ 0xEDB88320 : value >> 1;
                else value = value >> 8 ^ tables[0][value & 0xFF];
                tables[t][i] = value;
            }
        }
        return tables;
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        uint[][] t = Tables;
        for (; data.Length >= 8; data = data[8..])
        {
            uint low = crc ^ BitConverter.ToUInt32(data), high = BitConverter.ToUInt32(data[4..]);
            crc = t[7][low & 0xFF] ^ t[6][low >> 8 & 0xFF] ^ t[5][low >> 16 & 0xFF] ^ t[4][low >> 24] ^ t[3][high & 0xFF] ^ t[2][high >> 8 & 0xFF] ^ t[1][high >> 16 & 0xFF] ^ t[0][high >> 24];
        }
        foreach (byte b in data) crc = crc >> 8 ^ t[0][(crc ^ b) & 0xFF];
        return crc;
    }

    // ---------------------------------------------------------------- files with checksums

    /// <summary>As sha256sum and the like write it, so that Linux understands it as well: with / between directories, and no \r at the end of a name.</summary>
    /// <param name="name">As in <see cref="NameIn"/>.</param>
    public static string Line(string name, string hash, ChecksumKind kind) =>
        kind != ChecksumKind.Crc32 ? $"{hash} *{name.Replace('\\', '/')}\n"
        : (name[0] is ';' or '#' ? @".\" : "") + $"{name} {hash}\r\n"; // at the beginning of a line, these two begin a comment

    /// <summary>The bytes that such a line takes in the file.</summary>
    internal static long LineLength(string name, ChecksumKind kind) => Encoding.UTF8.GetByteCount(name) + Kinds.First(k => k.Kind == kind).Length + 5;

    /// <summary>False for a name with half of a character, as a program leaves it that cuts names in the middle of an emoji. UTF-8 cannot express that.</summary>
    public static bool CanBeWritten(string name) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name)) == name;

    /// <summary>With the usual ending, unless the name is one of a list anyway. Without it, nobody could tell later what the file is.</summary>
    public static string WithExtension(string path, ChecksumKind kind) => IsList(PathUtil.FileName(path)) ? path : path + Extension(kind);

    /// <summary>The name of a file in a list that lies in a directory. What lies elsewhere gets its whole path.</summary>
    public static string NameIn(string directory, string path) => PathUtil.IsInside(path, directory) && !PathUtil.Same(path, directory) ? path[PathUtil.WithSlash(directory).Length..] : path;

    /// <summary>Several lists, which together may name no more files than one alone.</summary>
    public static List<ChecksumList> ReadAll(IEnumerable<string> paths, int most = MostEntries, CancellationToken ct = default)
    {
        var result = new List<ChecksumList>();
        int named = 0;
        foreach (string path in paths)
        {
            result.Add(Read(path, named, most, ct));
            named += result[^1].Entries.Count;
        }
        return result;
    }

    /// <param name="named">Number of files in the lists that were read before and are needed together with this one.</param>
    /// <param name="most">So many files may be named in all of them.</param>
    public static ChecksumList Read(string path, int named = 0, int most = MostEntries, CancellationToken ct = default)
    {
        using FileStream file = new(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        if (file.Length > LargestList) throw new InvalidDataException($"\"{PathUtil.FileName(path)}\" is too large for a list of checksums.");
        Encoding encoding = TextEncoding.Detect(file.SafeFileHandle, out bool open);
        if (open) encoding = TextEncoding.DetectBehind(file.SafeFileHandle, ct);
        using var reader = new StreamReader(file, encoding, detectEncodingFromByteOrderMarks: false);
        return Parse(Lines(reader, ct), path, named, most);
    }

    /// <summary>Of a line that does not end, as a made-up file can have it, only the beginning is kept.</summary>
    private static IEnumerable<string> Lines(TextReader reader, CancellationToken ct)
    {
        var line = new StringBuilder();
        char[] buffer = new char[1 << 15];
        for (int read; (read = reader.Read(buffer, 0, buffer.Length)) > 0;)
        {
            ct.ThrowIfCancellationRequested();
            for (int start = 0, end; start < read; start = end + 1)
            {
                end = Array.IndexOf(buffer, '\n', start, read - start);
                if (line.Length <= LongestLine) line.Append(buffer, start, (end < 0 ? read : end) - start);
                if (end < 0) break;
                yield return line.ToString();
                line.Clear();
            }
        }
        if (line.Length > 0) yield return line.ToString();
    }

    // "* " and "  " between the two are part of the format, so a name may begin with a space.
    [GeneratedRegex(@"^(?<escaped>\\)?(?<hash>[0-9a-f]{32,128}|[0-9a-f]{8})(?: [ *]|[ \t]+\*?)(?<name>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HashFirst();

    [GeneratedRegex(@"^(?:md5|sha-?\d{1,3}|crc-?32)\s*\((?<name>.+)\)\s*=\s*(?<hash>[0-9a-f]{8,128})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Tagged();

    [GeneratedRegex(@"^(?<name>.+?)[ \t]+(?<hash>[0-9a-f]{8})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NameFirst();

    [GeneratedRegex(@"(?<![0-9a-z])(?:[0-9a-f]{128}|[0-9a-f]{96}|[0-9a-f]{64}|[0-9a-f]{40}|[0-9a-f]{32}|[0-9a-f]{8})(?![0-9a-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnyHash();

    /// <param name="path">The list itself: its names are relative to its directory, and a single checksum without a name belongs to the file it is named after.</param>
    internal static ChecksumList Parse(IEnumerable<string> lines, string path, int named = 0, int most = MostEntries)
    {
        string directory = Path.GetDirectoryName(path)!, own = PathUtil.FileName(path);
        if (own.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) own = own[..^4];
        bool nameFirst = own.EndsWith(".sfv", StringComparison.OrdinalIgnoreCase);
        var entries = new List<ChecksumEntry>();
        int notUnderstood = 0;
        foreach (string line in lines.Select(l => l.TrimEnd('\r')))
        {
            if (string.IsNullOrWhiteSpace(line) || line[0] == ';') continue;
            if (line.Length > LongestLine) { notUnderstood++; continue; }
            // Where the name comes first, it can begin with this character. Better a comment too many in the result than a file that nobody misses.
            if (line[0] == '#' && !(nameFirst && NameFirst().IsMatch(line))) continue;
            string name, hash = line.Trim();
            if (hash.All(char.IsAsciiHexDigit)) name = Path.HasExtension(own) ? Path.GetFileNameWithoutExtension(own) : "";
            else
            {
                Match match = nameFirst ? NameFirst().Match(line) : Tagged().Match(line);
                if (!match.Success) match = HashFirst().Match(line);
                if (!match.Success) match = NameFirst().Match(line);
                (name, hash) = (match.Groups["name"].Value, match.Groups["hash"].Value);
                if (match.Groups["escaped"].Success) name = name.Replace(@"\\", @"\");
            }
            if (name.Length == 0 || OfLength(hash.Length) is not { } kind) { notUnderstood++; continue; }
            if (named + entries.Count >= most)
                throw new IOException($"\"{PathUtil.FileName(path)}\"{(named > 0 ? " and the lists before it name" : " names")} too many files: more than {SizeFormat.FormatExact(most)}.");
            entries.Add(Entry(name, directory, hash, kind));
        }
        return new ChecksumList(entries, notUnderstood);
    }

    private static ChecksumEntry Entry(string name, string directory, string hash, ChecksumKind kind)
    {
        string path = PathUtil.Full(name, directory);
        return new ChecksumEntry(name, path, hash.ToLowerInvariant(), kind, PathUtil.IsRemote(path) && PathUtil.Root(path) != PathUtil.Root(directory), directory);
    }

    /// <summary>
    /// For a checksum that was typed or copied from a web page, maybe with other words around it. Of several, the one beside the name of the file counts.
    /// Null when there is none, or when nothing tells which one it is: with that of another file, a good one would look damaged.
    /// </summary>
    /// <param name="anyLength">Also the eight digits of CRC-32, which dates and other numbers have as well.</param>
    public static ChecksumEntry? Find(string text, string path, bool anyLength)
    {
        string name = PathUtil.FileName(path);
        var found = text.Split('\n').SelectMany(line => AnyHash().Matches(line).Where(m => anyLength || m.Length > 8).Select(m => (Hash: m.Value.ToLowerInvariant(), Line: line))).ToList();
        if (found.Where(f => Names(f.Line, f.Hash, name)).ToList() is { Count: > 0 } own) found = own;
        int length = found.Count == 0 ? 0 : found.Max(f => f.Hash.Length);
        return found.Where(f => f.Hash.Length == length).Select(f => f.Hash).Distinct().ToList() is [var hash] ? new ChecksumEntry(name, path, hash, OfLength(hash.Length)!.Value) : null;
    }

    /// <summary>True when a line with a checksum speaks of the file. In a line as a list has it, the whole name counts: "my a.iso" is not "a.iso".</summary>
    private static bool Names(string line, string hash, string name) =>
        Parse([line], @"C:\list").Entries is [var entry] && entry.Hash == hash ? PathUtil.FileName(entry.Path).Equals(name, StringComparison.OrdinalIgnoreCase)
        : Regex.IsMatch(line, $@"(?<![\w.-]){Regex.Escape(name)}(?![\w-]|\.\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Those of the files and directories that no checksum says anything about. For a directory, one of a file in it is enough.</summary>
    public static List<FileItem> WithoutChecksum(IEnumerable<FileItem> items, IEnumerable<ChecksumEntry> entries)
    {
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddNamed(named, entries);
        return [.. items.Where(i => !named.Contains(i.FullPath))];
    }

    /// <summary>Adds the files that have checksums, and all directories above them.</summary>
    public static void AddNamed(HashSet<string> named, IEnumerable<ChecksumEntry> entries)
    {
        foreach (ChecksumEntry entry in entries)
            for (string? path = entry.Path; path is not null && named.Add(path); path = Path.GetDirectoryName(path)) { }
    }
}
