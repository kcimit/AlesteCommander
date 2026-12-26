using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Authentication;

namespace AlesteLink.Core;

/// <summary>What happens to a file. With the same size but another date, only its contents can tell.</summary>
public enum Step { Copy, Replace, Compare }

/// <param name="Path">Below the two directories.</param>
public sealed record CopyItem(string Path, Entry Source, Entry? Target, Step Step);

public sealed class CopyPlan
{
    public List<string> Directories { get; } = [];
    public List<CopyItem> Items { get; } = [];
    /// <summary>How many files have the same size and date and are left alone.</summary>
    public int Same { get; internal set; }
    /// <summary>Files that differ, but are newer in the target.</summary>
    public List<string> Kept { get; } = [];
    public List<string> Problems { get; } = [];
    public int Count(Step step) => Items.Count(i => i.Step == step);
    public long Bytes => Items.Sum(i => i.Source.Size);
}

/// <summary>
/// Brings the contents of a directory into another one, between the PC and the phone. Nothing is deleted in the target, and nothing newer is replaced.
/// After a lost connection it goes on by itself, and a later start goes on with what is missing.
/// </summary>
public sealed class FolderCopy(Func<LinkClient> open, string local, string remote, bool toPhone)
{
    private const string Root = "PC";
    private const int Workers = 3; // more than one, because small files mostly wait for answers
    private readonly FileStore _local = new(new Dictionary<string, string> { [Root] = Path.GetFullPath(local) });
    private long _doneBytes;
    private int _doneFiles, _copied, _dated;

    public long DoneBytes => Interlocked.Read(ref _doneBytes);
    public int DoneFiles => _doneFiles;
    public int Copied => _copied;
    /// <summary>Files whose contents were the same, so that only the date was set.</summary>
    public int Dated => _dated;

    /// <summary>How long is waited before the tries after a lost connection.</summary>
    internal TimeSpan[] Waits { get; init; } = [.. new[] { 1, 2, 5, 5, 10, 10, 10, 20, 20, 30 }.Select(s => TimeSpan.FromSeconds(s))];

    private static string Below(string directory, string path) => path == "" ? directory : $"{directory}/{path}";
    private string LocalPath(string path) => Below(Root, path);
    private string RemotePath(string path) => Below(remote, path);
    private string SourcePath(string path) => toPhone ? LocalPath(path) : RemotePath(path);
    private string TargetPath(string path) => toPhone ? RemotePath(path) : LocalPath(path);
    private ISide Source(LinkClient phone) => toPhone ? _local : phone;
    private ISide Target(LinkClient phone) => toPhone ? phone : _local;

    private static bool IsOfFile(Exception e) => e is not LostException && e is IOException or UnauthorizedAccessException or ArgumentException;

    /// <summary>Changes nothing.</summary>
    public CopyPlan Compare()
    {
        var plan = new CopyPlan();
        using LinkClient phone = open();
        List<Entry> first = [.. Source(phone).List(SourcePath(""))]; // a wrong name has to be told, and not taken for an empty directory
        Walk("", first, isThere: true);
        return plan;

        void Walk(string path, List<Entry> entries, bool isThere)
        {
            var there = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            if (isThere)
                try { foreach (Entry entry in Target(phone).List(TargetPath(path))) there[entry.Name] = entry; }
                catch (Exception e) when (e is DirectoryNotFoundException or LinkException { Problem: Problem.NotFound }) { isThere = false; }
                catch (Exception e) when (IsOfFile(e)) { plan.Problems.Add($"{path}: {e.Message}"); return; }
            if (!isThere) plan.Directories.Add(path);
            foreach (Entry entry in entries)
            {
                string below = path == "" ? entry.Name : $"{path}/{entry.Name}";
                Entry? target = there.GetValueOrDefault(entry.Name);
                if (entry.IsLink) plan.Problems.Add($"{below}: a link, which leads somewhere else");
                else if (target is not null && (target.IsDirectory != entry.IsDirectory || target.IsLink)) plan.Problems.Add($"{below}: something else has this name in the target");
                else if (entry.IsDirectory)
                {
                    List<Entry> contents;
                    try { contents = [.. Source(phone).List(SourcePath(below))]; }
                    catch (Exception e) when (IsOfFile(e)) { plan.Problems.Add($"{below}: {e.Message}"); continue; }
                    Walk(below, contents, target is not null);
                }
                else if (target is null) plan.Items.Add(new CopyItem(below, entry, null, Step.Copy));
                else if (target.Size == entry.Size && target.HasDateOf(entry)) plan.Same++;
                else if (target.Size == entry.Size) plan.Items.Add(new CopyItem(below, entry, target, Step.Compare));
                else if (target.IsNewerThan(entry)) plan.Kept.Add(below);
                else plan.Items.Add(new CopyItem(below, entry, target, Step.Replace));
            }
        }
    }

