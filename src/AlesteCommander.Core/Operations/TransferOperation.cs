using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using AlesteCommander.Core.Files;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Core.Operations;

/// <summary>Copies or moves files and directory trees.</summary>
public sealed partial class TransferOperation(IReadOnlyList<TransferItem> items, bool move) : FileOperation
{
    private const int MoveReplaceExisting = 0x1, MoveWriteThrough = 0x8;
    private const int ErrorNotSameDevice = 17;
    private const FileShare ShareAll = FileShare.ReadWrite | FileShare.Delete;

    private ConflictChoice? _conflictForAll;
    /// <summary>The answer for files that nobody thought of when the other one was given.</summary>
    private ConflictChoice? _unforeseenForAll;
    /// <summary>The answer for files that can only be written into.</summary>
    private ConflictChoice? _riskyForAll;
    /// <summary>What this operation has put there: files, and directories that were moved as a whole. Null as long as no two items can meet.</summary>
    private HashSet<string>? _arrived;
    private volatile bool _verifying;
    /// <summary>Directories into which an administrator may write for this operation, with everything below them.</summary>
    private readonly HashSet<string> _writable = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Directories in which the user is known to be able to make files.</summary>
    private readonly HashSet<string> _open = new(StringComparer.OrdinalIgnoreCase);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string source, string target, int flags);

    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, DeleteRight = 0x00010000, ReadAttributes = 0x80, WriteAttributes = 0x100, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const uint GetReparsePoint = 0x000900A8, SetReparsePoint = 0x000900A4;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileTime(SafeFileHandle file, in long created, nint accessed, nint written);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(SafeFileHandle device, uint code, byte* input, int inputSize, byte* output, int outputSize, out int returned, nint overlapped);

    public override string Title => _verifying ? "Verify" : move ? "Move" : "Copy";
    public override string Subject => Describe(items);
    public override int Passes => Verify ? 2 : 1;

    /// <summary>Reads every copied file back and compares it, before the original of a move is deleted. Renaming on one volume copies nothing.</summary>
    public bool Verify { get; init; }

    /// <summary>For tests: called with the path of a finished copy, before it is verified.</summary>
    internal Action<string>? Copied { get; init; }

    /// <summary>Tests give their own, because not every drive refuses this.</summary>
    internal Action<FileInfo, FileSecurity> SetRights { get; init; } = WriteRights;
    internal static void WriteRights(FileInfo file, FileSecurity rights) => file.SetAccessControl(rights);

    /// <summary>Applied to every conflict without asking, used by directory synchronisation.</summary>
    public ConflictChoice? Policy { init => _conflictForAll = value; }

    /// <summary>What was at each target when the user decided about the policy, or null where nothing was. It does not cover other files, so these are asked about.</summary>
    public IReadOnlyDictionary<string, FileItem?>? Known { private get; init; }

    /// <summary>Copies one file. Tests give their own, which loses the connection.</summary>
    internal Action<string, string, int, Action<long>> CopyFile { get; init; } = FileCopy.Run;

    /// <summary>For tests: how long to wait before it is tried again to remove unfinished copies.</summary>
    internal Func<int, TimeSpan>? RemovalPause { get; init; }

    /// <summary>New copies that are incomplete and could not be deleted when the connection was lost, with the source and the number of questions until then.</summary>
    private readonly Dictionary<string, (string Source, int Questions)> _unfinished = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The same with temporary names, which nobody else uses.</summary>
    private readonly List<string> _litter = [];

    private void Drop(string temporary)
    {
        if (!Discard(temporary)) _litter.Add(temporary);
    }

    protected override void Execute()
    {
        OperationCanceledException? cancelled = null;
        List<(string Path, string? Source)> left = [];
        try { TransferAll(); }
        catch (OperationCanceledException e) { cancelled = e; }
        finally
        {
            left = [.. _unfinished.Select(u => (u.Key, (string?)u.Value.Source)).Concat(_litter.Select(l => (l, (string?)null))).Where(f => !Leftovers.TryRemove(f.Item1, f.Item2))];
            Leftovers.RemoveLater(left, RemovalPause);
        }
        // Nobody would look for them, whether the error was skipped or the operation cancelled.
        var messages = new List<string>();
        if (_rescued.Count > 0)
            messages.Add("These files are damaged or gone, because they were being written into when that failed or was cancelled. Each complete new version is in the temporary file beside it:\n\n"
                + string.Join("\n\n", _rescued.Select(r => $"{r.Key}\n{r.Value}")));
        if (left.Count > 0)
            messages.Add("The connection was lost while these copies were written. They are incomplete, and will be removed as soon as the server allows it, if Aleste Commander is still open then:\n\n" + string.Join("\n", left.Select(f => f.Path)));
        if (messages.Count > 0) throw new InvalidOperationException(string.Join("\n\n", messages));
        if (cancelled is not null) throw cancelled;
    }

    private void TransferAll()
    {
        var work = new List<(FileItem Source, string Target, string Volume, bool Rename)>();
        var volumes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string VolumeOf(string path)
        {
            string directory = Path.GetDirectoryName(path) ?? path;
            return volumes.TryGetValue(directory, out string? volume) ? volume : volumes[directory] = Volume.Of(directory);
        }
        // One place can have several paths, by two letters for one server, a letter and a share, or a link. The last name stays as it is: a link is moved itself.
        var places = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Real(string path)
        {
            if (Path.GetDirectoryName(path) is not { } directory) return path;
            if (!places.TryGetValue(directory, out string? place)) places[directory] = place = NativeFind.FinalPath(PathUtil.WithSlash(directory)) ?? Real(directory);
            return PathUtil.Combine(place, PathUtil.FileName(path));
        }
        IsCounting = true;
        using var ahead = new ReadAhead(NativeFind.List, Token);
        foreach (var (item, known) in items.Zip(ReadAhead.Get([.. items.Select(i => i.Source)], NativeFind.Get, Token)))
        {
            FileItem? source = known;
            if (source is null && !Attempt(item.Source, () => source = NativeFind.Find(item.Source) ?? throw new FileNotFoundException("Source not found: " + item.Source)))
                continue;
            Reached(item.Source);
            // Changing only the case of a name is a valid move onto itself.
            bool sameFile = PathUtil.Same(item.Source, item.Target);
            if (sameFile && !(move && item.Source != item.Target))
                throw new IOException($"Source and target are the same: {item.Source}");
            string from = Real(item.Source), to = Real(item.Target);
            if (!sameFile && PathUtil.Same(from, to))
                throw new IOException($"Source and target are the same, only by another path: {item.Source} and {item.Target}");
            if (source!.IsDirectory && !source.IsLink && !sameFile && (PathUtil.IsInside(item.Target, item.Source) || PathUtil.IsInside(to, from)))
                throw new IOException($"A directory cannot be {(move ? "moved" : "copied")} into itself: {item.Source}");
            string volume = VolumeOf(item.Target);
            work.Add((source, item.Target, volume, move && VolumeOf(item.Source).Equals(volume, StringComparison.OrdinalIgnoreCase)));
        }

        if (CanMeet(work.Select(w => w.Target))) _arrived = new(StringComparer.OrdinalIgnoreCase);

        // Renames on one volume move no data, so only real copies are measured.
        var needed = new Dictionary<string, (string Directory, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        AddTotals(work.Count(w => w.Rename), 0);
        var copies = work.FindAll(w => !w.Rename);
        FileItem?[] existing = ReadAhead.Get([.. copies.Select(w => w.Target)], NativeFind.Get, Token);
        ahead.Expect(copies.Zip(existing).SelectMany(w => InBoth(w.First.Source, w.First.Target, w.Second)));
        foreach (var ((source, target, volume, _), old) in copies.Zip(existing))
            needed[volume] = (Path.GetDirectoryName(target)!, needed.GetValueOrDefault(volume).Bytes + Measure(source, target, old, ahead));
        IsCounting = false;
        foreach (var (volume, (directory, bytes)) in needed) CheckFreeSpace(volume, directory, bytes);

        foreach (var (source, target, _, rename) in work)
        {
            Checkpoint();
            Touch(Path.GetDirectoryName(target));
            if (move) Touch(Path.GetDirectoryName(source.FullPath));
            string parent = Path.GetDirectoryName(target)!;
            if (!MakeDirectory(parent, target, out _)) continue;
            Transfer(source, target, rename);
        }
    }

    /// <summary>True when two items have the same target, such as search results of the same name, or one lies in that of another.</summary>
    private static bool CanMeet(IEnumerable<string> targets)
    {
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string target in targets)
            if (!all.Add(target)) return true;
        return all.Any(t => Path.GetDirectoryName(t) is { } parent && IsBelow(parent, all));
    }

    /// <summary>The directories that Measure will ask for: also that at the target when there is one, because its files may be replaced.</summary>
    private static IEnumerable<(string Path, bool IsDeep)> InBoth(FileItem source, string target, FileItem? existing) =>
        source is not { IsDirectory: true, IsLink: false } ? [] : existing is { IsDirectory: true } ? [(target, false), (source.FullPath, false)] : [(source.FullPath, true)];

    /// <summary>Adds the source to the totals. Returns the space it takes at the target at least.</summary>
    private long Measure(FileItem source, string target, FileItem? existing, ReadAhead ahead)
    {
        Checkpoint();
        CurrentFile = source.FullPath;
        if (!source.IsDirectory || source.IsLink)
        {
            AddTotals(1, source.Length * Passes);
            return SpaceFor(source, existing);
        }
        if (existing is not { IsDirectory: true })
        {
            return ListingService.Measure(source.FullPath, ahead, (files, bytes) => { AddTotals(files, bytes * Passes); Checkpoint(); }).Bytes;
        }
        long needed = 0;
        try
        {
            var there = new Dictionary<string, FileItem>(StringComparer.OrdinalIgnoreCase);
            foreach (FileItem item in ahead.List(target, isDeep: false)) there[item.Name] = item;
            List<FileItem> children = ahead.List(source.FullPath, isDeep: false);
            ahead.Expect(children.SelectMany(c => InBoth(c, PathUtil.Combine(target, c.Name), there.GetValueOrDefault(c.Name))));
            foreach (FileItem child in children)
                needed += Measure(child, PathUtil.Combine(target, child.Name), there.GetValueOrDefault(child.Name), ahead);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // reported when its turn comes
        return needed;
    }

    /// <summary>Skipped files need no space, and overwritten ones give theirs back. While the answer is open, the smaller need counts.</summary>
    private long SpaceFor(FileItem source, FileItem? existing)
    {
        if (existing is null) return source.Length;
        long overwriting = source.Length - existing.Length;
        return _conflictForAll switch
        {
            ConflictChoice.OverwriteAll => overwriting,
            ConflictChoice.OverwriteOlder => existing.ModifiedUtcTicks < source.ModifiedUtcTicks ? overwriting : 0,
            ConflictChoice.OverwriteOtherSize => overwriting, // nothing when both have the same
            ConflictChoice.SkipAll => 0,
            ConflictChoice.RenameAll => source.Length,
            _ => Math.Min(0, overwriting),
        };
    }

    internal static void CheckFreeSpace(string volume, string directory, long needed)
    {
        // What a server says about its space is not always what counts for the user.
        if (!PathUtil.IsUnc(volume) && Volume.FreeSpace(directory) is { } free && free < needed)
            throw new IOException($"Not enough free space on {volume.TrimEnd('\\')} Needed: {SizeFormat.Format(needed)}, free: {SizeFormat.Format(free)}.");
    }

    /// <summary>Returns true when the source was handled completely (and is gone after a move).</summary>
    /// <param name="rename">Source and target seem to lie on the same volume, so that a move needs no copy.</param>
    private bool Transfer(FileItem source, string target, bool rename)
    {
        Checkpoint();
        if (PathUtil.Same(source.FullPath, target)) return ChangeCase(source, target);
        FileItem? existing = null;
        bool LookAgain() => Attempt(target, () => { existing = NativeFind.Find(target); Reached(target); });
        if (!LookAgain()) return source is { IsDirectory: true, IsLink: false } ? false : Leave();

        if (source.IsDirectory && !source.IsLink)
        {
            if (existing is { IsDirectory: false })
                return Attempt(target, () => throw new IOException($"A file with the name of the directory exists: {target}"));
            if (move)
            {
                bool asWhole = rename && existing is null;
                if (asWhole) BeginFile(source.FullPath, 0);
                Rights rights = Rights.Own;
                bool handled = Attempt(source.FullPath, () =>
                {
                    // Asked before anything is copied, and about the whole directory, because the answer counts for everything in it.
                    rights = RightsToRemove(source.FullPath);
                    // As administrator it is copied and then removed: with a rename it would keep the rights from the old place.
                    if (asWhole) rename = rights == Rights.Own && !Administrator.IsClosed(Path.GetDirectoryName(target)!, forDirectories: true) && Rename(source.FullPath, target, replace: false);
                });
                bool isDone = handled && asWhole && rename;
                if (isDone) _arrived?.Add(target);
                if (isDone || !handled || rights == Rights.None)
                {
                    if (asWhole) EndFile();
                    return isDone;
                }
                if (asWhole) CountAsCopy(source, target);
            }
            return TransferTree(source, target, existing, rename);
        }

        bool Leave()
        {
            BeginFile(source.FullPath, rename ? 0 : source.Length * Passes);
            EndFile();
            return false;
        }
        bool mayWriteInto = false, isWritable = false;
        string directory = Path.GetDirectoryName(target)!;
        if (existing is not null)
        {
            if (existing.IsDirectory)
                return Attempt(target, () => throw new IOException($"A directory with the name of the file exists: {target}"));
            bool isClosed = (source.IsDirectory || !_open.Contains(directory)) && Administrator.IsClosed(directory, source.IsDirectory);
            // An old file that the user may write into needs no administrator, but it has to be written into, and that is a risk.
            bool IsWritable(FileItem? old) => isClosed && old is { IsLink: false } && !source.IsLink && !HasAgreed(_writable, directory) && Administrator.MayWriteInto(old.FullPath);
            isWritable = IsWritable(existing);
            if (!Resolve(source, existing, isClosed ? !isWritable : rename, ref target, out mayWriteInto)) return Leave();
            directory = Path.GetDirectoryName(target)!;
            if (!LookAgain()) return Leave();
            isWritable = IsWritable(existing);
        }
        // Both are asked before anything is copied. Whoever wants to skip the file then finds no copy of it.
        Rights toRemove = Rights.Own, toWrite = Rights.Own;
        if (move && !Attempt(source.FullPath, () => toRemove = RightsToRemove(source.FullPath)) || toRemove == Rights.None) return Leave();
        if (!isWritable && !Attempt(target, () => toWrite = RightsToWrite(directory, source.IsDirectory)) || toWrite == Rights.None) return Leave();
        bool asAdministrator = toWrite == Rights.Administrator;
        if (rename && (asAdministrator || isWritable || toRemove == Rights.Administrator))
        {
            rename = false;
            CountAsCopy(source, target);
        }
        BeginFile(source.FullPath, rename ? 0 : source.Length * Passes);
        string finalTarget = target;
        bool arrived = false, isLeft = false;
        (long, long)? copied = null; // the state of the source that has arrived at the target
        bool done = Attempt(source.FullPath, () =>
        {
            // When the source could be copied but not deleted, Retry only deletes it. What was written to it since then is copied first.
            var now = NativeFind.Stamp(source.FullPath);
            if (!arrived || (!source.IsDirectory && now is not null && now != copied))
            {
                FileItem? there = existing is not null || arrived ? NativeFind.Find(finalTarget) : null;
                if (rename)
                {
                    if (there is not null) Unprotect(there);
                    if (Rename(source.FullPath, finalTarget, there is not null)) { arrived = true; return; }
                    rename = false;
                    CountAsCopy(source, finalTarget);
                    BeginFile(source.FullPath, source.Length * Passes);
                }
                if (there is null && _unfinished.TryGetValue(finalTarget, out var unfinished))
                {
                    if (unfinished.Questions == Questions || NativeFind.Find(finalTarget) is null || CopyCheck.IsPart(source.FullPath, finalTarget)) { if (!Discard(finalTarget)) File.Delete(PathUtil.Extended(finalTarget)); } // or says why not
                    else if (NativeFind.Find(finalTarget) is { } left)
                    {
                        // The user had time to put something else there, and has done so.
                        if (!Resolve(source, left, rename: false, ref finalTarget, out mayWriteInto)) { isLeft = true; return; }
                        _unfinished.Remove(left.FullPath);
                        (existing, there) = (left, NativeFind.Find(finalTarget));
                    }
                }
                // Asked again, because after "Retry" the helper may be gone and another one is needed. The user is not, who has agreed before.
                Rights rights = asAdministrator ? RightsToWrite(directory, source.IsDirectory) : Rights.Own;
                if (rights == Rights.None) { isLeft = true; return; }
                if (rights == Rights.Administrator) CopyAsAdministrator(source, finalTarget, there);
                else if (source.IsLink && source.IsDirectory) CopyDirectoryLink(source, finalTarget);
                else if (there is not null) Replace(source, there, mayWriteInto);
                else CopyOne(source, finalTarget, overwrite: false);
                (arrived, copied) = (true, now);
                _unfinished.Remove(finalTarget);
                if (_rescued.Remove(finalTarget, out string? superfluous)) Drop(superfluous);
            }
            if (!move) return;
            if (!source.IsDirectory && NativeFind.Stamp(source.FullPath) is { } later && later != copied)
                throw new IOException($"Another program has written to the file while it was copied, so the original was not deleted. \"Retry\" copies it again: {source.FullPath}");
            using SafeFileHandle? held = existing is null ? null : Hold(finalTarget, OpenReparsePoint); // a link that was moved may lead nowhere
            isLeft = !Remove(source.FullPath, () => DeleteSource(source));
        });
        if (arrived) _arrived?.Add(finalTarget);
        EndFile();
        return done && !isLeft;
    }

    /// <summary>Changes only upper and lower case in a name. Source and target are one here, so copying and then removing would delete it.</summary>
    private bool ChangeCase(FileItem source, string target)
    {
        BeginFile(source.FullPath, 0);
        Rights rights = Rights.Own;
        bool isDone = Attempt(source.FullPath, () =>
        {
            rights = RightsToRemove(source.FullPath);
            if (rights == Rights.Own) rights = RightsToWrite(Path.GetDirectoryName(target)!, source.IsDirectory);
            if (rights == Rights.Own) Rename(source.FullPath, target, replace: false);
            else if (rights == Rights.Administrator) Helper.ChangeCase(Administrator.PlaceOf(source.FullPath) ?? throw new IOException("Not found: " + source.FullPath), PathUtil.FileName(target));
        }) && rights != Rights.None;
        if (isDone) _arrived?.Add(target);
        EndFile();
        return isDone;
    }

    /// <summary>Corrects the totals for an item that was taken for a mere rename.</summary>
    private void CountAsCopy(FileItem source, string target)
    {
        using var ahead = new ReadAhead(NativeFind.List, Token);
        AddTotals(-1, 0);
        Measure(source, target, NativeFind.Get(target), ahead);
    }

    private bool TransferTree(FileItem source, string target, FileItem? existing, bool rename)
    {
        bool targetExists = existing is not null;
        bool byAdministrator = false;
        if (!targetExists && !MakeDirectory(target, target, out byAdministrator)) return false;
        List<FileItem> children = [];
        if (!Attempt(source.FullPath, () => children = NativeFind.List(source.FullPath, Token))) return false;
        Reached(source.FullPath);
        // Directories of Linux can hold "readme" beside "README", which meet here.
        if (_arrived is null && children.DistinctBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Count() < children.Count) _arrived = new(StringComparer.OrdinalIgnoreCase);
        bool complete = true;
        foreach (FileItem child in children)
            complete &= Transfer(child, PathUtil.Combine(target, child.Name), rename);

        if (!targetExists)
            Attempt(target, () =>
            {
                Rights rights = byAdministrator ? RightsToWrite(target, forDirectories: false) : Rights.Own;
                if (rights == Rights.Own) Dress(target, source.ModifiedUtcTicks, source.Attributes);
                else if (rights == Rights.Administrator) Helper.Dress(PlaceOfDirectory(target), source.ModifiedUtcTicks, source.Attributes);
            });
        if (!move || !complete) return complete;
        bool isRemoved = true;
        return Attempt(source.FullPath, () =>
        {
            // An existing directory can be a link to another computer, and nobody else has asked that one when there was nothing to move.
            bool mayAsk = existing is not null && Links.WhyClosed(existing) is null;
            if (mayAsk && children.Count == 0 && Look(source.FullPath, target).IsSame)
                throw new IOException($"Source and target are the same directory, only by another path: {source.FullPath} and {target}");
            using SafeFileHandle? held = mayAsk ? Hold(target, 0) : null;
            isRemoved = Remove(source.FullPath, () => DeleteSource(source));
        }) && isRemoved;
    }

    /// <summary>Gives a new directory the time and the attributes of the old one, after its contents have come.</summary>
    private static void Dress(string directory, long modifiedUtcTicks, FileAttributes attributes)
    {
        var info = new DirectoryInfo(PathUtil.Extended(directory));
        if (modifiedUtcTicks > 0) info.LastWriteTimeUtc = new DateTime(modifiedUtcTicks, DateTimeKind.Utc);
        info.Attributes = ForDirectory(attributes);
    }

    internal static FileAttributes ForDirectory(FileAttributes attributes) => attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System) | FileAttributes.Directory;

    private static string PlaceOfDirectory(string directory) => Administrator.PlaceOfDirectory(directory) ?? throw new IOException("Not found: " + directory);

    /// <summary>With whose rights files can be made in a directory, or links to directories. They are different rights: every user may make directories in "C:\", but no files.</summary>
    private Rights RightsToWrite(string directory, bool forDirectories)
    {
        if (!forDirectories && _open.Contains(directory)) return Rights.Own;
        Rights rights = AskForRights(_writable, directory, () => Administrator.IsClosed(directory, forDirectories), QuestionToWrite(directory), directory);
        if (rights == Rights.Own && !forDirectories) _open.Add(directory);
        return rights;
    }

    private static string QuestionToWrite(string directory) => $"You need administrator rights to write into this directory:\n\n{directory}";

    /// <summary>Makes a directory and those above it, as administrator when the rights of the user do not suffice. Returns false when that was skipped.</summary>
    /// <param name="shown">What it is made for.</param>
    private bool MakeDirectory(string directory, string shown, out bool byAdministrator)
    {
        Rights rights = Rights.Own;
        bool isMade = Attempt(shown, () =>
        {
            string path = PathUtil.Extended(directory);
            try { Directory.CreateDirectory(path); rights = Rights.Own; return; }
            catch (UnauthorizedAccessException) { }
            string above = directory;
            while (!Directory.Exists(PathUtil.Extended(above)) && Path.GetDirectoryName(above) is { } next) above = next;
            rights = AskForRights(_writable, above, () => Administrator.IsClosed(above, forDirectories: true), QuestionToWrite(above), above);
            if (rights == Rights.Own) Directory.CreateDirectory(path); // says why when it is something else
            else if (rights == Rights.Administrator) Helper.CreateDirectory(PathUtil.Combine(PlaceOfDirectory(above), directory[PathUtil.WithSlash(above).Length..]));
        });
        if (isMade) Reached(directory);
        byAdministrator = rights == Rights.Administrator;
        return isMade && rights != Rights.None;
    }

    /// <summary>
    /// Copies into a directory that the administrator has made beside the target and that is open for this user. From there the administrator puts the finished copy in its place,
    /// so an old file stays until then. One that is in use is not replaced, and never written into.
    /// </summary>
    private void CopyAsAdministrator(FileItem source, string target, FileItem? old)
    {
        if (old is { IsLink: false } && source.IsLink && LeadsTo(source, old)) throw new IOException($"The link leads to the file that it would replace: {source.FullPath}");
        string place = PlaceOfDirectory(Path.GetDirectoryName(target)!), stage = Helper.Stage(place), name = PathUtil.FileName(target), staged = PathUtil.Combine(stage, name);
        // When it is in the directory of the source as well, both directories are one. Two files with different names can still be meant.
        if (old is not null && PathUtil.FileName(source.FullPath).Equals(name, StringComparison.OrdinalIgnoreCase) && NativeFind.Get(PathUtil.Combine(Path.GetDirectoryName(source.FullPath)!, PathUtil.FileName(stage))) is not null)
            throw new IOException($"Source and target are the same file, only by another path: {source.FullPath} and {target}");
        try
        {
            if (source.IsLink && source.IsDirectory) CopyDirectoryLink(source, staged);
            else
            {
                CopyOne(source, staged, overwrite: false, target);
                if (old is not null && !source.IsLink) FileCopy.Flush(staged);
            }
            Helper.Put(staged, PathUtil.Combine(place, name), old is not null);
        }
        catch
        {
            Discard(staged); // the helper removes what cannot be deleted here
            throw;
        }
    }

    /// <summary>True: write to the (possibly renamed) target. False: skip the file.</summary>
    /// <param name="mayWriteInto">The user knows that the old file is lost when the copy fails, and wants it nevertheless.</param>
    private bool Resolve(FileItem source, FileItem existing, bool rename, ref string target, out bool mayWriteInto)
    {
        while (true)
        {
            string? newName = null, note = WhyUnforeseen(existing);
            ConflictChoice choice;
            // Who wants old files overwritten does not think of these.
            bool isOther = note is not null && _conflictForAll?.MayOverwriteOthers() == true;
            ConflictChoice? all = isOther ? _unforeseenForAll : _conflictForAll;
            bool isOlder = existing.ModifiedUtcTicks < source.ModifiedUtcTicks, isOtherSize = existing.Length != source.Length;
            bool mayReplace = all switch { null or ConflictChoice.OverwriteAll => true, ConflictChoice.OverwriteOlder => isOlder, ConflictChoice.OverwriteOtherSize => isOtherSize, _ => false };
            string? risk = null;
            FileItem old = existing;
            if (!rename && mayReplace && !Attempt(old.FullPath, () => risk = WhyRisky(source, old))) { mayWriteInto = false; return false; }
            // Nor of these, which are another matter: an answer for the ones does not count for the others.
            bool isRisk = risk is not null && all is not null;
            if (isRisk) all = _riskyForAll;
            mayWriteInto = risk is not null;
            if (all is { } known) choice = known;
            else (choice, newName) = Prompts.OnConflict(this, new Conflict(source, existing, note is null ? risk : risk is null ? note : $"{note} {risk}"));
            if (choice.IsForAll())
            {
                if (isRisk) _riskyForAll = choice; else if (isOther) _unforeseenForAll = choice; else _conflictForAll = choice;
            }
            switch (choice)
            {
                case ConflictChoice.Overwrite or ConflictChoice.OverwriteAll: return true;
                case ConflictChoice.OverwriteOlder: return isOlder;
                case ConflictChoice.OverwriteOtherSize: return isOtherSize;
                case ConflictChoice.Skip or ConflictChoice.SkipAll: return false;
                case ConflictChoice.RenameAll: (target, mayWriteInto) = (PathUtil.UniqueName(target), false); return true;
                case ConflictChoice.Rename:
                    mayWriteInto = false;
                    if (string.IsNullOrWhiteSpace(newName)) { target = PathUtil.UniqueName(target); return true; }
                    target = Path.Combine(Path.GetDirectoryName(target)!, newName);
                    if (NativeFind.Get(target) is not { } next) return true;
                    existing = next;
                    continue;
                default: throw new OperationCanceledException();
            }
        }
    }

    /// <summary>Why a general answer such as "overwrite all" was not meant for this file. Null when it was.</summary>
    private string? WhyUnforeseen(FileItem existing)
    {
        if (_unfinished.ContainsKey(existing.FullPath)) return "It has come there while the connection was lost, or is an incomplete copy from that time.";
        if (_arrived is not null && IsBelow(existing.FullPath, _arrived)) return "This operation itself has just put it there. It has the same name as the next one.";
        if (Known is null || (Known.GetValueOrDefault(existing.FullPath) is { } known && (known.Length, known.ModifiedUtcTicks) == (existing.Length, existing.ModifiedUtcTicks))) return null;
        return "It is new, or was changed after the directories had been compared.";
    }

    internal static void Unprotect(FileItem file)
    {
        if (file.IsReadOnly || file.IsHidden || file.IsSystem) File.SetAttributes(PathUtil.Extended(file.FullPath), FileAttributes.Normal);
    }

    /// <summary>
    /// Copies over an existing file. That one stays until the new one is complete: a source that can only be read in part would otherwise cost both.
    /// The copy is only written into the old file when the user has agreed to that, and with links.
    /// </summary>
    private void Replace(FileItem source, FileItem old, bool mayWriteInto)
    {
        if (PathUtil.FileName(source.FullPath).Equals(PathUtil.FileName(old.FullPath), StringComparison.OrdinalIgnoreCase) && Look(source, old).IsSame)
            throw new IOException($"Source and target are the same file, only by another path: {source.FullPath} and {old.FullPath}");
        if (source.IsLink || old.IsLink)
        {
            if (source.IsLink && !old.IsLink && LeadsTo(source, old)) throw new IOException($"The link leads to the file that it would replace: {source.FullPath}");
            WriteInto(source, old);
        }
        else if (WhyRisky(source, old, isKnown: mayWriteInto) is not { } risk) ReplaceWhole(source, old);
        else if (mayWriteInto) WriteInto(source, old);
        else throw new IOException($"{risk} {old.FullPath}");
    }

    /// <summary>Asks no other computer than those of the two files, because a link can be made up.</summary>
    internal static bool LeadsTo(FileItem link, FileItem file)
    {
        PathTrace trace = Links.Of(link.FullPath);
        return PathUtil.Same(trace.Place, file.FullPath)
            || (trace.End == PathEnd.There && NativeFind.FinalPath(trace.Place) is { } place && PathUtil.Same(place, NativeFind.FinalPath(file.FullPath) ?? ""));
    }

    private void WriteInto(FileItem source, FileItem old)
    {
        // A source that cannot be read must not cost the old file its protection.
        if (!source.IsLink) File.OpenHandle(PathUtil.Extended(source.FullPath), FileMode.Open, FileAccess.Read, ShareAll).Dispose();
        ReportFile(0);
        Unprotect(old);
        CopyOne(source, old.FullPath, overwrite: true);
    }

    /// <summary>From this size on, it is found out before copying whether the old file can be replaced. For smaller ones the questions would take longer than a second copy.</summary>
    internal long LargeFile { get; init; } = 16L << 20;

    /// <summary>Why the old file cannot stay until the new one is complete. Null when it can, as far as that can be told before copying.</summary>
    /// <param name="isKnown">It was so before, and the user has agreed.</param>
    private string? WhyRisky(FileItem source, FileItem old, bool isKnown = false)
    {
        if (source.IsLink || old.IsLink) return null;
        string? reason = old.Attributes.HasFlag(FileAttributes.Encrypted) ? "it is encrypted" // only the old file knows for whom
            : !Look(source, old).MayDelete ? "its directory does not allow new files or deleting them"
            : source.Length < LargeFile ? null
            : Volume.FreeSpace(Path.GetDirectoryName(old.FullPath)!) < source.Length ? "there is no room for both versions"
            : WhyNotFree(old.FullPath, isKnown ? 1 : 6);
        return reason is null ? null : $"The new version can only be written into the old file, because {reason}. The old version is lost when that fails or is cancelled.";
    }

    /// <summary>Windows replaces no file that is open, not even when the other program allows to delete it.</summary>
    private string? WhyNotFree(string path, int tries)
    {
        const int accessDenied = 5, sharingViolation = 32;
        for (int i = 1; ; i++)
        {
            using SafeFileHandle file = CreateFile(PathUtil.Extended(path), DeleteRight, FileShare.None, 0, FileMode.Open, 0, 0);
            int error = Marshal.GetLastPInvokeError();
            if (!file.IsInvalid || error is not (accessDenied or sharingViolation)) return null;
            if (error == accessDenied) return "it may not be deleted";
            // Virus scanners and the like only look at a file for a moment.
            if (i >= tries) return "it is open in a program";
            Checkpoint();
            Token.WaitHandle.WaitOne(100);
        }
    }

    /// <summary>Finished copies that could not be written completely into the old file, by the path of that one. They are all that is left of the new version at the target.</summary>
    private readonly Dictionary<string, string> _rescued = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Copies to a temporary file first, which then takes the place of the old one. Where that is refused, the old one gets the contents of the finished copy.</summary>
    private void ReplaceWhole(FileItem source, FileItem old)
    {
        const int accessDenied = 5, sharingViolation = 32, handleDiskFull = 39, diskFull = 112;
        _litter.RemoveAll(Discard); // several unfinished copies of a large file could fill the drive
        string temporary = TemporaryIn(Path.GetDirectoryName(old.FullPath)!);
        bool hasRights = Look(source, old).HasRights, isLarge = source.Length >= LargeFile;
        // Copying into an empty file leaves alone what belongs to it. Only an empty one is compressed without writing it again.
        bool isMade = isLarge || old.Attributes.HasFlag(FileAttributes.Compressed);
        bool isDone = false;
        try
        {
            bool isReady = isMade && TakeOver(old, temporary, hasRights, SetRights, isNew: true);
            try { CopyOne(source, temporary, overwrite: isMade, old.FullPath); }
            catch (IOException e) when (FileCopy.Code(e) is accessDenied)
            {
                File.OpenHandle(PathUtil.Extended(source.FullPath), FileMode.Open, FileAccess.Read, ShareAll).Dispose(); // says so when it is the source
                throw;
            }
            catch (IOException e) when (!isLarge && FileCopy.Code(e) is handleDiskFull or diskFull)
            {
                Drop(temporary);
                WriteInto(source, old);
                return;
            }
            isReady = isMade ? isReady : TakeOver(old, temporary, hasRights, SetRights);
            Unprotect(old);
            try { isDone = isReady && Rename(temporary, old.FullPath, replace: true); }
            catch (IOException e) when (!Connection.IsLost(e)) { } // or the old one could be written into while the connection comes and goes
            if (!isDone)
            {
                Checkpoint(); // the last moment in which nothing is lost
                using (SafeFileHandle file = CreateFile(PathUtil.Extended(old.FullPath), GenericWrite, ShareAll, 0, FileMode.Open, 0, 0))
                    if (file.IsInvalid) throw FileCopy.Failure(Marshal.GetLastPInvokeError(), old.FullPath);
                // From here on the old file is lost, and maybe the source is as well. So the finished copy stays until its contents have arrived.
                try
                {
                    ReportFile(0);
                    CopyOne(new FileItem { Name = source.Name, FullPath = temporary, Length = source.Length }, old.FullPath, overwrite: true);
                }
                catch (Exception e) when (e is not IOException io || FileCopy.Code(io) != sharingViolation)
                {
                    if (_rescued.Remove(old.FullPath, out string? earlier)) Drop(earlier);
                    _rescued[old.FullPath] = temporary;
                    throw;
                }
            }
        }
        finally
        {
            if (!isDone && !_rescued.ContainsValue(temporary)) Drop(temporary);
        }
    }

    /// <param name="MayDelete">Where files may be made but not deleted, every temporary one would stay for good.</param>
    /// <param name="HasRights">The drive stores who may do what.</param>
    /// <param name="IsSame">The directory of the source is the same one by another path.</param>
    private readonly record struct Place(bool MayDelete, bool HasRights, bool IsSame);

    private readonly Dictionary<(string From, string To), Place> _places = [];

    private Place Look(FileItem source, FileItem old) => Look(Path.GetDirectoryName(source.FullPath)!, Path.GetDirectoryName(old.FullPath)!);

    /// <summary>
    /// Finds out about two directories with a temporary file in the second. When it is in the first as well, they are one directory. Nothing else tells that for sure:
    /// a drive can be reached through Linux or by two names of a server, and then has other paths, numbers and locks.
    /// </summary>
    private Place Look(string from, string to)
    {
        if (_places.TryGetValue((from, to), out Place known)) return known;
        string temporary = TemporaryIn(to), path = PathUtil.Extended(temporary);
        bool mayDelete = false, isSame = false;
        try
        {
            // It deletes itself, whatever its rights say.
            using SafeFileHandle file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, ShareAll, FileOptions.DeleteOnClose);
            mayDelete = MayDelete(path);
            using SafeFileHandle beside = CreateFile(PathUtil.Extended(PathUtil.Combine(from, PathUtil.FileName(temporary))), ReadAttributes, ShareAll, 0, FileMode.Open, 0, 0);
            isSame = !beside.IsInvalid;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && !Connection.IsLost(e)) { }
        return _places[(from, to)] = new(mayDelete, Volume.HasRights(to), isSame);
    }

    internal static string TemporaryIn(string directory) => PathUtil.Combine(directory, $"{Guid.NewGuid():N}.~tmp");

    /// <summary>False as well when another program has the file open and does not allow it.</summary>
    private static bool MayDelete(string path)
    {
        using SafeFileHandle file = CreateFile(path, DeleteRight, ShareAll, 0, FileMode.Open, 0, 0);
        return !file.IsInvalid;
    }

    internal static unsafe bool Compress(string path)
    {
        const uint setCompression = 0x0009C040;
        ushort usual = 1; // COMPRESSION_FORMAT_DEFAULT
        using SafeFileHandle file = CreateFile(path, GenericRead | GenericWrite, ShareAll, 0, FileMode.Open, 0, 0);
        return !file.IsInvalid && DeviceIoControl(file, setCompression, (byte*)&usual, sizeof(ushort), null, 0, out _, 0);
    }

    /// <summary>Gives a file what belongs to the old one and not to its contents. False when this cannot be done.</summary>
    /// <param name="isNew">The file has to be made first, and is empty.</param>
    internal static bool TakeOver(FileItem old, string temporary, bool hasRights, Action<FileInfo, FileSecurity> setRights, bool isNew = false)
    {
        string from = PathUtil.Extended(old.FullPath), to = PathUtil.Extended(temporary);
        try
        {
            if (isNew) File.OpenHandle(to, FileMode.CreateNew, FileAccess.Write, FileShare.Read).Dispose();
            // It is compressed already when its directory is.
            if (old.Attributes.HasFlag(FileAttributes.Compressed) && !File.GetAttributes(to).HasFlag(FileAttributes.Compressed) && !Compress(to)) return false;
            long created = File.GetCreationTimeUtc(from).ToFileTimeUtc();
            // .NET opens the file in another way, which takes ten times as long on a server.
            using (SafeFileHandle file = CreateFile(to, WriteAttributes, ShareAll, 0, FileMode.Open, 0, 0))
                if (file.IsInvalid || !SetFileTime(file, created, 0, 0)) return false;
            if (!hasRights || OwnRights(from) is not { } rights) return true;
            if (!MayDelete(from)) return false; // nor could the new one be deleted with these rights
            setRights(new FileInfo(to), rights);
            return true;
        }
        // The last two are what .NET says when Windows refuses for an unusual reason, and for a date that it cannot express.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException) { return false; }
    }

    /// <summary>What was allowed or forbidden for a file alone. Null when it only has what comes from its directory, which a new file there has already.</summary>
    private static FileSecurity? OwnRights(string file)
    {
        FileSecurity old = new FileInfo(file).GetAccessControl(AccessControlSections.Access);
        if (!old.AreAccessRulesProtected && old.GetAccessRules(true, false, typeof(SecurityIdentifier)).Count == 0) return null;
        var rights = new FileSecurity(); // only what is set in a new one is written
        rights.SetSecurityDescriptorSddlForm(old.GetSecurityDescriptorSddlForm(AccessControlSections.Access), AccessControlSections.Access);
        return rights;
    }

    /// <summary>Returns false when the file may still be there.</summary>
    internal static bool Discard(string temporary)
    {
        string path = PathUtil.Extended(temporary);
        // Rights can forbid the first and allow the second.
        try { File.SetAttributes(path, FileAttributes.Normal); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (Connection.IsLost(e)) return false; }
        try { File.Delete(path); return true; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <param name="shown">The name for messages, when the target has a temporary one.</param>
    private void CopyOne(FileItem source, string target, bool overwrite, string? shown = null)
    {
        bool isBegun = false;
        try
        {
            CopyFile(source.FullPath, target, FileCopy.AllowDecrypted | FileCopy.Symlink | (overwrite ? 0 : FileCopy.FailIfExists), done =>
            {
                isBegun = true; // Windows calls this only after it has made the new file
                ReportFile(Math.Min(done, source.Length));
                Checkpoint(); // also holds the copy while paused
            });
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            ReportFile(0);
            // Windows has tried to delete it as well, but does not say whether it could.
            if (isBegun && !overwrite && shown is null && !Discard(target)) _unfinished[target] = (source.FullPath, Questions);
            throw;
        }
        if (Verify && !source.IsLink) VerifyOne(source, target, shown ?? target); else Copied?.Invoke(target);
    }

    /// <summary>A copy that is not known to be good does not stay, so that nobody takes it for one.</summary>
    private void VerifyOne(FileItem source, string target, string shown)
    {
        _verifying = true;
        try
        {
            Copied?.Invoke(target);
            bool same = CopyCheck.IsSame(source.FullPath, target, done =>
            {
                ReportFile(source.Length + Math.Min(done, source.Length));
                Checkpoint();
            });
            if (!same) throw new IOException($"The copy is not the same as the original and was deleted: {shown}");
        }
        catch
        {
            ReportFile(0);
            try
            {
                File.SetAttributes(PathUtil.Extended(target), FileAttributes.Normal);
                File.Delete(PathUtil.Extended(target));
            }
            catch (IOException e) when (Connection.IsLost(e)) { if (target == shown) _unfinished[target] = (source.FullPath, Questions); }
            throw;
        }
        finally { _verifying = false; }
    }

    private static void CopyDirectoryLink(FileItem source, string target)
    {
        if (source.ReparseTag == FileItem.TagMountPoint)
        {
            CopyJunction(source.FullPath, target);
            return;
        }
        string link = new DirectoryInfo(PathUtil.Extended(source.FullPath)).LinkTarget
            ?? throw new IOException("The target of the link cannot be read: " + source.FullPath);
        Directory.CreateSymbolicLink(PathUtil.Extended(target), link);
    }

    /// <summary>
    /// A junction stays a junction, with the very same target. A symbolic link would need Developer Mode or administrator rights,
    /// and programs treat the two differently.
    /// </summary>
    private static unsafe void CopyJunction(string source, string target)
    {
        const int largest = 16 * 1024; // MAXIMUM_REPARSE_DATA_BUFFER_SIZE
        byte* data = stackalloc byte[largest];
        int size;
        // Reading where it leads needs no rights at all. Asking for more would fail at the junctions of Windows, which forbid listing.
        using (SafeFileHandle link = CreateFile(PathUtil.Extended(source), 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics | OpenReparsePoint, 0))
            if (link.IsInvalid || !DeviceIoControl(link, GetReparsePoint, null, 0, data, largest, out size, 0)) throw FileCopy.Failure(Marshal.GetLastPInvokeError(), source);

        string path = PathUtil.Extended(target);
        bool created = !Directory.Exists(path);
        Directory.CreateDirectory(path);
        try
        {
            using SafeFileHandle copy = CreateFile(path, GenericWrite, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics | OpenReparsePoint, 0);
            if (copy.IsInvalid || !DeviceIoControl(copy, SetReparsePoint, data, size, null, 0, out _, 0)) throw FileCopy.Failure(Marshal.GetLastPInvokeError(), target);
        }
        catch when (created)
        {
            Directory.Delete(path);
            throw;
        }
    }

    /// <summary>Returns false when the target lies on another volume after all, for example behind a link or in a distributed file system.</summary>
    private static bool Rename(string source, string target, bool replace)
    {
        if (MoveFileEx(PathUtil.Extended(source), PathUtil.Extended(target), MoveWriteThrough | (replace ? MoveReplaceExisting : 0))) return true;
        int error = Marshal.GetLastPInvokeError();
        return error == ErrorNotSameDevice ? false : throw FileCopy.Failure(error, LongNames.IsTooLong(PathUtil.FileName(target)) ? target : source);
    }

    /// <summary>
    /// Opens a target that was there before, so that nobody can delete it. When the source is the same file or directory by another path, which nobody can tell from others,
    /// deleting it as moved fails then, instead of deleting the only one.
    /// </summary>
    private static SafeFileHandle Hold(string target, uint flags)
    {
        const int accessDenied = 5;
        SafeFileHandle file = CreateFile(PathUtil.Extended(target), GenericRead, FileShare.ReadWrite, 0, FileMode.Open, BackupSemantics | flags, 0);
        int error = Marshal.GetLastPInvokeError();
        // The source could be read, so that a target that cannot is another one.
        if (file.IsInvalid && error != accessDenied) { file.Dispose(); throw FileCopy.Failure(error, target); }
        return file;
    }

    internal static void DeleteSource(FileItem source)
    {
        string path = PathUtil.Extended(source.FullPath);
        // This is about the link itself, not about what it leads to.
        if (source.IsReadOnly) File.SetAttributes(path, source.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal);
        if (source.IsDirectory) Directory.Delete(path, recursive: false);
        else File.Delete(path);
    }
}
