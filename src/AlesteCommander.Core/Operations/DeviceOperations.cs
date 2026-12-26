using System.Collections.Concurrent;
using System.IO;
using AlesteCommander.Core.Archives;
using AlesteCommander.Core.Devices;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Operations;

/// <summary>The answers of the user about files that exist at the target already.</summary>
internal sealed class Conflicts(FileOperation operation, IOperationPrompts prompts, ConflictChoice? forAll, Func<string, FileItem?> get)
{
    /// <summary>What the operation has put there itself. No general answer was meant for these.</summary>
    private readonly HashSet<string> _arrived = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>General answers about files with a note. They are no answers for others, nor the other way round.</summary>
    private readonly Dictionary<string, ConflictChoice> _forNote = [];

    public void Arrived(string path) => _arrived.Add(path);

    /// <summary>Changes the target to where the file may be written. False when it is to be skipped.</summary>
    /// <param name="old">What is replaced there, or null.</param>
    /// <param name="doubtful">A path with a shortened name. What is there can come from another file whose name begins in the same way, and after moving that one, it is all there is of it.</param>
    public bool Resolve(FileItem source, ref string target, out FileItem? old, string? doubtful = null)
    {
        while ((old = get(target)) is { IsDirectory: false })
        {
            // Devices keep times only to a second or two, and some tell none at all.
            bool isDated = old.ModifiedUtcTicks > 0 && source.ModifiedUtcTicks > 0, isOlder = isDated && old.ModifiedUtcTicks + 2 * TimeSpan.TicksPerSecond < source.ModifiedUtcTicks;
            bool isOtherSize = old.Length != source.Length;
            bool mayReplace = forAll switch { null or ConflictChoice.OverwriteAll => true, ConflictChoice.OverwriteOlder => isOlder || !isDated, ConflictChoice.OverwriteOtherSize => isOtherSize, _ => false };
            string? note = _arrived.Contains(target) && forAll?.MayOverwriteOthers() != false ? "This operation itself has just put it there. It has the same name as the next one."
                : !mayReplace ? null
                : target == doubtful ? "A name was shortened for the device, so this can be the copy of another file."
                : old.Attributes.HasFlag(FileAttributes.Encrypted) ? "It is encrypted. The new version will only be so when its directory is."
                : forAll == ConflictChoice.OverwriteOlder && !isDated ? "The device does not tell when a file was changed, so nobody knows which one is older." : null;
            string? typed = null;
            if ((note is null ? forAll : _forNote.TryGetValue(note, out ConflictChoice known) ? known : null) is not { } choice)
            {
                (choice, typed) = prompts.OnConflict(operation, new Conflict(source, old, note, PathUtil.FileName(Free(target))));
                if (choice.IsForAll()) { if (note is null) forAll = choice; else _forNote[note] = choice; }
            }
            switch (choice)
            {
                case ConflictChoice.Overwrite or ConflictChoice.OverwriteAll: return true;
                case ConflictChoice.OverwriteOlder when !isDated && note is null: continue; // asked about once more, with the note
                case ConflictChoice.OverwriteOlder: return isOlder;
                case ConflictChoice.OverwriteOtherSize: return isOtherSize;
                case ConflictChoice.Skip or ConflictChoice.SkipAll: return false;
                case ConflictChoice.Cancel: throw new OperationCanceledException();
                case ConflictChoice.Rename when !string.IsNullOrWhiteSpace(typed):
                    if (PathUtil.IsValidName(typed)) target = PathUtil.Combine(PathUtil.Parent(target)!, typed);
                    break;
                default: target = Free(target); break;
            }
        }
        return true;
    }

    private string Free(string path)
    {
        string free = PathUtil.UniqueName(path, p => get(p) is not null);
        // The number can make it too long.
        for (int i = 2; DeviceFiles.IsPath(free) && LongNames.IsTooLong(PathUtil.FileName(free)) || (i > 2 && get(free) is not null); i++) free = PathUtil.Combine(PathUtil.Parent(path)!, LongNames.Shorten(PathUtil.FileName(path), i));
        return free;
    }
}

/// <summary>The connection of an operation. After an error it can be of no use any more, as when the cable was pulled out. "Retry" and the next files get a new one then.</summary>
internal sealed class DeviceLink(string path, CancellationToken ct) : IDisposable
{
    private bool _isInDoubt;

    /// <summary>Ids only count for the connection they come from, so whoever keeps some has to look whether it is still this one.</summary>
    public DeviceFiles Files { get; private set; } = DeviceFiles.Open(path, ct);

