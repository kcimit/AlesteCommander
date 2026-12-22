using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Core.Archives;

public sealed class ArchiveException(string message, bool needsPassword = false) : IOException(message)
{
    public bool NeedsPassword { get; } = needsPassword;
    /// <summary>The data of one entry could not be read. The others may still be good.</summary>
    public bool IsOneEntry { get; init; }
}

/// <summary>
/// Reads and writes archives through archiveint.dll, the libarchive build that ships with Windows 11
/// (Explorer and tar.exe use the same file), so no archiver has to be bundled.
/// </summary>
public static unsafe partial class LibArchive
{
    private const string Dll = "archiveint.dll";
    private const int Ok = 0, Eof = 1, Warn = -20, Fatal = -30;
    private const ushort TypeMask = 0xF000, TypeDirectory = 0x4000, TypeFile = 0x8000;
    private const int FormatMask = 0xFF0000, FormatZip = 0x50000;

    [LibraryImport(Dll)] private static partial nint archive_read_new();
    [LibraryImport(Dll)] private static partial int archive_read_support_filter_all(nint a);
    [LibraryImport(Dll)] private static partial int archive_read_support_format_all(nint a);
    [LibraryImport(Dll)] private static partial int archive_read_support_format_raw(nint a);
    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)] private static partial int archive_read_add_passphrase(nint a, string phrase);
    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)] private static partial int archive_read_set_options(nint a, string options);
    [LibraryImport(Dll)] private static partial int archive_format(nint a);
    [LibraryImport(Dll)] private static partial int archive_read_next_header(nint a, out nint entry);
    [LibraryImport(Dll)] private static partial nint archive_read_data(nint a, byte* buffer, nuint size);
    [LibraryImport(Dll)] private static partial int archive_read_free(nint a);
    [LibraryImport(Dll)] private static partial nint archive_error_string(nint a);

    [LibraryImport(Dll)] private static partial nint archive_entry_new();
    [LibraryImport(Dll)] private static partial void archive_entry_free(nint e);
    [LibraryImport(Dll)] private static partial nint archive_entry_pathname_w(nint e);
    [LibraryImport(Dll)] private static partial nint archive_entry_pathname_utf8(nint e);
    [LibraryImport(Dll)] private static partial nint archive_entry_pathname(nint e);
    [LibraryImport(Dll)] private static partial nint archive_entry_hardlink_w(nint e);
    [LibraryImport(Dll)] private static partial nint archive_entry_hardlink_utf8(nint e);
    [LibraryImport(Dll)] private static partial nint archive_entry_symlink_w(nint e);
    [LibraryImport(Dll)] private static partial nint archive_entry_symlink_utf8(nint e);
    [LibraryImport(Dll)] private static partial long archive_entry_size(nint e);
    [LibraryImport(Dll)] private static partial long archive_entry_mtime(nint e);
    [LibraryImport(Dll)] private static partial ushort archive_entry_filetype(nint e);
    [LibraryImport(Dll)] private static partial int archive_entry_is_encrypted(nint e);
    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf16)] private static partial void archive_entry_copy_pathname_w(nint e, string path);
    [LibraryImport(Dll)] private static partial void archive_entry_set_size(nint e, long size);
    [LibraryImport(Dll)] private static partial void archive_entry_set_filetype(nint e, uint type);
    [LibraryImport(Dll)] private static partial void archive_entry_set_perm(nint e, ushort perm);
    [LibraryImport(Dll)] private static partial void archive_entry_set_mtime(nint e, long seconds, int nanoseconds);

    [LibraryImport(Dll)] private static partial nint archive_write_new();
    [LibraryImport(Dll)] private static partial int archive_write_set_format_7zip(nint a);
    [LibraryImport(Dll)] private static partial int archive_write_set_format_pax_restricted(nint a);
    [LibraryImport(Dll)] private static partial int archive_write_add_filter_gzip(nint a);
    [LibraryImport(Dll)] private static partial int archive_write_add_filter_xz(nint a);
    [LibraryImport(Dll)] private static partial int archive_write_add_filter_zstd(nint a);
    [LibraryImport(Dll)] private static partial int archive_write_header(nint a, nint entry);
    [LibraryImport(Dll)] private static partial nint archive_write_data(nint a, byte* buffer, nuint size);
    [LibraryImport(Dll)] private static partial int archive_write_close(nint a);
    [LibraryImport(Dll)] private static partial int archive_write_free(nint a);

    private static string Error(nint a) =>
        Marshal.PtrToStringUTF8(archive_error_string(a)) is { Length: > 0 } text ? text : "Unknown archive error";

    /// <param name="entry">When the data of an entry could not be read.</param>
    private static ArchiveException Fail(nint a, string path, ArchiveStream stream, ArchiveEntry? entry = null)
    {
        path = entry?.Path ?? path;
        if (stream.Error is { } cause) return new ArchiveException($"{cause.Message.TrimEnd('.')}: {path}") { IsOneEntry = entry is not null };
        string text = Error(a);
        // The library decrypts ZIP only. For RAR and 7z no password would ever be right, so asking for one makes no sense.
        if (text.Contains("crypt", StringComparison.OrdinalIgnoreCase) && text.Contains("support", StringComparison.OrdinalIgnoreCase))
            return new ArchiveException($"This archive is protected with a password, and only ZIP archives can be decrypted here: {path}");
        bool password = entry is { IsEncrypted: true } || text.Contains("passphrase", StringComparison.OrdinalIgnoreCase)
            || text.Contains("encrypted", StringComparison.OrdinalIgnoreCase);
        return new ArchiveException($"{text}: {path}", password) { IsOneEntry = entry is not null };
    }

    private static nint Open(string archive, string? password, ArchiveStream stream)
    {
        nint a = archive_read_new();
        archive_read_support_filter_all(a);
        archive_read_support_format_all(a);
        // A single compressed file (notes.txt.gz) is not an archive format, "raw" exposes its contents.
        if (Path.GetExtension(archive).ToLowerInvariant() is ".gz" or ".bz2" or ".xz" or ".zst" or ".lzma")
            archive_read_support_format_raw(a);
        // Without this the library takes names from older zip files for ANSI.
        archive_read_set_options(a, "zip:hdrcharset=CP" + TextEncoding.Oem.CodePage);
        if (!string.IsNullOrEmpty(password)) archive_read_add_passphrase(a, password);
        if (stream.OpenRead(a) == Ok) return a;
        var error = Fail(a, archive, stream);
        archive_read_free(a);
        throw error;
    }

    /// <summary>The path of an entry as it is shown: with backslashes, and without those at the ends or a leading ".\".</summary>
    internal static string Clean(string path)
    {
        path = path.Replace('/', '\\').Trim('\\');
        return path.StartsWith(@".\", StringComparison.Ordinal) ? path[2..] : path;
    }

    /// <param name="names">Better names for those the library misreads, or null.</param>
    private static ArchiveEntry ToEntry(nint e, string archive, Dictionary<string, string>? names)
    {
        nint wide = archive_entry_pathname_w(e);
        string path = (wide != 0 ? Marshal.PtrToStringUni(wide)
            : archive_entry_pathname_utf8(e) is var utf and not 0 ? Marshal.PtrToStringUTF8(utf)
            : Marshal.PtrToStringAnsi(archive_entry_pathname(e))) ?? "";
        path = names?.GetValueOrDefault(path) ?? path;
        ushort type = (ushort)(archive_entry_filetype(e) & TypeMask);
        bool directory = type == TypeDirectory || path.EndsWith('/');
        path = Clean(path);
        if (path == "data" && type == TypeFile && archive_entry_mtime(e) == 0) path = Path.GetFileNameWithoutExtension(archive);
        long seconds = archive_entry_mtime(e);
        DateTime modified = seconds is > 0 and < 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : new DateTime(Math.Max(NativeFind.Get(archive)?.ModifiedUtcTicks ?? 0, NativeFind.FirstTime), DateTimeKind.Utc);
        string? link = directory ? null : LinkTarget(e, path);
        return new ArchiveEntry(path, directory, directory || link is not null ? 0 : archive_entry_size(e), modified, archive_entry_is_encrypted(e) != 0, link);
    }

    private static string? LinkTarget(nint e, string path)
    {
        static string? Text(nint wide, nint utf8) => wide != 0 ? Marshal.PtrToStringUni(wide) : utf8 != 0 ? Marshal.PtrToStringUTF8(utf8) : null;

        // Some formats store the data with the second name of a file. That one needs no other entry.
        if (Text(archive_entry_hardlink_w(e), archive_entry_hardlink_utf8(e)) is { Length: > 0 } other) return archive_entry_size(e) > 0 ? null : Clean(other);
        if (Text(archive_entry_symlink_w(e), archive_entry_symlink_utf8(e)) is not { Length: > 0 } target) return null;

        // Symbolic links are relative to their own directory. One that leaves the archive keeps its text, which is no path in here.
        if (target.StartsWith('/')) return target;
        var parts = path.Split('\\').SkipLast(1).ToList();
        foreach (string part in target.Replace('\\', '/').Split('/'))
        {
            if (part is "" or ".") continue;
            if (part != "..") { parts.Add(part); continue; }
            if (parts.Count == 0) return target;
            parts.RemoveAt(parts.Count - 1);
        }
        return string.Join('\\', parts);
    }

    public static List<ArchiveEntry> List(string archive, CancellationToken ct = default, string? password = null)
    {
        var entries = new List<ArchiveEntry>();
        Read(archive, password, ct, (entry, _) => entries.Add(entry));
        return entries;
    }

    /// <summary>Reads the data of the current entry. Returns 0 at its end.</summary>
    public delegate int DataReader(Span<byte> buffer);

    /// <summary>Visits every entry in archive order. Entries whose data is not read are skipped.</summary>
    /// <param name="visit">May go on after a damaged entry, when it catches the error.</param>
    public static void Read(string archive, string? password, CancellationToken ct, Action<ArchiveEntry, DataReader> visit)
    {
        int done = 0;
        while (!ReadFrom(ref done, archive, password, ct, visit)) { }
    }

    /// <summary>
    /// After some errors the library reads nothing more. False then: it has to begin again and pass over what was visited.
    /// That helps where it need not unpack that, as in zip files. Elsewhere it stops at the damage again, which ends the reading.
    /// </summary>
    /// <param name="done">How many entries have been visited.</param>
    private static bool ReadFrom(ref int done, string archive, string? password, CancellationToken ct, Action<ArchiveEntry, DataReader> visit)
    {
        using var stream = new ArchiveStream(archive, write: false);
        nint a = Open(archive, password, stream);
        bool isLost = false;
        Dictionary<string, string>? names = null;
        try
        {
            for (int position = 0; ; position++)
            {
                ct.ThrowIfCancellationRequested();
                int code = archive_read_next_header(a, out nint e);
                if (code == Eof) return true;
                if (code < Warn) throw Fail(a, archive, stream);
                if (position == 0 && (archive_format(a) & FormatMask) == FormatZip) names = MisreadNames(archive);
                if (position < done) continue;
                ArchiveEntry entry = ToEntry(e, archive, names);
                done = position + 1;
                if (entry.Path.Length == 0 || entry.Path == ".") continue;
                visit(entry, buffer =>
                {
                    ct.ThrowIfCancellationRequested();
                    fixed (byte* p = buffer)
                    {
                        nint read = archive_read_data(a, p, (nuint)buffer.Length);
                        if (read >= 0) return (int)read;
                        isLost |= read <= Fatal;
                        throw Fail(a, archive, stream, entry);
                    }
                });
                if (isLost) return false;
            }
        }
        finally
        {
            archive_read_free(a);
        }
    }

    private static Dictionary<string, string>? MisreadNames(string archive)
    {
        Dictionary<string, string>? result = null;
        foreach (ZipNames.Name name in ZipNames.Read(archive) ?? [])
            if (name.Text != name.AsRead) (result ??= [])[name.AsRead] = name.Text;
        return result;
    }

    public sealed class Writer : IDisposable
    {
        private readonly string _path;
        private readonly ArchiveStream _stream;
        private nint _archive;

        public Writer(string path, string format)
        {
            _path = path;
            _stream = new ArchiveStream(path, write: true);
            _archive = archive_write_new();
            int code = format switch
            {
                "7z" => archive_write_set_format_7zip(_archive),
                _ => archive_write_set_format_pax_restricted(_archive),
            };
            if (code >= Warn) code = format switch
            {
                "tar.gz" => archive_write_add_filter_gzip(_archive),
                "tar.xz" => archive_write_add_filter_xz(_archive),
                "tar.zst" => archive_write_add_filter_zstd(_archive),
                _ => Ok,
            };
            if (code >= Warn) code = _stream.OpenWrite(_archive);
            if (code >= Warn) return;
            var error = Fail(_archive, path, _stream);
            Dispose();
            throw error;
        }

        public void Add(string entryPath, bool isDirectory, DateTime modifiedUtc, Stream? content, Action<int>? progress)
        {
            nint e = archive_entry_new();
            try
            {
                archive_entry_copy_pathname_w(e, entryPath.Replace('\\', '/') + (isDirectory ? "/" : ""));
                archive_entry_set_filetype(e, isDirectory ? TypeDirectory : TypeFile);
                archive_entry_set_perm(e, (ushort)(isDirectory ? 0x1ED : 0x1A4)); // 755, 644
                archive_entry_set_size(e, content?.Length ?? 0);
                archive_entry_set_mtime(e, new DateTimeOffset(modifiedUtc, TimeSpan.Zero).ToUnixTimeSeconds(), 0);
                if (archive_write_header(_archive, e) < Warn) throw Fail(_archive, _path, _stream);
                if (content is null) return;
                byte[] buffer = new byte[1 << 18];
                int read;
                while ((read = content.Read(buffer)) > 0)
                {
                    fixed (byte* p = buffer)
                        if (archive_write_data(_archive, p, (nuint)read) < 0) throw Fail(_archive, _path, _stream);
                    progress?.Invoke(read);
                }
            }
            finally
            {
                archive_entry_free(e);
            }
        }

        public void Finish()
        {
            if (archive_write_close(_archive) < Warn) throw Fail(_archive, _path, _stream);
            _stream.Flush();
        }

        public void Dispose()
        {
            if (_archive == 0) return;
            archive_write_free(_archive);
            _archive = 0;
            _stream.Dispose();
        }
    }

    /// <summary>
    /// Turns a path from an archive into one that is safe below the target directory: no drive, no "..",
    /// no stream or device names. Returns null when nothing usable is left.
    /// </summary>
    public static string? SafeRelativePath(string entryPath)
    {
        var parts = new List<string>();
        foreach (string raw in entryPath.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw == ".") continue;
            if (raw == "..") return null;
            var part = new StringBuilder(raw);
            foreach (char c in Path.GetInvalidFileNameChars()) part.Replace(c, '_');
            string name = part.ToString().TrimEnd(' ', '.');
            if (name.Length == 0) name = "_";
            string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsAsciiDigit(stem[3])))
                name = "_" + name;
            parts.Add(name);
        }
        return parts.Count == 0 ? null : string.Join('\\', parts);
    }
}
