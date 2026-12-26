using System.ComponentModel;
using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Operations;

/// <summary>Reads many files, also from drives and shares that stop answering. Windows may need a minute to find that out, so they are not asked for every file.</summary>
public abstract class FileReader : FileOperation
{
    /// <summary>Drives and shares that do not answer, and why.</summary>
    private readonly Dictionary<string, string> _silent = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What was asked for each drive or share: its root, or a directory that the user has opened there.</summary>
    private readonly Dictionary<string, string> _asked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Links> _links = new(StringComparer.Ordinal);

    /// <summary>Links that were left out without an error, and where they lead. Somebody has to tell the user, who would miss these files too late.</summary>
    public List<string> LeftOut { get; } = [];

    /// <summary>These ask the disk or the network. Tests give their own answers.</summary>
    internal Func<string, FileItem?> Get { get; init; } = NativeFind.Find;
    internal Func<string, CancellationToken, List<FileItem>> List { get; init; } = NativeFind.List;

    /// <summary>Finds everything that is to be read, before the work begins.</summary>
    /// <param name="collect">Goes through one of the paths, given with its number, with ReadAhead.List for each directory.</param>
    private protected void Count(IReadOnlyList<string> paths, Action<int, FileItem, ReadAhead> collect)
    {
        IsCounting = true;
        using var ahead = new ReadAhead(List, Token);
        FileItem?[] items = ReadAhead.Get(paths, Get, Token);
        for (int i = 0; i < items.Length; i++)
        {
            string path = paths[i];
            if (items[i] is null) Attempt(path, () => items[i] = Get(path) ?? throw new FileNotFoundException("Source not found: " + path));
            if (items[i] is not null) Reached(path);
        }
        ahead.Expect(items.Where(i => i is { IsDirectory: true, IsLink: false }).Select(i => (i!.FullPath, true)));
        for (int i = 0; i < items.Length; i++)
            if (items[i] is { } item) collect(i, item, ahead);
        IsCounting = false;
    }

    internal Func<string, string?> Target { get; init; } = NativeFind.LinkTarget;
    internal Func<string, string?> Ask { get; init; } = WhySilent;

