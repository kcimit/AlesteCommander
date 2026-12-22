using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Operations;

/// <summary>Calculates the checksums of files, also of all in the given directories, and saves them.</summary>
/// <param name="list">The file for all checksums, which is replaced. Null for one next to each file.</param>
public sealed class ChecksumOperation(IReadOnlyList<string> paths, string? list, ChecksumKind kind) : FileReader
{
    private const string Temporary = ".~tmp";

    private ConflictChoice? _forAll;

    public override string Title => "Calculate checksums";

    /// <summary>Number of checksums that were saved.</summary>
    public int Saved { get; private set; }

    /// <summary>A longer list could not be read again. For tests, which cannot make so many files.</summary>
    internal long LargestList { get; init; } = Checksums.LargestList;
    internal int MostEntries { get; init; } = Checksums.MostEntries;

    protected override void Execute()
    {
        if (list is not null) TryTarget(list);
        var files = new List<FileItem>();
        foreach (string path in paths)
        {
            FileItem? item = null;
            if (Attempt(path, () => item = Get(path) ?? throw new FileNotFoundException("Not found: " + path))) Collect(item!, files);
        }
        // Not the list that is replaced, and no checksums of checksums, which would grow in number each time.
        files.RemoveAll(f => list is null ? Checksums.IsList(f.Name) : PathUtil.Same(f.FullPath, list));
        ICollection<FileItem> left = LeaveOutLinks(files);
        files.RemoveAll(left.Contains);
        if (list is not null && (files.Count > MostEntries || files.Sum(f => Checksums.LineLength(NameOf(f), kind)) > LargestList))
            throw new IOException("These are too many files for one list: it could not be read again. Make several, or one file next to each.");
        SetTotals(files.Count, files.Sum(f => f.Length));

        var done = new List<(string Name, string Hash)>();
        foreach (FileItem file in files)
        {
            BeginFile(file.FullPath, file.Length);
            string? target = list ?? FreeName(file.FullPath + Checksums.Extension(kind));
            if (target is not null) Attempt(file.FullPath, () =>
            {
                string name = NameOf(file);
                if (!Checksums.CanBeWritten(name)) throw new InvalidDataException("The name contains half of a character, which cannot be written into a list. Rename it first: " + file.FullPath);
                string hash = Checksums.Of(file.FullPath, kind, read => { ReportFile(Math.Min(read, file.Length)); Checkpoint(); });
                if (list is null) Save(target, [(name, hash)]);
                else done.Add((name, hash));
            });
            EndFile();
        }
        if (done.Count > 0) Attempt(list!, () => Save(list!, done));
    }

    private string NameOf(FileItem file) => list is null ? file.Name : Checksums.NameIn(Path.GetDirectoryName(list)!, file.FullPath);