    public void Use(Action action)
    {
        if (_isInDoubt && !Files.IsAlive)
        {
            DeviceFiles fresh = DeviceFiles.Open(path, ct);
            Files.Dispose();
            Files = fresh;
        }
        _isInDoubt = false;
        try { action(); }
        catch (IOException) { _isInDoubt = true; throw; }
    }

    public void Dispose() => Files.Dispose();
}

/// <summary>Works with files on a phone or camera, whose directories are read completely before anything is done.</summary>
public abstract class DeviceOperation : FileOperation
{
    /// <summary>Something on the device, as it was when it was read.</summary>
    /// <param name="From">The connection that knows its id.</param>
    /// <param name="IsWhole">False when a part of the directory could not be read.</param>
    private protected sealed record Node(DeviceEntry Entry, string Path, DeviceFiles From, IReadOnlyList<Node> Children, bool IsWhole = true)
    {
        public IEnumerable<Node> All => Children.SelectMany(c => c.All).Prepend(this);
    }

    private DeviceLink _link = null!;
    private protected DeviceFiles Device => _link.Files;

    private protected void Connect(string path, Action work)
    {
        using (_link = new DeviceLink(path, Token)) work();
    }

    /// <summary>For everything that needs the device.</summary>
    private protected bool AttemptThere(string path, Action action) => Attempt(path, () => { _link.Use(action); if (_link.Files.IsWireless) Reached(_link.Files.Path); });

    private protected Node? Read(string path)
    {
        if (DeviceFiles.IsDevice(path)) throw new IOException("This does not work with a whole device. Open it first.");
        DeviceEntry? entry = null;
        return AttemptThere(path, () => entry = Device.FindAmongRead(path) ?? throw new FileNotFoundException("Not found: " + path)) ? Read(entry!, path, Device, 0) : null;
    }

    private Node Read(DeviceEntry entry, string path, DeviceFiles from, int depth)
    {
        Checkpoint();
        CurrentFile = path;
        var node = new Node(entry, path, from, []);
        if (!entry.IsDirectory) { AddTotals(1, entry.Size * Passes); return node; }
        List<DeviceEntry> entries = [];
        bool isRead = AttemptThere(path, () => entries = depth < DeviceFiles.MaxDepth ? Device.List(IdOf(node)) : throw new IOException($"Too many directories below each other: {path}"));
        DeviceFiles reader = Device; // reading the first of them can already need a new one
        var children = entries.ConvertAll(e => Read(e, PathUtil.Combine(path, DeviceFiles.Shown(e.Name)), reader, depth + 1));
        return node with { Children = children, IsWhole = isRead && children.TrueForAll(c => c.IsWhole) };
    }

    /// <summary>What is known about it now, or null when it is gone. A new connection has to look for it by its path.</summary>
    private DeviceEntry? Now(Node node) => node.From == Device ? Device.Connection.Get(node.Entry.Id) : Device.FindUnlessGone(node.Path) is { } found ? Device.Connection.Get(found.Id) : null;

    private static bool IsUnchanged(Node node, DeviceEntry now) =>
        now.Name == node.Entry.Name && now.IsDirectory == node.Entry.IsDirectory && (now.IsDirectory || (now.Size, now.Modified) == (node.Entry.Size, node.Entry.Modified));

    private protected string IdOf(Node node) => node.From == Device ? node.Entry.Id
        : Now(node) is { } now && IsUnchanged(node, now) ? now.Id : throw new IOException($"It was changed on the device meanwhile, or is not there any more: {node.Path}");

    /// <summary>Deletes what was read, but nothing that was changed or added on the device since then. Belongs into an Attempt.</summary>
    private protected void Delete(Node node)
    {
        if (Now(node) is not { } now) return;
        if (!IsUnchanged(node, now)) throw new IOException($"It was changed on the device meanwhile, so it was not deleted: {node.Path}");
        // Some devices delete a directory with everything in it, whatever they are told.
        if (now.IsDirectory && Device.List(now.Id).Count > 0) throw new IOException($"The directory is not empty, so it was not deleted: {node.Path}");
        Device.Connection.Delete(now.Id);
    }

    private protected static void RefuseStorages(IEnumerable<string> paths)
    {
        if (paths.Any(p => DeviceFiles.IsDevice(PathUtil.Parent(p)!))) throw new IOException("A whole storage of a device cannot be moved or deleted. Open it first.");
    }
}

