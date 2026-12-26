using System.IO;
using System.IO.Compression;
using AlesteCommander.Core.Archives;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Operations;

/// <summary>An operation that can change a zip file.</summary>
public abstract class ZipOperation : FileReader
{
    /// <summary>The work happens in a temporary file, so a cancelled or failed run leaves the old archive intact.</summary>
    /// <param name="change">Gets the path of a copy of the archive, or of a file that does not exist yet.</param>
    private protected void ChangeZip(string archive, bool exists, Action<string> change)
    {
        string file = PathUtil.Extended(archive), temporary = file + ".~tmp";
        const FileAttributes kept = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
        FileAttributes attributes = exists ? File.GetAttributes(file) & kept : 0;
        if (attributes.HasFlag(FileAttributes.ReadOnly) && !Prompts.MayChangeProtected(this, archive)) throw new OperationCanceledException();
        // An earlier run may have left a write protected copy. A link that has this name would lead the copy elsewhere, even to another computer.
        if (File.Exists(temporary)) File.SetAttributes(temporary, FileAttributes.Normal);
        try
        {
            File.Delete(temporary);
            if (exists)
            {
                long size = new FileInfo(file).Length;
                AddTotals(0, size);
                BeginFile(archive, size);
                FileCopy.Run(file, temporary, 0, done => { ReportFile(Math.Min(done, size)); Checkpoint(); });
                EndFile(0);
                File.SetAttributes(temporary, FileAttributes.Normal); // the copy is as protected as the archive
            }
            change(temporary);
            FileCopy.Flush(temporary);
            if (attributes != 0) File.SetAttributes(file, FileAttributes.Normal);
            try { File.Move(temporary, file, overwrite: true); }
            finally { if (attributes != 0) File.SetAttributes(file, attributes); }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>
    /// What .NET adds to an existing archive takes twice as much memory, and whatever stands behind a removed entry is loaded as well.
    /// For additions and archives from this size on, that is more than it is worth.
    /// </summary>
    internal long LargeZip { get; init; } = 256L << 20;

    /// <summary>The table of contents of an archive, and its entries in the same order. Null when only .NET can deal with it.</summary>
    private protected static (ZipDirectory Directory, List<(ZipArchiveEntry Entry, string Path)> Entries)? Contents(string path)
    {
        using FileStream file = OpenShared(path);
        if (ZipDirectory.Read(file) is not { } directory) return null;
        file.Position = 0;
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var entries = ZipNames.Entries(zip, path);
        return entries.Count != directory.Records.Count ? null : (directory, entries);
    }

    private protected static FileStream OpenShared(string path) =>
        new(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);

    /// <summary>Shows how entries of a large archive move together after others were taken out.</summary>
    private protected void ReportMoved(long done, long total)
    {
        Checkpoint();
        if (done == 0) { AddTotals(0, total); BeginFile(CurrentFile, total); }
        ReportFile(done);
    }
}

/// <summary>Creates an archive, or adds to an existing zip file.</summary>
/// <param name="innerDirectory">Directory inside the archive that receives the items.</param>
public sealed class PackOperation(IReadOnlyList<string> sources, string archive, string format, CompressionLevel level,
    string innerDirectory = "", bool deleteSources = false) : ZipOperation
{
    public static readonly string[] Formats = ["zip", "7z", "tar.gz", "tar.xz", "tar.zst", "tar"];

    public override string Title => "Pack";
    public override string Subject => PathUtil.FileName(archive);

    public bool DeletesSources => deleteSources;

    private ConflictChoice? _conflictForAll;

    /// <summary>Applied to every file that the archive holds already, without asking.</summary>
    public ConflictChoice? Policy { init => _conflictForAll = value; }

    private sealed record Entry(FileItem Item, string Name);

    private string ArchiveFile => PathUtil.Extended(archive);

    protected override void Execute()
    {
        Touch(Path.GetDirectoryName(archive));
        // A typed path may differ from the archive in upper and lower case, which would make a second directory there.
        string directory = innerDirectory.Length > 0 && format == "zip" && File.Exists(ArchiveFile)
            ? ListingService.InnerDirectory(ArchiveCatalog.Get(archive, Token), innerDirectory) : innerDirectory;
        Touch(directory.Length == 0 ? archive : PathUtil.Combine(archive, directory));
        if (deleteSources && sources.FirstOrDefault(s => PathUtil.IsInside(archive, s)) is { } around)
            throw new IOException($"The archive would lie in \"{PathUtil.FileName(around)}\", which is deleted after packing. Choose another place for it, or keep the files.");
        var entries = new List<Entry>();
        Count([.. sources.Distinct(StringComparer.OrdinalIgnoreCase)], (_, item, ahead) => Collect(item, directory.Length == 0 ? UniqueName(item) : directory + "\\" + UniqueName(item), entries, ahead));
        ICollection<FileItem> left = LeaveOutLinks(entries.Select(e => e.Item));
        entries.RemoveAll(e => left.Contains(e.Item));
        if (format == "zip" && NativeFind.Get(archive) is { Length: > 0 })
        {
            int all = entries.Count;
            entries = WithoutSkipped(entries);
            if (all > 0 && entries.Count == 0) return;
        }
        SetTotals(entries.Count, entries.Sum(e => e.Item.IsDirectory ? 0 : e.Item.Length));

        Directory.CreateDirectory(Path.GetDirectoryName(ArchiveFile)!);
        if (format == "zip") PackZip(entries);
        else if (File.Exists(ArchiveFile)) throw new IOException("Only zip archives can be extended. Choose a new file name: " + archive);
        else PackOther(entries);

        // Sources are only removed when every one of them really is in the archive.
        if (!deleteSources || Skipped > 0) return;
        foreach (string source in sources) Touch(Path.GetDirectoryName(source));
        AddTotals(entries.Count, 0);
        foreach (Entry entry in entries.Where(e => !e.Item.IsDirectory)) DeletePacked(entry.Item);
        foreach (Entry entry in Enumerable.Reverse(entries).Where(e => e.Item.IsDirectory)) DeletePacked(entry.Item);
    }

    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _numbers = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _taken;

    /// <summary>
    /// Search results and the flat view hold files of the same name from different directories. In the archive one would hide the other,
    /// so the later ones get a number.
    /// </summary>
    private string UniqueName(FileItem item)
    {
        if (_names.Add(item.Name)) return item.Name;
        _taken ??= TakenNames();
        int number = _numbers.GetValueOrDefault(item.Name, 1);
        string name;
        do name = $"{item.BaseName} ({++number})" + (item.Extension.Length > 0 ? "." + item.Extension : "");
        while (!_taken.Add(name));
        _numbers[item.Name] = number;
        return name;
    }

    /// <summary>Names that a number must not lead to: those of all sources, and what is in the archive already.</summary>
    private HashSet<string> TakenNames()
    {
        var names = sources.Select(PathUtil.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (format != "zip" || !File.Exists(ArchiveFile)) return names;
        string prefix = innerDirectory.Length == 0 ? "" : innerDirectory + "\\";
        foreach (ArchiveEntry entry in ArchiveCatalog.Get(archive, Token))
            if (entry.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) names.Add(entry.Path[prefix.Length..].Split('\\')[0]);
        return names;
    }

    /// <summary>Asks about files that the archive holds already, because their old versions cannot be brought back. Leaves out the skipped ones, and renames others.</summary>
    private List<Entry> WithoutSkipped(List<Entry> entries)
    {
        var old = new Dictionary<string, FileItem>();
        var names = entries.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using (FileStream file = OpenShared(archive))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Read))
            foreach (var (entry, path) in ZipNames.Entries(zip, archive))
            {
                names.Add(path);
                if (!entry.FullName.EndsWith('/')) old[path] = new FileItem { Name = PathUtil.FileName(path), FullPath = archive + "\\" + path, Length = entry.Length, ModifiedUtcTicks = entry.LastWriteTime.UtcTicks };
            }
        return [.. entries.Select(e => e.Item.IsDirectory ? e : FreeName(e, old, names) is { } name ? e with { Name = name } : null).OfType<Entry>()];
    }

    /// <summary>The name for a file in the archive, which is the same one when the old file is to be overwritten. Null when the new one is skipped.</summary>
    /// <param name="old">The files in the archive. Upper and lower case count there.</param>
    /// <param name="names">All names that are taken.</param>
    private string? FreeName(Entry entry, Dictionary<string, FileItem> old, HashSet<string> names)
    {
        string name = entry.Name;
        while (old.TryGetValue(name, out FileItem? existing))
        {
            Checkpoint();
            string? typed = null;
            string free = PathUtil.UniqueName(name, names.Contains);
            // Zip files keep times only to two seconds. A file is not newer than its own copy in there.
            if (existing.Length == entry.Item.Length && Math.Abs(existing.ModifiedUtcTicks - entry.Item.ModifiedUtcTicks) <= 2 * TimeSpan.TicksPerSecond)
                existing = new FileItem { Name = existing.Name, FullPath = existing.FullPath, Length = existing.Length, ModifiedUtcTicks = entry.Item.ModifiedUtcTicks };
            if (_conflictForAll is not { } choice)
            {
                (choice, typed) = Prompts.OnConflict(this, new Conflict(entry.Item, existing, FreeName: PathUtil.FileName(free)));
                if (choice.IsForAll()) _conflictForAll = choice;
            }
            switch (choice)
            {
                case ConflictChoice.Overwrite or ConflictChoice.OverwriteAll: return name;
                case ConflictChoice.OverwriteOlder: return existing.ModifiedUtcTicks < entry.Item.ModifiedUtcTicks ? name : null;
                case ConflictChoice.OverwriteOtherSize: return existing.Length != entry.Item.Length ? name : null;
                case ConflictChoice.Skip or ConflictChoice.SkipAll: return null;
                case ConflictChoice.Cancel: throw new OperationCanceledException();
                case ConflictChoice.Rename when !string.IsNullOrWhiteSpace(typed):
                    if (!PathUtil.IsValidName(typed)) continue;
                    free = Path.Combine(Path.GetDirectoryName(name)!, typed);
                    if (old.ContainsKey(free)) name = free; // and this one is asked about
                    if (names.Add(free)) return free;
                    continue;
                default:
                    names.Add(free);
                    return free;
            }
        }
        return name;
    }

    /// <summary>Removes one packed item. Whatever appeared or changed since it was packed is not in the archive, and stays.</summary>
    private void DeletePacked(FileItem item)
    {
        BeginFile(item.FullPath, 0);
        string path = PathUtil.Extended(item.FullPath);
        if (item.IsDirectory)
            Attempt(item.FullPath, () =>
            {
                if (NativeFind.Get(item.FullPath) is null || NativeFind.List(item.FullPath, Token).Count > 0) return;
                if (item.IsReadOnly) File.SetAttributes(path, FileAttributes.Directory);
                Directory.Delete(path, recursive: false);
            });
        else if (!item.IsReadOnly || MayTouchProtected(item.FullPath))
            Attempt(item.FullPath, () =>
            {
                if (NativeFind.Get(item.FullPath) is not { } now) return;
                if (now.Length != item.Length || now.ModifiedUtcTicks != item.ModifiedUtcTicks)
                    throw new IOException("The file has changed since it was packed, so it is not deleted: " + item.FullPath);
                if (item.IsReadOnly) File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            });
        EndFile();
    }

    private void Collect(FileItem item, string name, List<Entry> entries, ReadAhead ahead)
    {
        Checkpoint();
        CurrentFile = item.FullPath;
        if (PathUtil.Same(item.FullPath, archive)) return;
        // Archives made here hold no links; following one could run in circles.
        if (item.IsLink && item.IsDirectory)
        {
            Attempt(item.FullPath, () => throw new NotSupportedException("Directory links cannot be packed: " + item.FullPath));
            return;
        }
        entries.Add(new Entry(item, name));
        AddTotals(1, item.IsDirectory ? 0 : item.Length);
        if (!item.IsDirectory) return;
        List<FileItem> children = [];
        if (Attempt(item.FullPath, () => children = ahead.List(item.FullPath)))
            foreach (FileItem child in children) Collect(child, name + "\\" + child.Name, entries, ahead);
    }

    private void PackZip(List<Entry> entries)
    {
        bool update = File.Exists(ArchiveFile);
        ChangeZip(archive, update, temporary =>
        {
            if (update && Math.Max(new FileInfo(temporary).Length, entries.Sum(e => e.Item.IsDirectory ? 0 : e.Item.Length)) >= LargeZip && Contents(temporary) is var (directory, old))
            {
                AppendZip(temporary, entries, directory, old.Index().ToLookup(e => (e.Item.Path, e.Item.Entry.FullName.EndsWith('/')), e => e.Index));
                return;
            }
            using ZipArchive zip = ZipFile.Open(temporary, update ? ZipArchiveMode.Update : ZipArchiveMode.Create);
            var existing = (update ? ZipNames.Entries(zip, archive) : []).ToLookup(e => (e.Path, e.Entry.FullName.EndsWith('/')), e => e.Entry);
            Add(zip, entries, entry => { foreach (ZipArchiveEntry old in existing[(entry.Name, entry.Item.IsDirectory)]) old.Delete(); });
        });
    }

    /// <summary>Writes the files directly behind the old entries, over the table of contents, which then comes after them.</summary>
    /// <param name="names">The numbers of the old entries.</param>
    private void AppendZip(string path, List<Entry> entries, ZipDirectory old, ILookup<(string Path, bool IsDirectory), int> names)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        file.SetLength(old.Start);
        file.Position = old.Start;
        var removed = new HashSet<int>();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true)) Add(zip, entries, entry => removed.UnionWith(names[(entry.Name, entry.Item.IsDirectory)]));
        ZipDirectory.Join(file, old, removed, ReportMoved);
    }

    /// <param name="remove">Takes the old version of an entry out of the archive.</param>
    private void Add(ZipArchive zip, List<Entry> entries, Action<Entry> remove)
    {
        foreach (Entry entry in entries)
        {
            BeginFile(entry.Item.FullPath, entry.Item.IsDirectory ? 0 : entry.Item.Length);
            FileStream? source = null;
            // The old entry goes only when there is something to put in its place.
            if (entry.Item.IsDirectory || Attempt(entry.Item.FullPath, () => source = OpenShared(entry.Item.FullPath)))
                using (source)
                {
                    remove(entry);
                    ZipArchiveEntry target = zip.CreateEntry(entry.Name.Replace('\\', '/') + (entry.Item.IsDirectory ? "/" : ""), level);
                    target.LastWriteTime = Stamp(entry.Item);
                    if (source is not null)
                    {
                        using Stream output = target.Open();
                        Pump(source, output);
                    }
                }
            EndFile();
        }
    }

    private void PackOther(List<Entry> entries)
    {
        bool finished = false;
        try
        {
            using (var writer = new LibArchive.Writer(ArchiveFile, format))
            {
                foreach (Entry entry in entries)
                {
                    BeginFile(entry.Item.FullPath, entry.Item.IsDirectory ? 0 : entry.Item.Length);
                    DateTime modified = new(Math.Max(0, entry.Item.ModifiedUtcTicks), DateTimeKind.Utc);
                    if (entry.Item.IsDirectory) writer.Add(entry.Name, true, modified, null, null);
                    else
                    {
                        FileStream? source = null;
                        if (Attempt(entry.Item.FullPath, () => source = OpenShared(entry.Item.FullPath)))
                            using (source)
                                writer.Add(entry.Name, false, modified, source, read => { Checkpoint(); ReportFile(CurrentDone + read); });
                    }
                    EndFile();
                }
                writer.Finish();
            }
            if (deleteSources) FileCopy.Flush(ArchiveFile);
            finished = true;
        }
        finally
        {
            if (!finished) File.Delete(ArchiveFile);
        }
    }

    private void Pump(Stream source, Stream target)
    {
        byte[] buffer = new byte[1 << 18];
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            Checkpoint();
            target.Write(buffer, 0, read);
            ReportFile(CurrentDone + read);
        }
    }

    private static DateTimeOffset Stamp(FileItem item)
    {
        DateTime time = item.Modified;
        return time.Year is < 1980 or > 2107 ? new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero) : new DateTimeOffset(time);
    }
}

