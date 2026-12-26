using System.Collections.Concurrent;
using System.IO;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;

namespace AlesteCommander.Tests;

public sealed class ReadAheadTests
{
    /// <summary>A server on which every directory has some others, down to a depth, and one file.</summary>
    private sealed class Server(int width, int depth, int delay = 0)
    {
        public readonly ConcurrentQueue<string> Listed = new();
        public Func<string, Exception?> Error = _ => null;
        public int Now, Most;

        public List<FileItem> List(string directory, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Listed.Enqueue(directory);
            int now = Interlocked.Increment(ref Now);
            lock (Listed) Most = Math.Max(Most, now);
            try
            {
                if (delay > 0) Thread.Sleep(delay);
                if (Error(directory) is { } error) throw error;
                var items = new List<FileItem> { new() { Name = "file", FullPath = directory + @"\file", Length = 10 } };
                if (directory.Count(c => c == '\\') - 3 < depth)
                    items.AddRange(Enumerable.Range(0, width).Select(i => new FileItem { Name = $"d{i}", FullPath = $@"{directory}\d{i}", Attributes = FileAttributes.Directory }));
                items.Add(new FileItem { Name = "link", FullPath = directory + @"\link", Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint, ReparseTag = FileItem.TagMountPoint });
                return items;
            }
            finally { Interlocked.Decrement(ref Now); }
        }
    }

    private static List<string> Walk(ReadAhead ahead, string directory)
    {
        var seen = new List<string>();
        foreach (FileItem item in ahead.List(directory))
        {
            seen.Add(item.FullPath);
            if (item is { IsDirectory: true, IsLink: false }) seen.AddRange(Walk(ahead, item.FullPath));
        }
        return seen;
    }

    [Fact]
    public void Directories_of_a_server_are_read_eight_at_once_and_each_only_once()
    {
        var server = new Server(5, 3, delay: 2);
        using var ahead = new ReadAhead(server.List, default);
        List<string> seen = Walk(ahead, @"\\server\share");
        var plain = new Server(5, 3);
        Assert.Equal(Plain(@"\\server\share"), seen);
        Assert.Equal(156, server.Listed.Count);
        Assert.Equal(156, server.Listed.Distinct().Count());
        Assert.InRange(server.Most, 4, ReadAhead.AtOnce + 1); // with the one who waits

        List<string> Plain(string directory) => [.. plain.List(directory, default).SelectMany(i => (List<string>)[i.FullPath, .. i is { IsDirectory: true, IsLink: false } ? Plain(i.FullPath) : []])];

        // The totals are the same, too.
        using var again = new ReadAhead(server.List, default);
        int calls = 0;
        Assert.Equal((1560L, 156, 155 + 156), ListingService.Measure(@"\\server\share", again, (_, _) => calls++));
        Assert.Equal(156, calls);
    }

    [Fact]
    public void Drives_of_this_PC_are_read_one_by_one()
    {
        var server = new Server(3, 2);
        using var ahead = new ReadAhead(server.List, default);
        ahead.Expect([(@"C:\a", true)]);
        ahead.List(@"C:\a");
        Thread.Sleep(50);
        Assert.Equal([@"C:\a"], server.Listed);
    }

    [Fact]
    public async Task Not_more_is_read_than_somebody_will_need_soon()
    {
        var server = new Server(30, 3);
        var ahead = new ReadAhead(server.List, default);
        ahead.List(@"\\server\share");
        await Settled(server);
        Assert.InRange(server.Listed.Count, ReadAhead.Most, ReadAhead.Most + 1);
        ahead.List(@"\\server\share\d0");
        await Settled(server);
        Assert.InRange(server.Listed.Count, ReadAhead.Most + 1, ReadAhead.Most + 2);
        int before = server.Listed.Count;
        ahead.Dispose();
        ahead.List(@"\\server\share\d1");
        await Settled(server);
        Assert.InRange(server.Listed.Count, before, before + 1);

        // Only what was named, and not what is below it.
        server = new Server(3, 3);
        using var flat = new ReadAhead(server.List, default);
        flat.Expect([(@"\\server\share\a", false), (@"\\server\share\b", true)]);
        await Settled(server);
        Assert.Equal(1 + 1 + 3 + 9, server.Listed.Count);

        static async Task Settled(Server server)
        {
            for (int before = -1; before != server.Listed.Count || server.Now > 0;) { before = server.Listed.Count; await Task.Delay(60); }
        }
    }

    [Fact]
    public void Errors_come_when_it_is_the_turn_of_the_directory()
    {
        var server = new Server(3, 1);
        bool isClosed = true;
        server.Error = d => isClosed && d.EndsWith("d1") ? new UnauthorizedAccessException("closed") : null;
        using var ahead = new ReadAhead(server.List, default);
        ahead.List(@"\\server\share");
        Assert.Equal(2, ahead.List(@"\\server\share\d0").Count);
        Assert.Equal("closed", Assert.Throws<UnauthorizedAccessException>(() => ahead.List(@"\\server\share\d1")).Message);
        isClosed = false; // "Retry"
        Assert.Equal(2, ahead.List(@"\\server\share\d1").Count);

        // A computer that does not answer holds up nobody who cancels.
        using var stop = new CancellationTokenSource();
        using var hang = new ManualResetEventSlim();
        using var silent = new ReadAhead((d, ct) => { if (d.EndsWith("d0")) hang.Wait(5000); return server.List(d, ct); }, stop.Token);
        silent.List(@"\\server\share");
        Thread.Sleep(50);
        stop.CancelAfter(50);
        Assert.ThrowsAny<OperationCanceledException>(() => silent.List(@"\\server\share\d0"));
        hang.Set();
    }

    [Fact]
    public void Everything_is_counted_before_a_copy_begins_on_the_network_as_well()
    {
        using var temp = new TempDirectory();
        foreach (string file in new[] { "one.txt", @"a\two.txt", @"a\b\three.txt", @"c\four.txt", @"c\d\e\five.txt" }) temp.File(@"from\" + file, "12345");
        temp.File(@"to\from\a\two.txt", "123");
        if (temp.Network("from") is not { } from || temp.Network("to") is not { } to) return;
        bool wasCounting = false;
        TransferOperation operation = null!;
        operation = new TransferOperation([new TransferItem(from, to + @"\from")], false)
        {
            Prompts = new FakePrompts(), Policy = ConflictChoice.OverwriteAll,
            Copied = _ => wasCounting |= operation.IsCounting || (operation.FilesTotal, operation.BytesTotal) != (5, 25),
        };
        Run.Ok(operation);
        Assert.False(wasCounting);
        Assert.Equal((5, 5, 25L), (operation.FilesDone, operation.FilesTotal, operation.BytesDone));
        Assert.Equal("12345", File.ReadAllText(temp[@"to\from\a\two.txt"]));

        // One that cannot be found, among others.
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        operation = Run.Ok(new TransferOperation([new(from + @"\none", to + @"\none"), new(from + @"\one.txt", to + @"\one.txt")], false) { Prompts = prompts });
        Assert.Contains("Source not found", Assert.Single(prompts.Errors));
        Assert.True(File.Exists(temp[@"to\one.txt"]));
    }
}
