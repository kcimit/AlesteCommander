using System.Collections.Concurrent;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using AlesteCommander.Core.Devices;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;

namespace AlesteCommander.Core.Search;

/// <summary>Walks directories and checks contents on all cores. Results appear in the queue while it runs.</summary>
/// <param name="directory">Where relative start paths begin.</param>
public sealed partial class SearchEngine(SearchQuery query, string directory = "")
{
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;

    private readonly ItemFilter _filter = new(query);
    private readonly MaskSet? _excludeDirectories = string.IsNullOrWhiteSpace(query.ExcludeDirectories) ? null : MaskSet.Parse(query.ExcludeDirectories);
    private readonly Regex? _textRegex = query is { TextIsRegex: true, Text.Length: > 0 }
        ? new Regex(query.Text, RegexOptions.CultureInvariant | (query.CaseSensitive ? 0 : RegexOptions.IgnoreCase), TimeSpan.FromSeconds(5))
        : null;

    private int _scanned, _closedLinks;
    private string? _closedLink;
    private volatile string _current = "";

    public ConcurrentQueue<FileItem> Results { get; } = new();
    /// <summary>Start directories that could not be read, links that were not opened, and a phone that was lost. Directories below the start are passed over in silence.</summary>
    public ConcurrentQueue<string> Problems { get; } = new();
    public int Scanned => Volatile.Read(ref _scanned);
    public string CurrentDirectory => _current;
    /// <summary>The first directory of the search in full. Known from the first result on.</summary>
    public string? StartDirectory { get; private set; }

    public Task RunAsync(CancellationToken ct) => Task.Run(() => Run(ct), ct);

    [GeneratedRegex("(?:\"[^\"]*\"|[^;])+")]
    private static partial Regex Part();

    /// <summary>One directory, or several with semicolons between them. A semicolon can also belong to a name, and quotes make that clear.</summary>
    internal static List<string> StartDirectories(string text, string directory, CancellationToken ct = default)
    {
        if (text.Trim(' ', '"', ';').Length == 0) return [];
        string whole = PathUtil.FromInput(text, directory);
        if (!text.Contains(';') || (DeviceFiles.IsPath(whole) ? DeviceFiles.IsDirectory(whole, ct) : Directory.Exists(PathUtil.Extended(whole)))) return [whole];
        return Part().Matches(text).Select(m => m.Value).Where(p => p.Trim(' ', '"').Length > 0).Select(p => PathUtil.FromInput(p, directory)).ToList();
    }

    private void Run(CancellationToken ct)
    {
        long now = DateTime.UtcNow.Ticks;
        var roots = StartDirectories(query.StartPath, directory, ct);
        if (roots.Exists(DeviceFiles.IsPath)) { RunOnDevice(roots, now, ct); return; }
        using var queue = new BlockingCollection<(string Path, int Depth)>(new ConcurrentStack<(string, int)>());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int open = roots.Count;
        if (open == 0) return;
        StartDirectory = PathUtil.Normalize(roots[0]);
        foreach (string root in roots)
        {
            _entered.Add((NativeFind.FinalPath(root) ?? PathUtil.Normalize(root), 0));
            queue.Add((PathUtil.Normalize(root), 0), ct);
        }

        var workers = new Task[Math.Clamp(Environment.ProcessorCount / 2, 2, 12)];
        for (int i = 0; i < workers.Length; i++)
            workers[i] = Task.Factory.StartNew(() =>
            {
                try
                {
                    foreach (var (path, depth) in queue.GetConsumingEnumerable(stop.Token))
                    {
                        try
                        {
                            _current = path;
                            foreach (FileItem item in NativeFind.List(path, stop.Token))
                            {
                                stop.Token.ThrowIfCancellationRequested();
                                Interlocked.Increment(ref _scanned);
                                if (Matches(item, now, stop.Token)) Results.Enqueue(item);
                                if (!item.IsDirectory || (item.IsLink && !query.FollowLinks)) continue;
                                if (query.Depth >= 0 && depth >= query.Depth) continue;
                                if (_excludeDirectories?.Matches(item.Name) == true) continue;
                                if (item.IsLink && !MayFollow(item.FullPath, depth + 1)) continue;
                                Interlocked.Increment(ref open);
                                queue.Add((item.FullPath, depth + 1), stop.Token);
                            }
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (depth == 0) Problems.Enqueue(e.Message); }
                        if (Interlocked.Decrement(ref open) == 0) queue.CompleteAdding();
                    }
                }
                // The others would wait forever for the directories of a worker that is gone.
                catch (Exception e) when (e is not OperationCanceledException) { stop.Cancel(); throw; }
            }, stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try { Task.WaitAll(workers); }
        catch (AggregateException e)
        {
            ct.ThrowIfCancellationRequested();
            ExceptionDispatchInfo.Throw(e.Flatten().InnerExceptions.First(x => x is not OperationCanceledException));
        }
        if (_closedLink is not null) Problems.Enqueue($"Links to other computers were not looked into: {_closedLink}{(_closedLinks > 1 ? $", and {_closedLinks - 1} more" : "")}");
    }

    /// <summary>One directory after the other over one connection, because a phone or camera does not do several things at once.</summary>
    private void RunOnDevice(List<string> roots, long now, CancellationToken ct)
    {
        if (query.Text.Length > 0) { Problems.Enqueue("Files on phones and cameras cannot be searched for a text. Copy them to a drive for that, or leave \"Containing text\" empty."); return; }
        if (!roots.TrueForAll(r => DeviceFiles.IsPath(r) && DeviceFiles.IsSameDevice(r, roots[0]))) { Problems.Enqueue("A phone or camera can only be searched alone, not together with drives or another device."); return; }
        try
        {
            using var link = new DeviceLink(roots[0], ct);
            roots = roots.ConvertAll(link.Files.Full);
            StartDirectory = roots[0];
            var pending = new Stack<(string Path, string? Id, DeviceFiles? From, int Depth)>(Enumerable.Reverse(roots).Select(r => (r, (string?)null, (DeviceFiles?)null, 0)));
            while (pending.TryPop(out var next))
            {
                _current = next.Path;
                List<DeviceEntry> entries;
                try { entries = Read(link, next.Path, next.Id, next.From); }
                catch (IOException e) when (!IsLost(link, e))
                {
                    if (next.Depth == 0) Problems.Enqueue(e.Message);
                    continue;
                }
                DeviceFiles from = link.Files; // reading can have needed a new one
                foreach (DeviceEntry entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref _scanned);
                    FileItem item = DeviceFiles.ItemOf(entry, next.Path);
                    if (_filter.Matches(item, now)) Results.Enqueue(item);
                    if (!item.IsDirectory || next.Depth >= (query.Depth >= 0 ? query.Depth : DeviceFiles.MaxDepth) || _excludeDirectories?.Matches(item.Name) == true) continue;
                    pending.Push((item.FullPath, entry.Id, from, next.Depth + 1));
                }
            }
        }
        // Without this, it would look as if there were no more files.
        catch (IOException e) { Problems.Enqueue(Scanned == 0 ? e.Message : $"The search ended early, so there can be more files than these.\n\n{e.Message}"); }
    }