/// <summary>Extracts all or selected entries. Also tests archives, when there is no target.</summary>
/// <param name="selection">Inner paths of files and directories, or null for everything.</param>
/// <param name="baseDirectory">Inner directory that is cut off from the extracted paths.</param>
public sealed class ExtractOperation(string archive, IReadOnlyList<string>? selection, string baseDirectory, string? target) : FileOperation
{
    private ConflictChoice? _conflictForAll;
    /// <summary>The answer for files that have the number of a name by chance.</summary>
    private ConflictChoice? _numberedForAll;
    private bool _leftOut;
    private string? _password;

    // A missing password starts the reading again. What was done and answered before that is kept here.
    private int _position, _finished;
    private (string Path, bool MayWrite)? _answer;
    private readonly Dictionary<string, string> _written = [];
    /// <summary>The files that were written, with the entry that each came from.</summary>
    private readonly Dictionary<string, string> _origins = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Link> _links = [];
    private readonly List<(string Path, DateTime Modified)> _directories = [];

    private string? Target => target is null ? null : PathUtil.Extended(target);

    public override string Title => target is null ? "Test archive" : "Extract";
    public override string Subject => PathUtil.FileName(archive);

    public bool OverwriteAll { init { if (value) _conflictForAll = ConflictChoice.OverwriteAll; } }