/// <summary>Copies or moves files from a phone or camera to a drive.</summary>
public sealed class DeviceReadOperation(IReadOnlyList<TransferItem> items, bool move) : DeviceOperation
{
    private readonly byte[] _buffer = new byte[1 << 18];
    private readonly Dictionary<string, string> _written = new(StringComparer.OrdinalIgnoreCase);
    private Conflicts _conflicts = null!;
    private volatile bool _verifying;

    public override string Title => _verifying ? "Verify" : move ? "Move" : "Copy";
    public override string Subject => Describe(items);
    public override int Passes => Verify ? 2 : 1;

    /// <summary>Reads every file from the device a second time and compares the copy with it.</summary>
    public bool Verify { get; init; }
    public ConflictChoice? Policy { private get; init; }

    /// <summary>Where a file has arrived, or null.</summary>
    public string? FileOf(string source) => _written.GetValueOrDefault(source);

    protected override void Execute() => Connect(items[0].Source, () =>
    {
        _conflicts = new Conflicts(this, Prompts, Policy, NativeFind.Get);
        if (move) RefuseStorages(items.Select(i => i.Source));
        // Search results can hold a directory together with files in it, and those are moved along with it.
        var directories = items.Select(i => i.Source).ToHashSet();
        bool goesAlong(string? path) { while ((path = PathUtil.Parent(path!)) is not null) if (directories.Contains(path)) return true; return false; }
        IsCounting = true;
        var work = items.Where(i => !move || !goesAlong(i.Source)).Select(i => (Node: Read(i.Source), i.Target)).Where(w => w.Node is not null).ToList();
        IsCounting = false;
        var needed = new Dictionary<string, (string Directory, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (node, target) in work)
        {
            long bytes = node!.All.Sum(n => n.Entry.Size);
            // Whether files that exist are overwritten or skipped is not known yet.
            string directory = Path.GetDirectoryName(target)!, volume = Volume.Of(directory);
            needed[volume] = (directory, needed.GetValueOrDefault(volume).Bytes + (NativeFind.Get(target) is null ? bytes : 0));
        }
        foreach (var (volume, (directory, bytes)) in needed) TransferOperation.CheckFreeSpace(volume, directory, bytes);
        foreach (var (node, target) in work)
        {
            Touch(Path.GetDirectoryName(target));
            if (move) Touch(PathUtil.Parent(node!.Path));
            if (Attempt(target, () => Directory.CreateDirectory(PathUtil.Extended(Path.GetDirectoryName(target)!)))) Transfer(node!, target);
        }
    });

    /// <summary>Returns true when everything has arrived, and is gone from the device after a move.</summary>
    private bool Transfer(Node node, string target)
    {
        Checkpoint();
        return node.Entry.IsDirectory ? TransferDirectory(node, target) : TransferFile(node, target);
    }

    private bool TransferDirectory(Node node, string target)
    {
        bool isNew = NativeFind.Get(target) is null;
        if (!Attempt(target, () => Directory.CreateDirectory(PathUtil.Extended(target)))) return false;
        bool isComplete = node.IsWhole;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Node child in node.Children)
        {
            // "a:b" and "a?b", or "README" and "readme", are one name on Windows.
            string name = PathUtil.UniqueName(SafeName(child.Entry.Name), names.Contains);
            names.Add(name);
            isComplete &= Transfer(child, PathUtil.Combine(target, name));
        }
        if (isNew && node.Entry.Modified is { } modified)
            try { Directory.SetLastWriteTimeUtc(PathUtil.Extended(target), modified); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return isComplete && (!move || AttemptThere(node.Path, () => Delete(node)));
    }

    /// <summary>A name that Windows can handle.</summary>
    public static string SafeName(string name) => LibArchive.SafeRelativePath(DeviceFiles.Shown(name)) ?? "_";

    private bool TransferFile(Node node, string target)
    {
        FileItem? old = null;
        bool isWanted = _conflicts.Resolve(DeviceFiles.ItemOf(node.Entry, PathUtil.Parent(node.Path)!), ref target, out old);
        BeginFile(node.Path, node.Entry.Size * Passes);
        bool isDone = isWanted, hasArrived = false;
        if (isWanted)
            isDone = AttemptThere(node.Path, () =>
            {
                // When the file could be copied but not deleted, "Retry" only deletes it.
                if (!hasArrived) Copy(node, target, old);
                hasArrived = true;
                if (move) Delete(node);
            });
        if (hasArrived)
        {
            _conflicts.Arrived(target);
            _written[node.Path] = target;
        }
        EndFile();
        return isDone;
    }