    /// <summary>What cannot be written there has to show at once, and not when all files have been read.</summary>
    private static void TryTarget(string list)
    {
        if (Path.GetDirectoryName(list) is null) throw new IOException($"\"{list}\" is no file in a directory. Choose another place for the checksums.");
        string file = PathUtil.Extended(list);
        try
        {
            File.Delete(file + Temporary);
            using (new FileStream(file + Temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            // An old list that is write protected could not be replaced. A link is replaced itself, and must not be followed.
            if (NativeFind.Get(list) is { IsLink: false }) using (new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new IOException($"The checksums cannot be saved as \"{list}\".\n\n{e.Message}", e); }
    }

    private void Collect(FileItem item, List<FileItem> files)
    {
        Checkpoint();
        CurrentFile = item.FullPath;
        if (!item.IsDirectory) { files.Add(item); return; }
        if (item.IsLink) return; // it may lead back to where we come from
        List<FileItem> children = [];
        if (Attempt(item.FullPath, () => children = List(item.FullPath, Token)))
            foreach (FileItem child in children.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)) Collect(child, files);
    }

    /// <summary>
    /// Asks before an old checksum is replaced: when the file was damaged since then, only the old one can tell. Null when the file is to be skipped.
    /// </summary>
    private string? FreeName(string target)
    {
        while (NativeFind.Get(target) is { } existing)
        {
            string? name = null;
            if (_forAll is not { } choice)
            {
                (choice, name) = Prompts.OnConflict(this, new Conflict(new FileItem { Name = PathUtil.FileName(target), FullPath = target, ModifiedUtcTicks = DateTime.UtcNow.Ticks }, existing));
                if (choice is ConflictChoice.OverwriteAll or ConflictChoice.OverwriteOlder or ConflictChoice.SkipAll or ConflictChoice.RenameAll) _forAll = choice;
            }
            switch (choice)
            {
                case ConflictChoice.Overwrite or ConflictChoice.OverwriteAll or ConflictChoice.OverwriteOlder: return target;
                case ConflictChoice.Skip or ConflictChoice.SkipAll: return null;
                case ConflictChoice.Cancel: throw new OperationCanceledException();
                case ConflictChoice.Rename when name is { Length: > 0 }: target = PathUtil.Combine(Path.GetDirectoryName(target)!, name); break;
                default: return PathUtil.UniqueName(target);
            }
        }
        return target;
    }

    private void Save(string path, IReadOnlyList<(string Name, string Hash)> checksums)
    {
        string file = PathUtil.Extended(path), temporary = file + Temporary;
        try
        {
            // A link that has this name would lead the writer elsewhere, even to another computer.
            File.Delete(temporary);
            using (var writer = new StreamWriter(temporary))
                foreach (var (name, hash) in checksums) writer.Write(Checksums.Line(name, hash, kind));
            File.Move(temporary, file, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        Saved += checksums.Count;
        Touch(Path.GetDirectoryName(path));
    }
}

/// <summary>In the order in which they are shown.</summary>
public enum ChecksumState { Different, Missing, Unreadable, NotChecked, Same }

public sealed record ChecksumResult(ChecksumEntry Entry, ChecksumState State, string Details = "")
{
    public const string NoChecksum = "no checksum";

    /// <summary>For a file or directory that no list names.</summary>
    public static ChecksumResult Without(string name, string path, ChecksumState state = ChecksumState.NotChecked, string details = NoChecksum) => new(new ChecksumEntry(name, path, "", ChecksumKind.Sha256), state, details);

    /// <summary>For a link that was not opened, because it leads to another computer or nobody can tell where.</summary>
    public static ChecksumResult NotOpened(string name, string link, PathTrace trace) =>
        trace.End == PathEnd.Elsewhere ? Without(name, link, details: $"a link to another computer: {trace.Place}") : Without(name, link, ChecksumState.Unreadable, trace.Why());
}

/// <summary>Reads the lists of checksums that the user has marked. Whoever marks all files on a USB drive does not know that one of them is a link to another computer, so that is asked about.</summary>
public sealed class ChecksumListsOperation(IReadOnlyList<FileItem> files) : FileReader
{
    public override string Title => "Read checksums";

    public List<ChecksumList> Lists { get; private set; } = [];

    /// <summary>Links that were not opened.</summary>
    public List<ChecksumResult> Others { get; } = [];

    protected override void Execute()
    {
        var closed = ClosedLinks(files);
        Others.AddRange(closed.Select(c => ChecksumResult.NotOpened(c.Key.Name, c.Key.FullPath, c.Value)));
        Lists = Checksums.ReadAll(files.Where(f => !closed.ContainsKey(f)).Select(f => CurrentFile = f.FullPath), ct: Token);
    }
}

/// <summary>Looks through directories for lists of checksums, also those of single files, and for files that none of these lists names. Asks nothing: what goes wrong is part of the result.</summary>
/// <param name="named">Number of files in the lists that were read before.</param>
public sealed class ChecksumSearchOperation(IReadOnlyList<FileItem> directories, int named = 0) : FileReader
{
    /// <summary>A directory that the user has marked, or a link in one, with all below it.</summary>
    /// <param name="Parent">Names in the result begin behind it.</param>
    /// <param name="Place">Where the directory really is.</param>
    /// <param name="Links">Directories that are links.</param>
    private sealed record Area(FileItem Directory, string Name, string Parent, string Place, List<FileItem> Files, List<FileItem> Links);

    private readonly List<Area> _areas = [];
    private readonly HashSet<string> _entered = [], _told = [], _lists = [], _marked = new(directories.Select(d => d.FullPath), StringComparer.OrdinalIgnoreCase);

    /// <summary>Where the directories really are that were looked through.</summary>
    private readonly HashSet<string> _places = [];
    private int _named = named;

    public override string Title => "Look for checksums";

    /// <summary>With names that begin with the marked directory, because files in several can have the same name.</summary>
    public List<ChecksumList> Lists { get; } = [];

    /// <summary>Files without a checksum, links that were not followed, and what could not be read. Where nothing has a checksum, the directory stands for all its files.</summary>
    public List<ChecksumResult> Others { get; } = [];

    /// <summary>In all lists together. For tests.</summary>
    internal int MostEntries { get; init; } = Checksums.MostEntries;

    protected override void Execute()
    {
        foreach (FileItem directory in directories)
        {
            // Among search results, one can lie in another.
            if (_entered.Contains(directory.FullPath)) continue;
            Checkpoint();
            string parent = Path.GetDirectoryName(directory.FullPath) ?? directory.FullPath;
            Enter(directory, directory.Name, parent, Follow(directory.FullPath, parent));
        }
        foreach (Area area in _areas) ReadLists(area);
        HashSet<string> followed = FollowNamedLinks();

        HashSet<string> known = new(Lists.SelectMany(l => l.Entries).Select(e => e.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var (directory, name, parent, _, files, links) in _areas)
        {
            Checkpoint();
            if (!_marked.Contains(directory.FullPath) || files.Exists(f => _lists.Contains(f.FullPath) || known.Contains(f.FullPath)))
                Others.AddRange(files.Where(f => !_lists.Contains(f.FullPath) && !known.Contains(f.FullPath) && !_told.Contains(f.FullPath)).Select(f => ChecksumResult.Without(Checksums.NameIn(parent, f.FullPath), f.FullPath)));
            else if (!_told.Contains(directory.FullPath)) Others.Add(ChecksumResult.Without(name, directory.FullPath));
            Others.AddRange(links.Where(l => !followed.Contains(l.FullPath)).Select(l => ChecksumResult.Without(Checksums.NameIn(parent, l.FullPath), l.FullPath, details: "a link, not looked through")));
        }
    }

    /// <summary>
    /// A list that names files behind a link takes it for a directory like any other. So what else is there must not go unnoticed, and the link is looked through as well.
    /// Gives the links that need no line of their own any more.
    /// </summary>
    private HashSet<string> FollowNamedLinks()
    {
        HashSet<string> followed = [], names = new(StringComparer.OrdinalIgnoreCase);
        int read = 0;
        for (int i = 0; i < _areas.Count; i++) // grows with each link
            foreach (FileItem link in _areas[i].Links)
            {
                for (; read < Lists.Count; read++)
                {
                    Checkpoint();
                    Checksums.AddNamed(names, Lists[read].Entries);
                }
                if (!names.Contains(link.FullPath)) continue;
                Checkpoint();
                followed.Add(link.FullPath);
                PathTrace trace = Follow(link.FullPath, Path.GetDirectoryName(link.FullPath)!);
                // Links can lead in a circle. What was looked through already is told there.
                if (trace.End == PathEnd.There && WasEntered(trace.Place)) continue;
                Enter(link, Checksums.NameIn(_areas[i].Parent, link.FullPath), _areas[i].Parent, trace);
                ReadLists(_areas[^1]);
            }
        return followed;
    }

    private bool WasEntered(string place)
    {
        for (string? path = place; path is not null; path = Path.GetDirectoryName(path))
            if (_places.Contains(path.TrimEnd('\\'))) return true;
        return false;
    }

    private void Enter(FileItem directory, string name, string parent, PathTrace trace)
    {
        var area = new Area(directory, name, parent, trace.Place, [], []);
        _areas.Add(area);
        if (directory.IsLink && trace.End != PathEnd.There)
        {
            Tell(directory.FullPath, ChecksumResult.NotOpened(name, directory.FullPath, trace));
            return;
        }
        _places.Add(trace.Place.TrimEnd('\\'));
        Collect(directory, area);
    }

    private void Collect(FileItem directory, Area area)
    {
        Checkpoint();
        CurrentFile = directory.FullPath;
        if (!_entered.Add(directory.FullPath)) return;
        List<FileItem> children = [];
        if (Try(area.Place, () => children = List(directory.FullPath, Token)) is { } error)
        {
            TellUnreadable(Checksums.NameIn(area.Parent, directory.FullPath), directory.FullPath, error);
            return;
        }
        foreach (FileItem child in children.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            if (!child.IsDirectory) area.Files.Add(child);
            else if (!child.IsLink) Collect(child, area);
            // It may lead back to where we come from. Whoever marks a link wants to have it looked through.
            else if (!_marked.Contains(child.FullPath)) area.Links.Add(child);
    }

    private void ReadLists(Area area)
    {
        foreach (FileItem file in area.Files.Where(f => Checksums.IsList(f.Name)))
        {
            Checkpoint();
            CurrentFile = file.FullPath;
            string name = Checksums.NameIn(area.Parent, file.FullPath);
            if (file.IsLink && Follow(file.FullPath, Path.GetDirectoryName(file.FullPath)!) is { End: not PathEnd.There } trace)
            {
                Tell(file.FullPath, ChecksumResult.NotOpened(name, file.FullPath, trace));
                continue;
            }
            ChecksumList? list = null;
            if (Try(area.Place, () => list = Checksums.Read(file.FullPath, _named, MostEntries, Token)) is { } error) TellUnreadable(name, file.FullPath, error);
            // Programs and texts can be called "checksum" as well.
            if (list is not { Entries.Count: > 0 }) continue;
            _named += list.Entries.Count;
            _lists.Add(file.FullPath);
            Lists.Add(list with { Entries = [.. list.Entries.Select(e => e with { Name = Checksums.NameIn(area.Parent, e.Path) })] });
        }
    }

    private void Tell(string path, ChecksumResult result)
    {
        _told.Add(path);
        Others.Add(result);
    }

    private void TellUnreadable(string name, string path, Exception error) => Tell(path, ChecksumResult.Without(name, path, ChecksumState.Unreadable, error.Message));
}

/// <summary>Compares files with the checksums they should have. What goes wrong is part of the result. Asks only before it connects to other computers.</summary>
public sealed class ChecksumCheckOperation(IReadOnlyList<ChecksumEntry> entries) : FileReader
{
    public override string Title => "Check checksums";

    public List<ChecksumResult> Results { get; } = [];

    /// <summary>Tests count how often a file is opened.</summary>
    internal Func<ChecksumEntry, Action<long>, string> Calculate { get; init; } = (entry, progress) => Checksums.Of(entry.Path, entry.Kind, progress);

    protected override void Execute()
    {
        var files = new List<(ChecksumEntry Entry, PathTrace Trace, string Directory)>();
        foreach (ChecksumEntry entry in entries)
        {
            Checkpoint();
            CurrentFile = entry.Path;
            string directory = entry.From ?? entry.Path;
            files.Add((entry, entry.IsElsewhere ? new PathTrace(PathEnd.Elsewhere, entry.Path) : Follow(entry.Path, directory), directory));
        }
        var places = PlacesOf(files.Where(f => f.Trace.End == PathEnd.Elsewhere).Select(f => f.Trace.Place));
        if (places.Count > 0 && Prompts.MayConnect(this, places))
            for (int i = 0; i < files.Count; i++)
            {
                var (entry, trace, _) = files[i];
                if (trace.End != PathEnd.Elsewhere) continue;
                Checkpoint();
                CurrentFile = entry.Path;
                // From there, a link can lead to a computer that was not in the question.
                files[i] = (entry, Further(trace, Links.RootOf(trace.Place)), Links.RootOf(trace.Place));
            }

        SetTotals(files.Count, files.Sum(f => f.Trace.Item?.Length ?? 0));
        foreach (var (entry, first, directory) in files)
        {
            Checkpoint();
            CurrentFile = entry.Path;
            PathTrace trace = first;
            // It may have been out of reach for a moment only.
            if (first.End is PathEnd.Gone or PathEnd.Closed && Silent(first.Place) is null)
            {
                trace = Further(first, directory);
                AddTotals(0, trace.Item?.Length ?? 0);
            }
            BeginFile(entry.Path, trace.Item?.Length ?? 0);
            Results.Add(Check(entry, trace));
            EndFile();
        }
    }

    /// <summary>Goes on from where a path has led so far.</summary>
    private PathTrace Further(PathTrace trace, string directory)
    {
        PathTrace further = Follow(trace.Place, directory);
        return further with { Link = trace.Link ?? further.Link };
    }

    private ChecksumResult Check(ChecksumEntry entry, PathTrace trace)
    {
        if (trace.End == PathEnd.Elsewhere) return new(entry, ChecksumState.NotChecked, trace.Why("on another computer"));
        // Without its drive, nobody knows whether the file is still there.
        if (Silent(trace.Place) is { } silent) return new(entry, ChecksumState.Unreadable, trace.Why(silent));
        if (trace.End == PathEnd.Gone || trace.Item is { IsDirectory: true }) return new(entry, ChecksumState.Missing);
        if (trace.End == PathEnd.Closed) return new(entry, ChecksumState.Unreadable, trace.Why());

        long length = trace.Item?.Length ?? 0;
        string hash = "";
        return Try(trace.Place, () => hash = Calculate(entry, read => { ReportFile(Math.Min(read, length)); Checkpoint(); })) switch
        {
            null => hash == entry.Hash ? new(entry, ChecksumState.Same) : new(entry, ChecksumState.Different, $"{hash} instead of {entry.Hash}"),
            FileNotFoundException or DirectoryNotFoundException => new(entry, ChecksumState.Missing),
            var error => new(entry, ChecksumState.Unreadable, error.Message),
        };
    }
}