    /// <summary>Deletes the zip file for good once all of it has been extracted.</summary>
    public bool DeleteArchive { get; init; }

    /// <summary>Where the file of an entry went, which need not have the same name. Null when it was not extracted.</summary>
    public string? FileOf(string entryPath) => _written.GetValueOrDefault(entryPath);

    /// <summary>The user wants to try an entry once more, for which the reading has to start again.</summary>
    private sealed class ReadAgainException : Exception;

    protected override void Execute()
    {
        while (true)
        {
            try { Extract(); break; }
            catch (ArchiveException e) when (e.NeedsPassword)
            {
                if (_position > _finished) ReportFile(0); // this one starts again
                _password = Prompts.AskPassword(this, archive) ?? throw new OperationCanceledException();
            }
            catch (ReadAgainException) { ReportFile(0); }
        }
        if (!DeleteArchive || Skipped > 0 || _leftOut) return;
        RestoreAttributes();
        Touch(Path.GetDirectoryName(archive));
        Attempt(archive, () => File.Delete(PathUtil.Extended(archive)));
    }

    /// <summary>What zip files from Windows know about hidden and write protected files would be lost with them.</summary>
    private void RestoreAttributes()
    {
        using ZipArchive zip = ZipFile.OpenRead(PathUtil.Extended(archive));
        foreach (var (entry, inner) in ZipNames.Entries(zip, archive))
        {
            var attributes = (FileAttributes)entry.ExternalAttributes & (FileAttributes.ReadOnly | FileAttributes.Hidden);
            bool isUnix = entry.ExternalAttributes >> 16 != 0;
            if (attributes == 0 || isUnix || LibArchive.SafeRelativePath(inner) is not { } relative) continue;
            string path = FileOf(inner) ?? Path.Combine(Target!, relative);
            if (File.Exists(path)) File.SetAttributes(path, File.GetAttributes(path) | attributes);
        }
    }

