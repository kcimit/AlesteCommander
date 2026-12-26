using System.Security.Cryptography;

namespace AlesteLink.Core;

/// <summary>What copying whole directories needs from the PC as well as from the phone.</summary>
public interface ISide
{
    IEnumerable<Entry> List(string path);
    void MakeDirectory(string path);
    void SetDate(string path, DateTime modifiedUtc);
    /// <summary>SHA-256 of the first bytes, or of all of it.</summary>
    byte[] Hash(string path, long length = -1);
}

/// <summary>The files that a phone offers. Only what is below the roots can be reached.</summary>
public sealed class FileStore(IReadOnlyDictionary<string, string> roots) : ISide
{
    private const string PartStart = ".aleste-link-", PartEnd = ".part";

    /// <summary>Unfinished copies have names of their own, which are never shown.</summary>
    private static bool IsPart(string name) => name.StartsWith(PartStart, StringComparison.Ordinal) && name.EndsWith(PartEnd, StringComparison.Ordinal);

    internal static string Checked(string name) =>
        name is "" or "." or ".." || name.AsSpan().IndexOfAny('/', '\0') >= 0 || OperatingSystem.IsWindows() && (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name[^1] is '.' or ' ') || IsPart(name)
            ? throw new LinkException(Problem.Denied, $"This name cannot be used: {name}")
            : name;

    /// <summary>The real path. A storage itself is only allowed where nothing happens to it.</summary>
    public string Resolve(string path, bool mayBeRoot = false)
    {
        string[] names = path.Split('/');
        if (!roots.TryGetValue(names[0], out string? root)) throw new LinkException(Problem.NotFound, $"There is no such storage: {names[0]}");
        if (names.Length == 1 && !mayBeRoot) throw new LinkException(Problem.Denied, "This cannot be done with a whole storage.");
        return names.Skip(1).Aggregate(root, (real, name) => Path.Combine(real, Checked(name)));
    }

    public IEnumerable<Entry> List(string path)
    {
        if (path == "")
        {
            foreach (string name in roots.Keys) yield return new Entry(name, name, true, 0, null);
            yield break;
        }
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (FileSystemInfo info in new DirectoryInfo(Resolve(path, mayBeRoot: true)).EnumerateFileSystemInfos("*", options))
            if (!IsPart(info.Name)) yield return EntryOf(info, $"{path}/{info.Name}");
    }

    private static Entry EntryOf(FileSystemInfo info, string path) => new(path, info.Name, info is DirectoryInfo, info is FileInfo file ? file.Length : 0, info.LastWriteTimeUtc,
        // Files that are only in a cloud have the attribute as well, but no target.
        info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is not null);

    public Entry? Get(string path)
    {
        string real = Resolve(path, mayBeRoot: true);
        if (!path.Contains('/')) return new Entry(path, path, true, 0, null);
        return Directory.Exists(real) ? EntryOf(new DirectoryInfo(real), path) : File.Exists(real) ? EntryOf(new FileInfo(real), path) : null;
    }

    private static bool Exists(string real) => File.Exists(real) || Directory.Exists(real);

    private static void MustBeFree(string real)
    {
        if (Exists(real)) throw new LinkException(Problem.Exists, $"This exists already: {Path.GetFileName(real)}");
    }

    /// <summary>A file may only be replaced as long as it is the one that was compared.</summary>
    private static void MayReplace(string real, Entry? replaces)
    {
        if (replaces is null || Directory.Exists(real)) MustBeFree(real);
        else if (File.Exists(real) && EntryOf(new FileInfo(real), "") is var now && !(now.Size == replaces.Size && now.HasDateOf(replaces)))
            throw new LinkException(Problem.Exists, $"This has changed meanwhile and stays: {Path.GetFileName(real)}");
    }

    public void SetDate(string path, DateTime modifiedUtc) => File.SetLastWriteTimeUtc(Resolve(path), modifiedUtc);

    public byte[] Hash(string path, long length = -1)
    {
        using FileStream file = OpenRead(path);
        return Hash(file, length < 0 ? file.Length : length);
    }

    public void MakeDirectory(string path)
    {
        string real = Resolve(path);
        MustBeFree(real);
        Directory.CreateDirectory(real);
    }

    /// <returns>The old and the new real path.</returns>
    public (string Old, string New) Rename(string path, string name)
    {
        string real = Resolve(path), target = Path.Combine(Path.GetDirectoryName(real)!, Checked(name));
        // The storage of a phone does not tell upper from lower case, so a file that only changes that is in its own way.
        if (!real.Equals(target, StringComparison.OrdinalIgnoreCase)) MustBeFree(target);
        if (Directory.Exists(real)) Directory.Move(real, target);
        else File.Move(real, target, overwrite: false);
        return (real, target);
    }

    /// <summary>A directory has to be empty.</summary>
    public string Delete(string path)
    {
        string real = Resolve(path);
        if (Directory.Exists(real)) Directory.Delete(real, recursive: false);
        else if (File.Exists(real)) File.Delete(real);
        else throw new LinkException(Problem.NotFound, $"This is gone: {path}");
        return real;
    }

    public long FreeSpace(string path) => new DriveInfo(Resolve(path, mayBeRoot: true)).AvailableFreeSpace;

    public FileStream OpenRead(string path) => new(Resolve(path), FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.SequentialScan);

    /// <summary>
    /// Opens the unfinished copy of a file, or makes it. Its name says which file it is, down to size and date, so that a copy is only continued with the same file.
    /// </summary>
    public (FileStream Part, string Real) OpenPart(string directory, string name, long size, long modified, Entry? replaces = null)
    {
        string real = Resolve($"{directory}/{name}");
        MayReplace(real, replaces);
        string key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{name}\0{size}\0{modified}")), 0, 12);
        var part = new FileStream(Path.Combine(Path.GetDirectoryName(real)!, PartStart + key + PartEnd), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
        if (part.Length > size) part.SetLength(0);
        return (part, real);
    }

    /// <summary>Gives a complete copy its real name.</summary>
    public static void Finish(FileStream part, string real, DateTime? modifiedUtc, Entry? replaces = null)
    {
        part.Flush(flushToDisk: true);
        part.Dispose();
        if (modifiedUtc is { } modified) File.SetLastWriteTimeUtc(part.Name, modified);
        MayReplace(real, replaces);
        File.Move(part.Name, real, overwrite: replaces is not null);
    }

    /// <summary>The hash of the first bytes of a file.</summary>
    public static byte[] Hash(Stream file, long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1 << 20];
        while (length > 0)
        {
            int count = file.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
            if (count == 0) throw new EndOfStreamException("The file has become shorter.");
            hash.AppendData(buffer, 0, count);
            length -= count;
        }
        return hash.GetHashAndReset();
    }
}