    /// <summary>Everything goes to a temporary file first, so that an old one stays until the new one is complete.</summary>
    private void Copy(Node node, string target, FileItem? old)
    {
        if (old is { IsDirectory: true }) throw new IOException($"A directory with the name of the file exists: {target}");
        string temporary = TransferOperation.TemporaryIn(Path.GetDirectoryName(target)!), path = PathUtil.Extended(temporary);
        ReportFile(0);
        try
        {
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1))
            using (Stream input = Device.Connection.Read(IdOf(node)))
            {
                long done = 0;
                for (int count; (count = input.Read(_buffer, 0, _buffer.Length)) > 0;)
                {
                    Checkpoint();
                    output.Write(_buffer, 0, count);
                    ReportFile(Math.Min(done += count, node.Entry.Size));
                }
                if (done < node.Entry.Size) throw new IOException($"The device has only sent {SizeFormat.FormatExact(done)} of {SizeFormat.FormatExact(node.Entry.Size)} bytes: {node.Path}");
            }
            if (Verify) VerifyCopy(node, temporary);
            Checkpoint(); // the last moment in which nothing is lost
            if (node.Entry.Modified is { } modified) File.SetLastWriteTimeUtc(path, modified);
            if (move) FileCopy.Flush(temporary);
            if (old is { IsLink: false } && !TransferOperation.TakeOver(old, temporary, Volume.HasRights(Path.GetDirectoryName(target)!), TransferOperation.WriteRights))
                throw new IOException($"The new version cannot get what belongs to the old file, such as its rights, so that one was not replaced: {target}\n\nDelete it first, or choose another name.");
            if (old is not null) TransferOperation.Unprotect(old);
            File.Move(path, PathUtil.Extended(target), overwrite: old is not null);
        }
        catch
        {
            if (!TransferOperation.Discard(temporary)) Leftovers.RemoveLater([(temporary, null)]);
            throw;
        }
    }

    private void VerifyCopy(Node node, string copy)
    {
        _verifying = true;
        try
        {
            using Stream original = Device.Connection.Read(IdOf(node));
            bool isSame = CopyCheck.IsSame(original, copy, done =>
            {
                ReportFile(node.Entry.Size + Math.Min(done, node.Entry.Size));
                Checkpoint();
            });
            if (!isSame) throw new IOException($"The copy is not the same as the original and was deleted: {node.Path}");
        }
        finally { _verifying = false; }
    }
}

/// <summary>Deletes files and directories on a phone or camera for good. These have no recycle bin.</summary>
public sealed class DeviceDeleteOperation(IReadOnlyList<string> paths) : DeviceOperation
{
    public override string Title => "Delete";

    protected override void Execute() => Connect(paths[0], () =>
    {
        RefuseStorages(paths);
        foreach (string path in paths) Touch(PathUtil.Parent(path));
        IsCounting = true;
        var nodes = paths.Select(Read).OfType<Node>().ToList();
        IsCounting = false;
        SetTotals(nodes.Sum(n => n.All.Count()), 0);
        foreach (Node node in nodes) DeleteAll(node);
    });

    /// <summary>Piece by piece, so that it can be stopped, and nothing goes that nobody has seen.</summary>
    private bool DeleteAll(Node node)
    {
        bool isEmpty = node.IsWhole;
        foreach (Node child in node.Children) isEmpty &= DeleteAll(child);
        BeginFile(node.Path, 0);
        // Whoever has skipped something in it knows that the directory stays.
        bool isDeleted = isEmpty && AttemptThere(node.Path, () => Delete(node));
        EndFile();
        return isDeleted;
    }
}

/// <summary>Copies or moves files from a drive to a phone or camera.</summary>
public sealed class DeviceWriteOperation(IReadOnlyList<TransferItem> items, bool move) : FileReader
{
    private readonly Lock _swapping = new();
    private DeviceLink _link = null!;
    private DeviceFiles Device => _link.Files;
    private Conflicts _conflicts = null!;
    private Place _place = null!;
    private volatile bool _verifying;

    public override string Title => _verifying ? "Verify" : move ? "Move" : "Copy";
    public override string Subject => Describe(items);
    public override int Passes => Verify ? 2 : 1;

    /// <summary>Reads every copy back from the device and compares it.</summary>
    public bool Verify { get; init; }
    public ConflictChoice? Policy { private get; init; }

    /// <summary>Copies on the device that are not finished, or not the same as the original, and could not be deleted.</summary>
    public IReadOnlyList<string> LeftBehind { get; private set; } = [];

    private readonly ConcurrentDictionary<string, int> _arrived = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many files and directories have come to a directory on the device so far, for panels that show it.</summary>
    public int ArrivedIn(string directory) => _arrived.GetValueOrDefault(directory);