    /// <summary>Tries once more after a lost connection, which is often over in a moment in the Wi-Fi.</summary>
    /// <param name="from">The connection that knows the id. With another one, the directory is looked for by its path.</param>
    private static List<DeviceEntry> Read(DeviceLink link, string path, string? id, DeviceFiles? from)
    {
        for (bool isFirst = true; ; isFirst = false)
        {
            List<DeviceEntry> entries = [];
            try
            {
                link.Use(() => entries = from == link.Files ? link.Files.List(id) : link.Files.ListAt(path));
                return entries;
            }
            catch (IOException e) when (isFirst && IsLost(link, e)) { }
        }
    }

    private static bool IsLost(DeviceLink link, IOException e) => Connection.IsLost(e) || !link.Files.IsAlive;

    /// <summary>
    /// Where the start directories and the links followed so far really lead, and how deep in the search. A link to a place that the search
    /// gets to from there finds nothing new, and could lead around in circles.
    /// </summary>
    private readonly List<(string Path, int Depth)> _entered = [];

    /// <summary>True when the search walks from the place to the target itself, and goes at least as far behind it as from the given depth.</summary>
    private bool Reaches((string Path, int Depth) place, string target, int depth)
    {
        if (!PathUtil.IsInside(target, place.Path)) return false;
        if (query.Depth < 0 && _excludeDirectories is null) return true;
        string[] between = target[PathUtil.Normalize(place.Path).Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return (query.Depth < 0 || place.Depth + between.Length <= depth) && !between.Any(name => _excludeDirectories?.Matches(name) == true);
    }

    private bool MayFollow(string link, int depth)
    {
        if (NativeFind.FinalPath(link) is not { } target) return false;
        lock (_entered)
        {
            if (_entered.Exists(place => Reaches(place, target, depth))) return false;
            _entered.Add((target, depth));
            return true;
        }
    }

    /// <summary>Checks a single item by all criteria, its contents included.</summary>
    public bool Matches(FileItem item, long nowUtcTicks, CancellationToken ct) => _filter.Matches(item, nowUtcTicks) && (query.Text.Length == 0 || ContentMatches(item, ct));

    private bool ContentMatches(FileItem item, CancellationToken ct)
    {
        // Reading a cloud-only file would make OneDrive download it.
        if ((item.Attributes & (RecallOnDataAccess | FileAttributes.Offline)) != 0) return false;
        // Opening a link to another computer would make Windows sign in there.
        if (item.IsLink && Links.Of(item.FullPath) is { End: not PathEnd.There } trace)
        {
            if (trace.End == PathEnd.Elsewhere && Interlocked.Increment(ref _closedLinks) == 1) _closedLink = $"\"{item.FullPath}\" leads to \"{trace.Place}\"";
            return false;
        }
        try { return Contains(item.FullPath, ct) != query.NotContaining; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or RegexMatchTimeoutException) { return false; }
    }

    internal bool Contains(string path, CancellationToken ct)
    {
        using var stream = new FileStream(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        if (stream.Length == 0) return false;
        Encoding encoding = TextEncoding.Detect(stream.SafeFileHandle, out bool open);
        // Plain letters are the same in every encoding in question, so only other texts need to know it for sure.
        if (open && (_textRegex is not null || !Ascii.IsValid(query.Text))) encoding = TextEncoding.DetectBehind(stream.SafeFileHandle, ct);
        stream.Position = 0;
        using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true, 1 << 16);

        if (_textRegex is not null)
        {
            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                if (_textRegex.IsMatch(line)) return true;
            }
            return false;
        }

        var comparison = query.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int overlap = query.Text.Length - 1;
        char[] buffer = new char[(1 << 16) + overlap];
        int kept = 0, read;
        while ((read = reader.ReadBlock(buffer, kept, buffer.Length - kept)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            int length = kept + read;
            if (buffer.AsSpan(0, length).Contains(query.Text, comparison)) return true;
            kept = Math.Min(overlap, length);
            Array.Copy(buffer, length - kept, buffer, 0, kept);
        }
        return false;
    }
}