    private bool IsWanted(string path) => selection is null || selection.Any(s => ArchivePath.IsInside(path, s));

    private void Extract()
    {
        var entries = ArchiveCatalog.Get(archive, Token);
        var wanted = entries.Where(e => IsWanted(e.Path)).ToList();
        var sources = FollowLinks(entries, wanted);
        SetTotals(wanted.Count, wanted.Sum(e => e.Size) + sources.Values.Sum(s => s?.Size ?? 0));
        if (target is not null) { Directory.CreateDirectory(Target!); Touch(target); }
        byte[] buffer = new byte[1 << 18];
        _position = 0;
        LibArchive.Read(archive, _password, Token, (entry, read) =>
        {
            Checkpoint();
            // By position, as an archive can hold several entries of one name.
            if (_position++ < _finished) return;
            if (IsWanted(entry.Path)) ExtractEntry(entry, read, sources, buffer);
            (_finished, _answer) = (_position, null);
        });
        ExtractLinks(buffer);
        foreach (var (path, modified) in Enumerable.Reverse(_directories))
            try { Directory.SetLastWriteTimeUtc(path, modified); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void ExtractEntry(ArchiveEntry entry, LibArchive.DataReader read, Dictionary<string, ArchiveEntry?> sources, byte[] buffer)
    {
        if (target is null || entry.LinkTarget is null) BeginFile(entry.Path, entry.Size);
        if (target is null)
        {
            if (!entry.IsDirectory) ReadData(entry, read, null, buffer);
            EndFile();
            return;
        }
        string relative = baseDirectory.Length > 0 && entry.Path.StartsWith(baseDirectory + "\\", StringComparison.OrdinalIgnoreCase)
            ? entry.Path[(baseDirectory.Length + 1)..] : entry.Path;
        string safe = LibArchive.SafeRelativePath(relative)
            ?? throw new InvalidDataException("The archive contains an unsafe path: " + entry.Path);
        string path = Path.Combine(Target!, safe);
        if (entry.LinkTarget is not null)
        {
            _links.Add(new Link(entry, sources.GetValueOrDefault(entry.Path), path));
            return;
        }
        if (entry.IsDirectory)
        {
            if (Attempt(path, () => Directory.CreateDirectory(path))) _directories.Add((path, entry.ModifiedUtc));
        }
        else if (MayWrite(entry, ref path) && Write(entry, read, path, buffer)) Remember(entry.Path, path);
        EndFile();
    }

    private void Remember(string entryPath, string path)
    {
        _written[entryPath] = path;
        _origins[path] = entryPath;
    }

    /// <summary>Reads the data of an entry to the end. Returns false when it is damaged and the user goes on without it.</summary>
    private bool ReadData(ArchiveEntry entry, LibArchive.DataReader read, Stream? output, byte[] buffer)
    {
        try
        {
            int count;
            while ((count = read(buffer)) > 0)
            {
                Checkpoint();
                output?.Write(buffer, 0, count);
                ReportFile(CurrentDone + count);
            }
            return true;
        }
        catch (ArchiveException e) when (e is { IsOneEntry: true, NeedsPassword: false })
        {
            return MayRetry(e, entry.Path) ? throw new ReadAgainException() : false;
        }
    }

    /// <param name="Source">The entry with the data, or null when the archive has none.</param>
    private sealed record Link(ArchiveEntry Entry, ArchiveEntry? Source, string Path);

    /// <summary>Finds the entry with the data for each wanted link.</summary>
    private static Dictionary<string, ArchiveEntry?> FollowLinks(IReadOnlyList<ArchiveEntry> entries, List<ArchiveEntry> wanted)
    {
        var result = new Dictionary<string, ArchiveEntry?>();
        if (wanted.TrueForAll(e => e.LinkTarget is null)) return result;
        var byPath = new Dictionary<string, ArchiveEntry>();
        foreach (ArchiveEntry entry in entries)
            if (entry.LinkTarget is null || !byPath.ContainsKey(entry.Path)) byPath[entry.Path] = entry;
        foreach (ArchiveEntry link in wanted.Where(e => e.LinkTarget is not null))
        {
            ArchiveEntry? entry = link;
            // A link may lead to another one. The limit ends circles.
            for (int i = 0; i < 40 && entry?.LinkTarget is { } next; i++) entry = byPath.GetValueOrDefault(next);
            result[link.Path] = entry is { IsDirectory: false, LinkTarget: null } ? entry : null;
        }
        return result;
    }

    /// <summary>Links become copies of the file they lead to: that needs no special rights, and nothing can be written through them.</summary>
    private void ExtractLinks(byte[] buffer)
    {
        while (_links.Count > 0)
        {
            var unread = new Dictionary<string, Link>();
            foreach (Link link in _links.ToList())
            {
                if (link.Source is null)
                {
                    BeginFile(link.Entry.Path, 0);
                    Attempt(link.Path, () => throw new NotSupportedException($"This is a link to \"{link.Entry.LinkTarget}\", which is no file in the archive: {link.Entry.Path}"));
                    EndFile();
                }
                else if (_written.TryGetValue(link.Source.Path, out string? file))
                {
                    // A link that differs from its file only in upper and lower case is that file here.
                    if (!PathUtil.Same(file, link.Path)) Place(link, path => Copy(file, path));
                    else { BeginFile(link.Entry.Path, link.Source.Size); EndFile(); }
                }
                else { unread.TryAdd(link.Source.Path, link); continue; }
                _links.Remove(link);
            }
            // The file itself was skipped or not selected, so its data has to be read for the link.
            if (unread.Count > 0)
                LibArchive.Read(archive, _password, Token, (entry, read) =>
                {
                    Checkpoint();
                    if (entry.LinkTarget is not null || !unread.Remove(entry.Path, out Link? link)) return;
                    if (Place(link, path => Write(entry, read, path, buffer)) is { } path) _written[entry.Path] = path; // the next link copies this one
                    _links.Remove(link);
                });
            foreach (Link link in unread.Values) _links.Remove(link);
        }
    }

    private string? Place(Link link, Func<string, bool> write)
    {
        string path = link.Path;
        BeginFile(link.Entry.Path, link.Source!.Size);
        bool done = MayWrite(link.Source with { Path = link.Entry.Path }, ref path) && write(path);
        _answer = null;
        EndFile();
        if (!done) return null;
        Remember(link.Entry.Path, path);
        return path;
    }

    private bool Copy(string file, string path) => Attempt(path, () =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
        File.Copy(file, path, overwrite: true);
    });

    /// <summary>Data goes to a temporary name first, so a wrong password or a damaged archive never destroys an existing file.</summary>
    private bool Write(ArchiveEntry entry, LibArchive.DataReader read, string path, byte[] buffer)
    {
        string temporary = TransferOperation.TemporaryIn(Path.GetDirectoryName(path)!);
        FileStream? output = null;
        if (!Attempt(path, () =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1);
        })) return false;
        try
        {
            using (output)
                if (!ReadData(entry, read, output, buffer)) return false;
            File.SetLastWriteTimeUtc(temporary, entry.ModifiedUtc);
            return Attempt(path, () =>
            {
                if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
                File.Move(temporary, path, overwrite: true);
            });
        }
        finally
        {
            if (!TransferOperation.Discard(temporary)) Leftovers.RemoveLater([(temporary, null)]);
        }
    }

    /// <summary>Asks about an existing file, but only once when the password for the entry turns out to be missing after that.</summary>
    private bool MayWrite(ArchiveEntry entry, ref string path)
    {
        if (_answer is null)
        {
            bool mayWrite = Resolve(entry, ref path);
            _leftOut |= !mayWrite;
            _answer = (path, mayWrite);
        }
        (path, bool result) = _answer.Value;
        return result;
    }

    private bool Resolve(ArchiveEntry entry, ref string path)
    {
        // Names such as "a:b" and "a?b", or "README" and "readme", are one name on Windows. Neither file may replace the other then.
        // Of the very same name in a tar file, the later one is the newer version. Only names of this run count: what lies there from
        // an earlier one gets the same number again, and is a file to ask about like others.
        string plain = path;
        path = PathUtil.UniqueName(path, p => _origins.TryGetValue(p, out string? other) && (DeleteArchive || other != entry.Path));
        while (NativeFind.Get(path) is { } existing)
        {
            string? newName = null;
            ConflictChoice choice;
            // The archive does not hold the numbered name, so nobody who wants its files overwritten thinks of this one. It can be a file of the user,
            // unless an earlier extraction has written it.
            bool isOther = path != plain && !IsFrom(entry, existing) && _conflictForAll?.MayOverwriteOthers() == true;
            if ((isOther ? _numberedForAll : _conflictForAll) is { } all) choice = all;
            else
            {
                var source = new FileItem { Name = PathUtil.FileName(entry.Path), FullPath = archive + "\\" + entry.Path, Length = entry.Size, ModifiedUtcTicks = entry.ModifiedUtc.Ticks };
                (choice, newName) = Prompts.OnConflict(this, new Conflict(source, existing));
            }
            if (choice.IsForAll())
            {
                if (isOther) _numberedForAll = choice; else _conflictForAll = choice;
            }
            switch (choice)
            {
                case ConflictChoice.Overwrite or ConflictChoice.OverwriteAll: return true;
                case ConflictChoice.OverwriteOlder: return existing.ModifiedUtcTicks < entry.ModifiedUtc.Ticks;
                case ConflictChoice.OverwriteOtherSize: return existing.Length != entry.Size;
                case ConflictChoice.Skip or ConflictChoice.SkipAll: return false;
                case ConflictChoice.Cancel: throw new OperationCanceledException();
                case ConflictChoice.Rename when !string.IsNullOrWhiteSpace(newName):
                    path = Path.Combine(Path.GetDirectoryName(path)!, newName);
                    break;
                default: path = PathUtil.UniqueName(path); return true;
            }
        }
        return true;
    }

    /// <summary>Extracted files get the time of their entry. Some file systems keep it only to two seconds.</summary>
    private static bool IsFrom(ArchiveEntry entry, FileItem file) =>
        file.Length == entry.Size && Math.Abs(file.ModifiedUtcTicks - entry.ModifiedUtc.Ticks) <= 2 * TimeSpan.TicksPerSecond;
}