    /// <param name="IsWhole">False when a part of the directory could not be read or was left out.</param>
    private sealed record Source(FileItem Item, List<Source> Children)
    {
        public bool IsWhole { get; set; } = true;
        public IEnumerable<Source> All => Children.SelectMany(c => c.All).Prepend(this);
    }

    /// <summary>A directory on the device, read once for all files that go there.</summary>
    private sealed class Place(string path)
    {
        public string Path => path;
        public string Id { get; private set; } = "";
        public List<DeviceEntry> Entries { get; private set; } = [];
        /// <summary>The connection that knows the ids. Null when something has failed there, so that nobody knows what it contains now.</summary>
        public DeviceFiles? From { get; private set; }

        public void Fill(DeviceFiles from, string id, List<DeviceEntry> entries) => (From, Id, Entries) = (from, id, entries);
        public void Forget() => From = null;
        public DeviceEntry? Find(string name) => DeviceFiles.Pick(Entries, name);
        /// <summary>By names that were too long for the device, those that stand for them. Files that only differ at the end of a long name must not get the same one.</summary>
        private readonly Dictionary<string, string> _shortened = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>A directory with a shortened name that was there before, so it can be the copy of another one.</summary>
        public bool IsDoubtful;

        public string Shorten(string name)
        {
            int number = 1;
            string shorter;
            while (!_shortened.TryAdd(shorter = LongNames.Shorten(name, number), name) && _shortened[shorter] != name) number++;
            return shorter;
        }

