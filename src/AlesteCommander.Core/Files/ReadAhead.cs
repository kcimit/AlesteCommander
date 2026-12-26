using System.IO;
using System.Runtime.ExceptionServices;

namespace AlesteCommander.Core.Files;

/// <summary>
/// Lists directories for somebody who goes through a tree one by one. On the network the next ones are read meanwhile, several at once: nearly all the time there is spent waiting for
/// the answer, and a server gives several answers as fast as one. Drives of this PC are not asked for more than one at a time, because a hard disk would only move its heads more.
/// </summary>
/// <param name="list">Lists one directory, on any thread.</param>
internal sealed class ReadAhead(Func<string, CancellationToken, List<FileItem>> list, CancellationToken ct) : IDisposable
{
    internal const int AtOnce = 8;

    /// <summary>So many are kept that nobody has asked for yet. A user who pauses the operation wants the server to have some peace.</summary>
    internal const int Most = 200;

    /// <param name="IsDeep">Its directories are read as well, and those below them.</param>
    private sealed record Entry(string Path, bool IsDeep)
    {
        public bool IsStarted, IsTaken;
        public readonly TaskCompletionSource<(List<FileItem>? Items, Exception? Error)> Read = new();
    }

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
    private readonly Dictionary<string, Entry> _expected = new(StringComparer.Ordinal);
    /// <summary>The next one is on top, in the order in which they will be asked for.</summary>
    private readonly Stack<Entry> _waiting = new();
    private int _threads, _unused;

    /// <summary>Tells what will be asked for next, in this order.</summary>
    public void Expect(IEnumerable<(string Path, bool IsDeep)> directories)
    {
        var remote = directories.Where(d => PathUtil.IsRemote(d.Path)).Select(d => new Entry(d.Path, d.IsDeep)).ToList();
        lock (_gate) Add(remote);
    }

    /// <summary>The contents of a directory. Throws what was the reason when it could not be read; the next try reads it again.</summary>
    /// <param name="isDeep">For a directory that was not expected: whether those below it are.</param>
    public List<FileItem> List(string directory, bool isDeep = true)
    {
        Entry? entry;
        lock (_gate)
        {
            if (_expected.Remove(directory, out entry)) entry.IsTaken = true;
            if (entry is { IsStarted: true }) _unused--;
            Start();
        }
        if (entry is not { IsStarted: true })
        {
            List<FileItem> own = list(directory, ct);
            if (entry?.IsDeep ?? (isDeep && PathUtil.IsRemote(directory))) lock (_gate) Add(Below(own));
            return own;
        }
        Task.WaitAny([entry.Read.Task], ct);
        var (items, error) = entry.Read.Task.Result;
        if (error is not null) ExceptionDispatchInfo.Throw(error);
        return items!;
    }

    private static List<Entry> Below(List<FileItem> items) => [.. items.Where(i => i is { IsDirectory: true, IsLink: false }).Select(i => new Entry(i.FullPath, true))];

    private void Add(List<Entry> entries)
    {
        for (int i = entries.Count - 1; i >= 0; i--)
            if (_expected.TryAdd(entries[i].Path, entries[i])) _waiting.Push(entries[i]);
        Start();
    }

    private void Start()
    {
        if (_stop.IsCancellationRequested) return;
        CancellationToken stopped = _stop.Token;
        for (int i = 0; i < _waiting.Count && _threads < AtOnce && _unused < Most; i++)
        {
            _threads++;
            // Not those of the thread pool: a computer that does not answer can keep them for a minute.
            new Thread(() => Work(stopped)) { IsBackground = true, Name = "reading ahead" }.Start();
        }
    }

    private void Work(CancellationToken stopped)
    {
        while (true)
        {
            Entry? entry = null;
            lock (_gate)
            {
                if (!stopped.IsCancellationRequested && _unused < Most)
                    while (_waiting.TryPop(out entry) && entry.IsTaken) entry = null;
                if (entry is null) { _threads--; return; }
                entry.IsStarted = true;
                _unused++;
            }
            List<FileItem>? items = null;
            Exception? error = null;
            try { items = list(entry.Path, stopped); }
            catch (Exception e) { error = e; }
            if (entry.IsDeep && items is not null) lock (_gate) Add(Below(items));
            entry.Read.SetResult((items, error));
        }
    }

    /// <summary>Finds many paths, several at once when they are on the network. Null for what is not there or could not be asked for.</summary>
    public static FileItem?[] Get(IReadOnlyList<string> paths, Func<string, FileItem?> get, CancellationToken ct)
    {
        var found = new FileItem?[paths.Count];
        Parallel.For(0, paths.Count, new ParallelOptions { MaxDegreeOfParallelism = paths.Count > 0 && PathUtil.IsRemote(paths[0]) ? AtOnce : 1, CancellationToken = ct }, i =>
        {
            try { found[i] = get(paths[i]); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        });
        return found;
    }

    /// <summary>Ends what nobody needs any more. Whoever waits for a silent computer at this moment does so alone.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }
}
