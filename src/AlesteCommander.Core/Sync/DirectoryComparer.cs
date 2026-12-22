using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Sync;

public enum SyncAction { None, CopyRight, CopyLeft, DeleteRight, DeleteLeft }

public enum SyncState { Equal, LeftNewer, RightNewer, LeftOnly, RightOnly, Different }

public sealed record SyncOptions
{
    public bool Subdirectories { get; init; }
    public bool ByContent { get; init; }
    public bool IgnoreDate { get; init; }
    /// <summary>Make the right side a mirror of the left one, including deletions.</summary>
    public bool Asymmetric { get; init; }
    public string Masks { get; init; } = "*";
}

public sealed class SyncEntry
{
    public required string RelativePath { get; init; }
    public FileItem? Left { get; init; }
    public FileItem? Right { get; init; }
    public SyncState State { get; init; }
    /// <summary>Why the two could not be compared. Nothing is proposed for such files.</summary>
    public string? Problem { get; init; }
    public SyncAction Default { get; init; }
    public SyncAction Action { get; set; }
}

public static class DirectoryComparer
{
    // FAT stores times in steps of two seconds.
    private const long Tolerance = 2 * TimeSpan.TicksPerSecond;

    public static List<SyncEntry> Compare(string left, string right, SyncOptions options, Action<string>? progress, CancellationToken ct)
    {
        var mask = MaskSet.Parse(options.Masks);
        var (leftFiles, leftLinks) = Collect(left, options.Subdirectories, mask, ct);
        var (rightFiles, rightLinks) = Collect(right, options.Subdirectories, mask, ct);
        var result = new List<SyncEntry>();
        foreach (string path in leftFiles.Keys.Union(rightFiles.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(path);
            leftFiles.TryGetValue(path, out FileItem? a);
            rightFiles.TryGetValue(path, out FileItem? b);
            SyncState state;
            // What lies behind a link was not looked at. It must not count as missing: an old copy would replace it, or be deleted as superfluous.
            string? link = a is null ? LinkAround(path, leftLinks) : b is null ? LinkAround(path, rightLinks) : null;
            string? problem = link is null ? null : $"\"{link}\" is a link on the other side.";
            try { state = Classify(a, b, options, ct); }
            // One locked file must not cost the results of all others.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { (state, problem) = (SyncState.Different, e.Message); }
            SyncAction action = problem is not null ? SyncAction.None : options.Asymmetric
                ? state switch { SyncState.Equal => SyncAction.None, SyncState.RightOnly => SyncAction.DeleteRight, _ => SyncAction.CopyRight }
                : state switch
                {
                    SyncState.LeftNewer or SyncState.LeftOnly => SyncAction.CopyRight,
                    SyncState.RightNewer or SyncState.RightOnly => SyncAction.CopyLeft,
                    _ => SyncAction.None, // the user has to decide about files that merely differ
                };
            result.Add(new SyncEntry { RelativePath = path, Left = a, Right = b, State = state, Problem = problem, Default = action, Action = action });
        }
        return result;
    }

    private static SyncState Classify(FileItem? a, FileItem? b, SyncOptions options, CancellationToken ct)
    {
        if (a is null) return SyncState.RightOnly;
        if (b is null) return SyncState.LeftOnly;
        long difference = a.ModifiedUtcTicks - b.ModifiedUtcTicks;
        bool sameTime = Math.Abs(difference) <= Tolerance;
        bool sameData = a.Length == b.Length && (!options.ByContent || SameContent(a, b, ct));
        if (sameData && (sameTime || options.IgnoreDate || options.ByContent)) return SyncState.Equal;
        if (sameTime || options.IgnoreDate) return SyncState.Different;
        return difference > 0 ? SyncState.LeftNewer : SyncState.RightNewer;
    }

    /// <summary>Throws when one of them cannot be read, or is a link to another computer: nobody has chosen these files one by one, and Windows would sign in there by itself.</summary>
    public static bool SameContent(FileItem a, FileItem b, CancellationToken ct)
    {
        if ((Links.WhyClosed(a) ?? Links.WhyClosed(b)) is { } reason) throw new IOException(reason);
        using var x = new FileStream(PathUtil.Extended(a.FullPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.SequentialScan);
        using var y = new FileStream(PathUtil.Extended(b.FullPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.SequentialScan);
        if (x.Length != y.Length) return false;
        byte[] p = new byte[1 << 18], q = new byte[1 << 18];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = x.ReadAtLeast(p, p.Length, false), m = y.ReadAtLeast(q, q.Length, false);
            if (n != m || !p.AsSpan(0, n).SequenceEqual(q.AsSpan(0, m))) return false;
            if (n == 0) return true;
        }
    }

    /// <summary>The directory of a file that is a link, or null when none is.</summary>
    private static string? LinkAround(string path, HashSet<string> links)
    {
        if (links.Count == 0) return null;
        for (string? d = Path.GetDirectoryName(path); d is { Length: > 0 }; d = Path.GetDirectoryName(d))
            if (links.Contains(d)) return d;
        return null;
    }

    /// <summary>The files, and the directories that are links and were not entered, by their paths below the root.</summary>
    private static (Dictionary<string, FileItem> Files, HashSet<string> Links) Collect(string root, bool recursive, MaskSet mask, CancellationToken ct)
    {
        var result = new Dictionary<string, FileItem>(StringComparer.OrdinalIgnoreCase);
        var links = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string prefix = PathUtil.WithSlash(PathUtil.Normalize(root));
        var pending = new Stack<string>([PathUtil.Normalize(root)]);
        while (pending.Count > 0)
        {
            // An unreadable directory must not look like an empty one: that would propose deletions.
            foreach (FileItem item in NativeFind.List(pending.Pop(), ct))
            {
                if (item.IsDirectory)
                {
                    if (item.IsLink) links.Add(item.FullPath[prefix.Length..]);
                    else if (recursive) pending.Push(item.FullPath);
                }
                else if (mask.Matches(item.Name)) result[item.FullPath[prefix.Length..]] = item;
            }
        }
        return (result, links);
    }
}