        public bool Has(string name) => Entries.Exists(e => DeviceFiles.Shown(e.Name).Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private bool AttemptThere(string path, Action action) => Attempt(path, () => { _link.Use(action); if (_link.Files.IsWireless) Reached(_link.Files.Path); });

    /// <summary>Reads a directory again when that is necessary.</summary>
    private void Look(Place place)
    {
        if (place.From == Device) return;
        string id = Device.Find(place.Path) is { IsDirectory: true } directory ? directory.Id : throw new DirectoryNotFoundException("Not found: " + place.Path);
        place.Fill(Device, id, Device.List(id));
    }

    protected override void Execute()
    {
        var work = new List<(Source Source, string Target)>();
        Count([.. items.Select(i => i.Source)], (i, item, ahead) => { if (Read(item, ahead) is { } source) work.Add((source, items[i].Target)); });
        ICollection<FileItem> left = LeaveOutLinks(work.SelectMany(w => w.Source.All).Select(s => s.Item));
        if (left.Count > 0) work = [.. work.Where(w => !left.Contains(w.Source.Item))];
        foreach (Source source in work.SelectMany(w => w.Source.All).ToList())
            if (left.Count > 0 && source.Children.RemoveAll(c => left.Contains(c.Item)) > 0) source.IsWhole = false;
        if (work.Count == 0) return;
        var files = work.SelectMany(w => w.Source.All).Where(s => !s.Item.IsDirectory).ToList();
        SetTotals(files.Count, files.Sum(f => f.Item.Length) * Passes);

        // A cancelled call to the device ends at once, but not while a new file takes the place of the old one: then both would be left with other names.
        // And not on the thread that cancels, because that is the one of the window.
        using var stop = new CancellationTokenSource();
        using CancellationTokenRegistration cancel = Token.Register(() => ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_swapping)
                try { stop.Cancel(); }
                catch (ObjectDisposedException) { }
        }));
        try
        {
            using (_link = new DeviceLink(items[0].Target, stop.Token)) TransferAll(work);
        }
        finally { Tidy(); }
    }

    /// <summary>By path, copies on the device that are not finished or not known to be good, as far as the device has told about them.</summary>
    private readonly Dictionary<string, DeviceEntry?> _unwanted = [];

    /// <summary>After "Cancel" the old connection does nothing any more, so this needs one of its own.</summary>
    private void Tidy()
    {
        if (_unwanted.Count == 0) return;
        using var patience = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            using DeviceFiles device = DeviceFiles.Open(items[0].Target, patience.Token);
            foreach (var (path, copy) in _unwanted.ToList())
                try
                {
                    if (FindUnwanted(device, path, copy) is { IsDirectory: false } found) device.Connection.Delete(found.Id);
                    _unwanted.Remove(path);
                }
                catch (IOException) { }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { }
        LeftBehind = [.. _unwanted.Keys];
    }

    private static DeviceEntry? FindUnwanted(DeviceFiles device, string path, DeviceEntry? copy)
    {
        string name = PathUtil.FileName(path);
        bool isTemporary = IsTemporary(name); // nothing else has such a name
        // Most phones keep their ids, and to read a directory with thousands of photos takes long.
        if (isTemporary && copy is not null && device.Connection.Get(copy.Id) is { } known && known.Name == name) return known;
        DeviceEntry? found = device.FindUnlessGone(path);
        return found is null || isTemporary || (found.Size, found.Modified) == (copy?.Size, copy?.Modified) ? found : throw new IOException($"Another file has this name now: {path}");
    }

    private void TransferAll(List<(Source Source, string Target)> work)
    {
        _conflicts = new Conflicts(this, Prompts, Policy, path => _place.Find(PathUtil.FileName(path)) is { } entry ? DeviceFiles.ItemOf(entry, _place.Path) : null);
        var places = new Dictionary<string, Place>(StringComparer.OrdinalIgnoreCase);
        foreach (string directory in work.Select(w => PathUtil.Parent(w.Target)!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var place = new Place(directory);
            if (!AttemptThere(directory, () => { string id = Device.MakeDirectories(directory); place.Fill(Device, id, Device.List(id)); })) continue;
            places[directory] = place;
            Touch(directory);
        }
        // Whether files that exist are overwritten or skipped is not known yet, so only new ones count.
        long needed = work.Where(w => places.TryGetValue(PathUtil.Parent(w.Target)!, out Place? place) && !place.Has(PathUtil.FileName(w.Target))).Sum(w => w.Source.All.Sum(s => s.Item.IsDirectory ? 0 : s.Item.Length));
        if (Device.FreeSpace(work[0].Target) is { } free && free < needed) throw new IOException($"Not enough free space on the device. Needed: {SizeFormat.Format(needed)}, free: {SizeFormat.Format(free)}.");
        foreach (var (source, target) in work)
        {
            if (move) Touch(Path.GetDirectoryName(source.Item.FullPath));
            if (places.TryGetValue(PathUtil.Parent(target)!, out Place? place)) Transfer(source, place, PathUtil.FileName(target));
        }
    }

    private Source? Read(FileItem item, ReadAhead ahead)
    {
        Checkpoint();
        CurrentFile = item.FullPath;
        // The device knows no links, and following them could run in circles.
        if (item is { IsLink: true, IsDirectory: true })
        {
            Attempt(item.FullPath, () => throw new NotSupportedException("Directory links cannot be copied to a device: " + item.FullPath));
            return null;
        }
        var source = new Source(item, []);
        if (!item.IsDirectory) { AddTotals(1, item.Length * Passes); return source; }
        List<FileItem> children = [];
        source.IsWhole = Attempt(item.FullPath, () => children = ahead.List(item.FullPath));
        foreach (FileItem child in children)
            if (Read(child, ahead) is { } read) source.Children.Add(read); else source.IsWhole = false;
        return source;
    }

    /// <summary>Returns true when everything has arrived, and the original is gone after a move.</summary>
    private bool Transfer(Source source, Place place, string name)
    {
        Checkpoint();
        return source.Item.IsDirectory ? TransferDirectory(source, place, name) : TransferFile(source.Item, place, name);
    }

    /// <summary>The name, or a shorter one when the device cannot have it and the user agrees. Null when the user does not want that.</summary>
    private string? Fitting(FileItem source, Place place, string name) => LongNames.IsTooLong(name) ? AskForShorterName(LongNames.ForDevice(name), source.FullPath, place.Shorten(name)) : name;

    private bool TransferDirectory(Source source, Place place, string name)
    {
        if (Fitting(source.Item, place, name) is not { } fitting) return false;
        bool isShortened = fitting != name;
        name = fitting;
        string path = PathUtil.Combine(place.Path, name);
        var inside = new Place(path);
        if (!AttemptThere(path, () =>
        {
            Look(place);
            DeviceEntry? old = place.Find(name);
            if (old is { IsDirectory: false }) throw new IOException($"A file with the name of the directory exists: {path}");
            string id = old?.Id ?? Device.Connection.MakeDirectory(place.Id, name);
            if (old is null)
            {
                place.Entries.Add(new DeviceEntry(id, name, true));
                _arrived.AddOrUpdate(place.Path, 1, (_, count) => count + 1);
            }
            inside.Fill(Device, id, old is null ? [] : Device.List(id));
            inside.IsDoubtful = place.IsDoubtful || (isShortened && old is not null);
        })) return false;
        bool isComplete = source.IsWhole;
        foreach (Source child in source.Children) isComplete &= Transfer(child, inside, child.Item.Name);
        if (!move || !isComplete) return isComplete;
        bool isRemoved = true;
        return Attempt(source.Item.FullPath, () => isRemoved = Remove(source.Item.FullPath, () => TransferOperation.DeleteSource(source.Item))) && isRemoved;
    }

    private bool TransferFile(FileItem source, Place place, string name)
    {
        _place = place;
        string target = PathUtil.Combine(place.Path, name);
        FileItem? old = null;
        bool isWanted = false, isRemoved = true, isShortened = place.IsDoubtful;
        (long, long)? copied = null; // the state of the source that has arrived
        SwapException? swap = null; // it has arrived, but has not taken the place of the old file yet
        if (!AttemptThere(target, () =>
        {
            Look(place);
            // When a file exists, the answer can be another name that is too long.
            do
            {
                isWanted = false;
                if (Fitting(source, place, PathUtil.FileName(target)) is not { } fitting) return;
                isShortened |= fitting != PathUtil.FileName(target);
                target = PathUtil.Combine(place.Path, fitting);
                isWanted = _conflicts.Resolve(source, ref target, out old, isShortened ? target : null);
            }
            while (isWanted && LongNames.IsTooLong(PathUtil.FileName(target)));
        })) isWanted = false;
        BeginFile(source.FullPath, source.Length * Passes);
        bool isDone = isWanted && AttemptThere(source.FullPath, () =>
        {
            Look(place);
            // When the file could be copied but not deleted, "Retry" only deletes it.
            if (copied is null)
            {
                if (old is { IsDirectory: true }) throw new IOException($"A directory with the name of the file exists: {target}");
                var before = NativeFind.Stamp(source.FullPath);
                try { Copy(source, place, PathUtil.FileName(target), old); }
                catch (SwapException e) { swap = e; }
                copied = before;
                _conflicts.Arrived(target);
                _arrived.AddOrUpdate(place.Path, 1, (_, count) => count + 1);
                if (swap is not null) throw swap;
            }
            else if (swap is not null)
                try { FinishSwap(place, swap, PathUtil.FileName(target)); }
                catch (SwapException e) { swap = e; throw; }
            swap = null;
            if (!move) return;
            if (NativeFind.Stamp(source.FullPath) != copied) throw new IOException($"Another program has written to the file while it was copied, so the original was not deleted: {source.FullPath}");
            isRemoved = Remove(source.FullPath, () => TransferOperation.DeleteSource(source));
        });
        EndFile();
        return isDone && isRemoved;
    }

    /// <summary>The names for new files under which something was sent already.</summary>
    private readonly HashSet<string> _begun = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="known">The file with this name that the user has agreed to replace, or null when there was none. After an error the directory is read again, and there can be another one.</param>
    private void Copy(FileItem source, Place place, string name, FileItem? known)
    {
        ReportFile(0);
        string whole = PathUtil.Combine(place.Path, name);
        DeviceEntry? old = place.Find(name);
        if (known is not null && old is not null && (old.Size, old.Modified?.Ticks ?? 0) != (known.Length, known.ModifiedUtcTicks)) throw new IOException($"It was changed on the device meanwhile, so it was not replaced: {whole}");
        using var input = new FileStream(PathUtil.Extended(source.FullPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        long length = input.Length, done = 0;
        // The beginning of this copy can be there after an error. That is replaced like an old version, but nothing else.
        if (known is null && old is not null && (!_begun.Contains(whole) || old.Size > length)) throw new IOException($"A file with this name has come to the device meanwhile: {whole}");
        DateTime? modified = null;
        try { modified = File.GetLastWriteTimeUtc(input.SafeFileHandle); }
        catch (ArgumentOutOfRangeException) { } // some programs write dates after the year 9999 by mistake
        // The old file stays until the new one is complete.
        string first = old is null ? name : Temporary(name), path = PathUtil.Combine(place.Path, first);
        // Until the device has said that a copy with the real name is there, a file of that name could be one of its own.
        if (old is null) _begun.Add(path); else _unwanted[path] = null;
        string id;
        try
        {
            id = Device.Connection.Write(place.Id, first, length, modified, buffer =>
            {
                Checkpoint();
                int count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, length - done));
                if (count == 0 && done < length) throw new IOException($"Another program has shortened the file while it was copied: {source.FullPath}");
                ReportFile(Math.Min(done += count, source.Length));
                return count;
            });
        }
        catch
        {
            place.Forget();
            throw;
        }
        DeviceEntry? arrived = new(id, first, false, length, modified);
        try
        {
            _unwanted[path] = arrived;
            arrived = Device.Connection.Get(id);
            if (arrived is not null) _unwanted[path] = arrived;
            if (arrived?.Size != length) throw new IOException($"The copy did not arrive completely: {source.FullPath}");
            if (Verify) VerifyCopy(source, id);
            Checkpoint(); // the last moment in which nothing is lost
            if (old is not null)
                lock (_swapping)
                {
                    Token.ThrowIfCancellationRequested();
                    Swap(id, first, old, name);
                }
        }
        catch (SwapException)
        {
            _unwanted.Remove(path);
            _unwanted.Remove(whole);
            place.Forget();
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            place.Forget();
            try { Device.Connection.Delete(id); }
            catch (IOException) { throw new IOException($"{e.Message}\n\nThis copy could not be deleted, and is still on the device: {path}", e); }
            _unwanted.Remove(path);
            throw new IOException($"{e.Message}\n\nThis copy was deleted from the device.", e);
        }
        _unwanted.Remove(path);
        _unwanted.Remove(whole); // it can have been that of a bad copy from the last try
        place.Entries.RemoveAll(e => e.Id == old?.Id);
        place.Entries.Add(arrived! with { Name = name });
    }

    /// <summary>Both versions are on the device, and at least one has another name. So neither may be deleted without looking.</summary>
    /// <param name="fresh">The name of the new version before.</param>
    /// <param name="aside">The name of the old version now.</param>
    private sealed class SwapException(string message, string fresh, string aside, Exception inner) : IOException(message, inner)
    {
        public string Fresh => fresh;
        public string Aside => aside;
    }

    /// <summary>"Retry" after such an error goes on where it has ended, instead of sending the file once more.</summary>
    private void FinishSwap(Place place, SwapException swap, string name)
    {
        lock (_swapping)
        {
            Token.ThrowIfCancellationRequested();
            try
            {
                DeviceEntry? fresh = place.Find(swap.Fresh), there = place.Find(name);
                // The old one can have got its name back after all, when only the answer of the device was lost.
                if (fresh is not null && there is not null) Swap(fresh.Id, swap.Fresh, there, name);
                else if (fresh is not null) Name(fresh.Id, name);
                else if (there is null) throw new FileNotFoundException($"The new version is not on the device any more: {name}");
                if (place.Find(swap.Aside) is { } old) Device.Connection.Delete(old.Id);
            }
            finally { place.Forget(); }
        }
    }

    private void Name(string id, string name)
    {
        Device.Connection.Rename(id, name);
        if (!name.Equals(Device.Connection.Get(id)?.Name, StringComparison.OrdinalIgnoreCase)) throw new IOException("The device has not given the file its new name.");
    }

    /// <summary>The new file takes the name of the old one. In every moment one of them is there as a whole.</summary>
    /// <param name="fresh">The name that the new one has so far.</param>
    private void Swap(string id, string fresh, DeviceEntry old, string name)
    {
        IDeviceConnection device = Device.Connection;
        string aside = Temporary(name);
        try { device.Rename(old.Id, aside); }
        catch (IOException e) { throw new IOException($"The device does not let the old file be replaced. Delete it first: {name}\n\n{e.Message}", e); }
        try { Name(id, name); }
        catch (IOException e)
        {
            try { device.Rename(old.Id, name); }
            catch (IOException) { throw new SwapException($"{name} could not be replaced: {e.Message}\n\nThe old file is on the device with the name {aside}, and the new one beside it with the name {fresh}.", fresh, aside, e); }
            throw;
        }
        try { device.Delete(old.Id); }
        catch (IOException e) { throw new SwapException($"{name} was replaced, but the old version could not be deleted. It is still on the device with the name {aside}: {e.Message}", fresh, aside, e); }
    }

    /// <summary>With the same ending, because phones go by that when they look for pictures.</summary>
    private static string Temporary(string name) => $"~{Guid.NewGuid().ToString("N")[..TemporaryLength]}{LongNames.EndingOf(name)}";
    private const int TemporaryLength = 12;
    private static bool IsTemporary(string name) => Path.GetFileNameWithoutExtension(name) is ['~', .. { Length: TemporaryLength } number] && number.All(char.IsAsciiHexDigitLower);

    private void VerifyCopy(FileItem source, string id)
    {
        _verifying = true;
        try
        {
            using Stream copy = Device.Connection.Read(id);
            bool isSame = CopyCheck.IsSame(copy, source.FullPath, done =>
            {
                ReportFile(source.Length + Math.Min(done, source.Length));
                Checkpoint();
            });
            if (!isSame) throw new IOException($"The copy is not the same as the original: {source.FullPath}");
        }
        finally { _verifying = false; }
    }
}