    /// <summary>So long a drive or share may be gone.</summary>
    internal TimeSpan Patience { get; init; } = TimeSpan.FromMinutes(1);
    internal TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>For the question before connecting to other computers.</summary>
    protected static List<string> PlacesOf(IEnumerable<string> paths) => [.. paths.Select(Links.RootOf).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Why the drive or share of the path is not asked any more. Null when it is.</summary>
    protected string? Silent(string path) => _silent.Count == 0 ? null : _silent.GetValueOrDefault(Links.RootOf(path));

    /// <summary>Null when a drive or share answers.</summary>
    /// <param name="place">Its root, or a directory on it. When that was deleted, the root tells.</param>
    internal static string? WhySilent(string place)
    {
        string root = Links.RootOf(place);
        try { File.GetAttributes(PathUtil.Extended(place)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return place.Length > root.Length ? WhySilent(root) : $"{root} is not there"; }
        catch (IOException e) { return e.Message; }
        catch (Exception e) when (e is UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return null;
    }

    /// <summary>Each drive or share is asked once before anything on it is, so that one that is switched off is waited for once.</summary>
    private string? AskOnce(string place)
    {
        string root = Links.RootOf(place);
        if (_asked.TryAdd(root, place) && Ask(place) is { } reason) _silent[root] = reason;
        return Silent(place);
    }

    /// <summary>For a drive that the user may have connected in the meantime.</summary>
    private void AskAgain(string path)
    {
        string root = Links.RootOf(path);
        _silent.Remove(root);
        _asked.Remove(root);
        _links.Clear(); // the way to an opened directory may end there
    }

    /// <summary>
    /// After an error: true when the drive or share had gone and answers again, so that another try makes sense. It answered before,
    /// so it may be back in a moment, and a check of some hours must not be lost for that.
    /// </summary>
    private bool CameBack(string path)
    {
        string root = Links.RootOf(path), place = _asked.GetValueOrDefault(root, root);
        if (_silent.ContainsKey(root)) return false;
        if (Ask(place) is not { } reason) return false;
        string current = CurrentFile;
        CurrentFile = $"waiting for {root}";
        for (long end = Environment.TickCount64 + (long)Patience.TotalMilliseconds; Environment.TickCount64 < end;)
        {
            Token.WaitHandle.WaitOne(Pause);
            Checkpoint();
            if (Ask(place) is not null) continue;
            CurrentFile = current;
            return true;
        }
        _silent[root] = reason;
        return false;
    }

    /// <summary>Where a path leads that stands in a list, or is found, in a directory. Asks no other computer than that of the directory.</summary>
    protected PathTrace Follow(string path, string directory)
    {
        if (!_links.TryGetValue(directory, out Links? links)) _links[directory] = links = Links.From(directory, Get, Target, AskOnce);
        PathTrace trace = links.Follow(path);
        bool again = trace.End is PathEnd.Gone or PathEnd.Closed && (CameBack(trace.Place) || (Silent(trace.Place) is null && trace.Error is { } error && MayPass(error)));
        return again ? links.Follow(path) : trace;
    }

    /// <summary>
    /// Follows those files that are links before anything is read, because they can lead to other computers, where Windows signs in by itself. Those are only read after a
    /// question. Gives what must not be opened, and where it leads.
    /// </summary>
    /// <param name="follow">As <see cref="Follow"/>, but told about the file.</param>
    protected Dictionary<FileItem, PathTrace> ClosedLinks(IEnumerable<FileItem> files, Func<FileItem, string, string, PathTrace>? follow = null)
    {
        follow ??= (_, path, directory) => Follow(path, directory);
        var closed = new Dictionary<FileItem, PathTrace>();
        foreach (FileItem file in files.Where(f => f.IsLink))
        {
            Checkpoint();
            CurrentFile = file.FullPath;
            if (follow(file, file.FullPath, Path.GetDirectoryName(file.FullPath)!) is { End: not PathEnd.There } trace) closed[file] = trace;
        }
        // From there, a link can lead on to a computer that was not in the question. So there is another one, until all are known.
        var agreed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (closed.Where(c => c.Value.End == PathEnd.Elsewhere).ToList() is { Count: > 0 } away)
        {
            var places = PlacesOf(away.Select(a => a.Value.Place));
            if (!Prompts.MayConnect(this, places)) break;
            agreed.UnionWith(places);
            foreach (var (file, first) in away)
            {
                PathTrace trace = first;
                for (int links = 0; trace.End == PathEnd.Elsewhere && agreed.Contains(Links.RootOf(trace.Place)); links++)
                {
                    Checkpoint();
                    CurrentFile = trace.Place;
                    trace = links < Links.Most ? follow(file, trace.Place, Links.RootOf(trace.Place)) : new PathTrace(PathEnd.Closed, trace.Place, Reason: Links.TooMany);
                }
                if (trace.End == PathEnd.There) closed.Remove(file);
                else closed[file] = trace with { Link = first.Link };
            }
        }
        return closed;
    }

    /// <summary>For operations that ask the user about each error: gives the links that are left out.</summary>
    protected ICollection<FileItem> LeaveOutLinks(IEnumerable<FileItem> files)
    {
        var failed = new HashSet<FileItem>();
        var closed = ClosedLinks(files, (file, path, directory) =>
        {
            PathTrace? trace = null;
            bool done = Attempt(file.FullPath, () =>
            {
                // Only who tries again may have connected the drive in the meantime. For all other files, one that does not answer is not waited for once more.
                if (trace is { Place: var place }) AskAgain(place);
                trace = Follow(path, directory);
                if (trace is { End: PathEnd.Gone or PathEnd.Closed } dead) throw new IOException($"{path}: {dead.Why()}");
            });
            if (!done) failed.Add(file);
            return trace ?? new PathTrace(PathEnd.Closed, path);
        });
        foreach (var (file, trace) in closed)
        {
            if (failed.Contains(file)) continue; // the user has seen the error
            LeaveOut();
            LeftOut.Add(trace.Why(trace.End == PathEnd.Elsewhere ? "on another computer" : null));
        }
        return closed.Keys;
    }

    /// <summary>
    /// True for an error that may be over at the next try: asking often is what connects a share again, so it answers as if nothing had happened.
    /// Not for damaged places on a drive, which take long to read, and for files that another program uses.
    /// </summary>
    private static bool MayPass(Exception e)
    {
        const int crc = 23, sharing = 32, locked = 33;
        return e is IOException && e.HResult >>> 16 == 0x8007 && (e.HResult & 0xFFFF) is not (crc or sharing or locked);
    }

    /// <summary>Tries to read something. Gives the error, or null. Tries only once more, because a damaged file on a USB drive can make the drive go away each time.</summary>
    /// <param name="place">Without links, so that its drive or share is the one that is read.</param>
    protected Exception? Try(string place, Action read)
    {
        for (bool again = false; ; again = true)
        {
            if (Silent(place) is { } reason) return new IOException(reason);
            try
            {
                read();
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception or NotSupportedException or ArgumentException)
            {
                bool cameBack = e is IOException && CameBack(place);
                if (Silent(place) is null && (again || !(cameBack || MayPass(e)))) return e;
            }
        }
    }
}