    /// <summary>Adds to the lists of the plan what was kept and what went wrong.</summary>
    public void Run(CopyPlan plan, CancellationToken ct = default)
    {
        using (LinkClient phone = open())
        {
            foreach (string path in plan.Directories)
                // The target itself may be there meanwhile, or be a whole storage.
                try { if (toPhone) phone.MakeDirectory(RemotePath(path)); else Directory.CreateDirectory(_local.Resolve(LocalPath(path), mayBeRoot: true)); }
                catch (LinkException e) when (e.Problem == Problem.Exists) { }
                catch (Exception e) when (path != "" && IsOfFile(e)) { plan.Problems.Add($"{path}: {e.Message}"); }
            long needed = plan.Items.Where(i => i.Step != Step.Compare).Sum(i => i.Source.Size);
            if (FreeSpace(phone) is { } free && free < needed) throw new IOException($"Not enough room in the target: {needed / 1e9:N2} GB are needed, {free / 1e9:N2} GB are free.");
        }
        var items = new ConcurrentQueue<CopyItem>(plan.Items);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? end = null;
        var threads = Enumerable.Range(0, Math.Min(Workers, plan.Items.Count)).Select(_ => new Thread(Work) { IsBackground = true }).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        ct.ThrowIfCancellationRequested();
        if (end is not null) throw new IOException($"{end.Message}\nStart it again to go on with the rest.", end);

        void Work()
        {
            LinkClient? phone = null;
            try
            {
                while (!stop.IsCancellationRequested && items.TryDequeue(out CopyItem? item))
                {
                    phone = Do(phone, item);
                    Interlocked.Increment(ref _doneFiles);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Interlocked.CompareExchange(ref end, e, null); stop.Cancel(); }
            finally { phone?.Dispose(); }
        }

        LinkClient? Do(LinkClient? phone, CopyItem item)
        {
            for (int lost = 0; ;)
            {
                try
                {
                    if (phone is { IsUsable: false }) { phone.Dispose(); phone = null; }
                    phone ??= open();
                }
                catch (Exception e) when (e is not LinkException && e is IOException or SocketException or AuthenticationException) { phone = null; Wait(e, ref lost); continue; }
                try
                {
                    // The last answer can have been lost after all was done.
                    if (lost > 0 && Target(phone).List(TargetPath(Parent(item.Path))).FirstOrDefault(e => e.Name.Equals(item.Source.Name, StringComparison.OrdinalIgnoreCase)) is { IsDirectory: false } now
                        && now.Size == item.Source.Size && now.HasDateOf(item.Source)) { Interlocked.Increment(ref _copied); return phone; }
                    Transfer(phone, item);
                    return phone;
                }
                catch (LostException e) { phone.Dispose(); phone = null; Wait(e, ref lost); }
                catch (Exception e) when (IsOfFile(e))
                {
                    lock (plan) plan.Problems.Add($"{item.Path}: {e.Message}");
                    return phone;
                }
            }
        }

        void Wait(Exception e, ref int lost)
        {
            if (lost == Waits.Length) throw e;
            if (stop.Token.WaitHandle.WaitOne(Waits[lost++])) throw new OperationCanceledException();
        }

        void Transfer(LinkClient phone, CopyItem item)
        {
            if (item.Step == Step.Compare)
            {
                if (Source(phone).Hash(SourcePath(item.Path)).AsSpan().SequenceEqual(Target(phone).Hash(TargetPath(item.Path))))
                {
                    Target(phone).SetDate(TargetPath(item.Path), item.Source.ModifiedUtc!.Value);
                    Interlocked.Increment(ref _dated);
                    return;
                }
                if (item.Target!.IsNewerThan(item.Source)) { lock (plan) plan.Kept.Add(item.Path); return; }
            }
            if (toPhone)
            {
                using FileStream source = _local.OpenRead(LocalPath(item.Path));
                phone.Write(RemotePath(Parent(item.Path)), item.Source.Name, source, item.Source.ModifiedUtc, Count, item.Target);
            }
            else Fetch(phone, item);
            Interlocked.Increment(ref _copied);
        }
    }

    private void Count(long bytes) => Interlocked.Add(ref _doneBytes, bytes);
    private static string Parent(string path) => path.LastIndexOf('/') is >= 0 and var end ? path[..end] : "";

    private long? FreeSpace(LinkClient phone)
    {
        try { return toPhone ? phone.FreeSpace(remote.Split('/')[0]) : _local.FreeSpace(Root); }
        catch (Exception e) when (IsOfFile(e)) { return null; } // a network directory has no drive that could tell
    }

    private void Fetch(LinkClient phone, CopyItem item)
    {
        string path = RemotePath(item.Path);
        var (part, real) = _local.OpenPart(LocalPath(Parent(item.Path)), item.Source.Name, item.Source.Size, item.Source.ModifiedUtc?.Ticks ?? 0, item.Target);
        using (part)
            try
            {
                long there = part.Length;
                if (there > 0 && !FileStore.Hash(part, there).AsSpan().SequenceEqual(phone.Hash(path, there))) there = 0;
                part.SetLength(there);
                part.Position = there;
                phone.Read(path, part, there, Count);
                if (part.Length != item.Source.Size) throw new IOException("The file has changed since it was compared.");
                FileStore.Finish(part, real, item.Source.ModifiedUtc, item.Target);
            }
            catch (Exception e) when (e is not LostException)
            {
                part.Dispose();
                File.Delete(part.Name);
                throw;
            }
    }
}