/// <summary>Removes entries from a zip file.</summary>
public sealed class ZipDeleteOperation(string archive, IReadOnlyList<string> selection) : ZipOperation
{
    public override string Title => "Delete from archive";

    protected override void Execute()
    {
        Touch(archive);
        Touch(Path.GetDirectoryName(archive));
        foreach (string inner in selection)
            if (inner.LastIndexOf('\\') is var slash and > 0) Touch(PathUtil.Combine(archive, inner[..slash]));
        ChangeZip(archive, exists: true, temporary =>
        {
            if (new FileInfo(temporary).Length >= LargeZip && Contents(temporary) is var (directory, entries))
            {
                var numbers = Doomed(entries).Select(e => e.Index).ToHashSet();
                using var file = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                ZipDirectory.Remove(file, directory, numbers, ReportMoved);
                EndFile(numbers.Count);
                return;
            }
            using ZipArchive zip = ZipFile.Open(temporary, ZipArchiveMode.Update);
            foreach (ZipArchiveEntry entry in Doomed(ZipNames.Entries(zip, archive)).Select(e => e.Entry))
            {
                Checkpoint();
                BeginFile(entry.FullName, 0);
                entry.Delete();
                EndFile();
            }
        });
    }

    private List<(int Index, ZipArchiveEntry Entry)> Doomed(List<(ZipArchiveEntry Entry, string Path)> entries)
    {
        var doomed = entries.Index().Where(e => selection.Any(s => ArchivePath.IsInside(e.Item.Path, s))).Select(e => (e.Index, e.Item.Entry)).ToList();
        if (doomed.Count == 0) throw new IOException("Nothing was deleted, because this is not in the archive: " + string.Join(", ", selection));
        AddTotals(doomed.Count, 0);
        return doomed;
    }
}
