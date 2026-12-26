using System.IO;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;

namespace AlesteCommander.Tests;

/// <summary>What copies do when the connection to a server breaks. The network is the share of this PC, and the errors are made up.</summary>
public sealed class RetryTests : IDisposable
{
    private const int Gone = 64, Full = 112;
    private readonly TempDirectory _temp = new();
    private readonly FakePrompts _prompts = new() { ErrorAnswer = ErrorChoice.Skip };
    private readonly List<int> _pauses = [];
    /// <summary>One for each try to copy: the error with which it ends in the middle, or 0.</summary>
    private readonly Queue<int> _errors = new();
    /// <summary>The server holds unfinished copies open, so that nobody can delete them.</summary>
    private FileStream? _held;
    private bool _holds;
    private Action<int> _onPause = _ => { };

    public void Dispose() { _held?.Dispose(); _temp.Dispose(); }

    private TransferOperation Copy(string from, string to, bool move = false, bool verify = false)
    {
        TransferOperation operation = null!;
        return operation = new([new TransferItem(from, to)], move)
        {
            Prompts = _prompts, Verify = verify, RemovalPause = _ => TimeSpan.FromMilliseconds(20),
            RetryPause = number =>
            {
                Assert.Equal(number, operation.Retry);
                _pauses.Add(number);
                _onPause(number);
                return TimeSpan.Zero;
            },
            CopyFile = (source, target, flags, progress) =>
            {
                if (_errors.Count == 0 || _errors.Dequeue() is not (> 0 and var error)) { FileCopy.Run(source, target, flags, progress); return; }
                byte[] all = File.ReadAllBytes(source);
                bool isNew = (flags & FileCopy.FailIfExists) != 0;
                if (isNew && File.Exists(target)) throw FileCopy.Failure(80, target);
                File.WriteAllBytes(target, all[..(all.Length / 2)]);
                progress(all.Length / 2);
                if (_holds) _held ??= File.Open(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                throw FileCopy.Failure(error, target);
            },
        };
    }

    private void Lose(int times) { for (int i = 0; i < times; i++) _errors.Enqueue(Gone); }

    private string[] Files(string directory) => [.. Directory.GetFiles(_temp[directory], "*", SearchOption.AllDirectories).Select(f => f[(_temp[directory].Length + 1)..] + "=" + File.ReadAllText(f)).Order()];

    [Theory, InlineData(false, false), InlineData(true, false), InlineData(false, true)]
    public void A_copy_goes_on_by_itself_when_the_connection_is_back(bool move, bool verify)
    {
        _temp.File(@"from\a.txt", "aaaa");
        _temp.File(@"from\b.txt", "bbbb");
        _temp.Dir("to");
        if (_temp.Network("from") is not { } from) return;
        Lose(3);
        TransferOperation operation = Run.Ok(Copy(from, _temp[@"to\new"], move, verify));
        Assert.Equal(["a.txt=aaaa", "b.txt=bbbb"], Files(@"to\new"));
        Assert.Equal([1, 2, 3], _pauses);
        Assert.Empty(_prompts.Errors);
        Assert.Equal((2, 8L * operation.Passes, 0, 0), (operation.FilesDone, operation.BytesDone, operation.Retry, operation.Skipped));
        Assert.Equal(!move, Directory.Exists(_temp["from"]));
    }

    [Fact]
    public void After_ten_tries_the_user_is_asked_and_the_next_file_does_not_wait_again()
    {
        foreach (string name in new[] { "a", "b", "c", "d" }) _temp.File(@"from\" + name, name + name);
        _temp.Dir("to");
        if (_temp.Network("from") is not { } from) return;
        // Nothing arrives any more, not even a part.
        int tries = 0;
        TransferOperation operation = new([new TransferItem(from, _temp[@"to\new"])], false)
        {
            Prompts = _prompts, RetryPause = number => { _pauses.Add(number); return TimeSpan.Zero; },
            CopyFile = (source, target, flags, progress) => { if (++tries <= 12) throw FileCopy.Failure(Gone, source); FileCopy.Run(source, target, flags, progress); },
        };
        Run.Ok(operation);
        Assert.Equal(Enumerable.Range(1, FileOperation.MostRetries), _pauses);
        Assert.Equal(2, _prompts.Errors.Count); // "a" after all tries, "b" at once
        Assert.Contains("10 more tries did not help", _prompts.Errors[0]);
        Assert.DoesNotContain("more tr", _prompts.Errors[1]);
        Assert.Equal(["c=cc", "d=dd"], Files(@"to\new"));
        Assert.Equal(2, operation.Skipped);
    }

    [Fact]
    public void Retry_of_the_user_begins_anew()
    {
        _temp.File(@"from\a", "aaaa");
        _temp.Dir("to");
        if (_temp.Network(@"from") is not { } from) return;
        Lose(13);
        _prompts.ErrorAnswer = ErrorChoice.Retry;
        Run.Ok(Copy(from + @"\a", _temp[@"to\a"]));
        Assert.Equal([.. Enumerable.Range(1, 10), 1, 2], _pauses);
        Assert.Single(_prompts.Errors);
        Assert.Equal(["a=aaaa"], Files("to"));
    }

    [Fact]
    public void Other_errors_and_servers_that_never_answered_are_asked_about_at_once()
    {
        string file = _temp.File(@"from\a", "aaaa");
        _temp.Dir("to");
        if (_temp.Network(@"from") is not { } from) return;
        _errors.Enqueue(Full);
        Run.Ok(Copy(from + @"\a", _temp[@"to\a"]));
        Assert.Single(_prompts.Errors);

        // A wrong name, for example.
        var operation = new TransferOperation([new TransferItem(file, _temp[@"to\b"])], false)
        {
            Prompts = _prompts, RetryPause = _ => throw new InvalidOperationException(), CopyFile = (_, target, _, _) => throw FileCopy.Failure(53, target),
        };
        Run.Ok(operation);
        Assert.Equal(2, _prompts.Errors.Count);
        Assert.Empty(_pauses);
        Assert.Empty(Files("to"));
    }

    [Fact]
    public void An_unfinished_copy_that_the_server_still_holds_is_replaced_later()
    {
        _temp.File(@"from\a", "aaaa");
        _temp.Dir("to");
        if (_temp.Network("to") is not { } to) return;
        Lose(1);
        _holds = true;
        _onPause = number => { if (number == 4) _held!.Dispose(); };
        Run.Ok(Copy(_temp[@"from\a"], to + @"\a"));
        Assert.Equal([1, 2, 3, 4], _pauses);
        Assert.Empty(_prompts.Errors);
        Assert.Equal(["a=aaaa"], Files("to"));
    }

    [Fact]
    public async Task An_unfinished_copy_is_removed_later_when_that_was_not_possible_at_once()
    {
        _temp.File(@"from\a", "aaaa");
        _temp.Dir("to");
        if (_temp.Network("to") is not { } to) return;
        Lose(1);
        _holds = true;
        TransferOperation operation = Copy(_temp[@"from\a"], to + @"\a", move: true);
        operation.Run();
        Assert.Equal(OperationState.Failed, operation.State);
        Assert.Contains("will be removed", operation.Error!.Message);
        Assert.Contains(to + @"\a", operation.Error.Message);
        Assert.Single(_prompts.Errors);
        await Task.Delay(100);
        Assert.True(File.Exists(_temp[@"to\a"]));
        _held!.Dispose();
        for (int i = 0; i < 200 && File.Exists(_temp[@"to\a"]); i++) await Task.Delay(20);
        Assert.Empty(Files("to"));
        Assert.True(File.Exists(_temp[@"from\a"]));
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Nothing_unfinished_stays_after_Cancel_or_Skip(bool cancels)
    {
        _temp.File(@"from\a", "aaaa");
        _temp.Dir("to");
        if (_temp.Network("to") is not { } to) return;
        Lose(1);
        _holds = true;
        _prompts.ErrorAnswer = cancels ? ErrorChoice.Cancel : ErrorChoice.Skip;
        _prompts.BeforeAnswer = () => _held!.Dispose(); // the server is back while the question is open
        TransferOperation operation = Copy(_temp[@"from\a"], to + @"\a");
        operation.Run();
        Assert.Equal(cancels ? OperationState.Cancelled : OperationState.Completed, operation.State);
        Assert.Empty(Files("to"));
    }

    [Theory]
    [InlineData("abcdef", "abc", true)]
    [InlineData("abcdef", "", true)]
    [InlineData("abcdef", "abc\0\0\0", true)]
    [InlineData("abcdef", "a\0\0def", true)]
    [InlineData("abcdef", "abcdef", false)] // complete
    [InlineData("abcdef", "abX", false)]
    [InlineData("abcdef", "abcdefg", false)]
    [InlineData("", "", false)]
    public void Only_parts_of_the_source_count_as_unfinished(string source, string copy, bool isPart) =>
        Assert.Equal(isPart, CopyCheck.IsPart(_temp.File("source", source), _temp.File("copy", copy)));

    [Fact]
    public void Large_files_are_compared_in_places()
    {
        byte[] all = new byte[20_000_000];
        new Random(1).NextBytes(all);
        string source = _temp["source"], copy = _temp["copy"];
        bool IsPart(Action<byte[]> change) { byte[] other = [.. all]; change(other); File.WriteAllBytes(copy, other); return CopyCheck.IsPart(source, copy); }
        File.WriteAllBytes(source, all);
        Assert.True(IsPart(b => Array.Clear(b, 19_000_000, 1_000_000)));
        Assert.True(IsPart(b => Array.Clear(b, 100_000, b.Length - 100_000)));
        Assert.False(IsPart(_ => { }));
        Assert.False(IsPart(b => new Random(2).NextBytes(b)));
        Assert.False(IsPart(b => { Array.Clear(b, 10_000_000, 10_000_000); b[5] ^= 1; }));
        File.WriteAllBytes(copy, all[..12_345_678]);
        Assert.True(CopyCheck.IsPart(source, copy));

        // What cannot be compared any more stays.
        File.Delete(source);
        Assert.True(Leftovers.TryRemove(copy, source));
        Assert.True(File.Exists(copy));
        Assert.True(Leftovers.TryRemove(copy, null));
        Assert.False(File.Exists(copy));
    }

    [Theory, InlineData(ConflictChoice.Skip), InlineData(ConflictChoice.Overwrite)]
    public void What_the_user_puts_there_during_a_question_is_asked_about(ConflictChoice answer)
    {
        _temp.File(@"from\a", "aaaa");
        _temp.Dir("to");
        if (_temp.Network("to") is not { } to) return;
        Lose(1);
        _holds = true;
        (_prompts.ErrorAnswer, _prompts.ConflictAnswer) = (ErrorChoice.Retry, answer);
        _prompts.BeforeAnswer = () => { _held!.Dispose(); _temp.File(@"to\a", "mine"); };
        TransferOperation operation = Copy(_temp[@"from\a"], to + @"\a");
        operation.Run();
        Assert.Contains("incomplete copy", Assert.Single(_prompts.Notes));
        Assert.Equal(OperationState.Completed, operation.State);
        Assert.Equal([answer == ConflictChoice.Skip ? "a=mine" : "a=aaaa"], Files("to"));
    }

    [Theory, InlineData(false), InlineData(true)]
    public void The_old_file_stays_until_the_connection_is_back(bool holds)
    {
        _temp.File(@"from\a", "aaaa");
        _temp.File(@"to\a", "old");
        if (_temp.Network("to") is not { } to) return;
        Lose(2);
        _holds = holds;
        _onPause = number =>
        {
            Assert.Equal("old", File.ReadAllText(_temp[@"to\a"]));
            if (number == 2) _held?.Dispose();
        };
        _prompts.ConflictAnswer = ConflictChoice.OverwriteAll;
        Run.Ok(Copy(_temp[@"from\a"], to + @"\a"));
        Assert.Equal([1, 2], _pauses);
        Assert.Equal(["a=aaaa"], Files("to")); // and no temporary files
    }

    [Fact]
    public async Task Cancelling_ends_the_waiting()
    {
        _temp.File(@"from\a", "aaaa");
        _temp.Dir("to");
        if (_temp.Network("from") is not { } from) return;
        TransferOperation operation = new([new TransferItem(from, _temp[@"to\new"])], false) { Prompts = _prompts, CopyFile = (source, _, _, _) => throw FileCopy.Failure(Gone, source), RetryPause = _ => TimeSpan.FromMinutes(1) };
        Task running = Task.Run(operation.Run);
        for (int i = 0; i < 200 && operation.Retry == 0; i++) await Task.Delay(20);
        Assert.Equal(1, operation.Retry);
        operation.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(OperationState.Cancelled, operation.State);
        Assert.Empty(_prompts.Errors);
    }

    [Fact]
    public void Windows_tells_about_progress_only_after_it_has_made_the_file()
    {
        string source = _temp.File("a", "aaaa"), target = _temp.File("b", "mine"), empty = _temp.File("empty", "");
        int calls = 0;
        IOException e = Assert.Throws<IOException>(() => FileCopy.Run(source, target, FileCopy.FailIfExists, _ => calls++));
        Assert.Equal((80, 0), (FileCopy.Code(e), calls));
        FileCopy.Run(empty, _temp["c"], FileCopy.FailIfExists, _ => calls++);
        Assert.True(calls > 0);
        // Names that Windows cannot find are no lost connection, but computers are.
        Assert.False(Connection.IsLost(NativeFind.IoError(2, "x")) || Connection.IsLost(NativeFind.IoError(3, "x")) || Connection.IsLost(NativeFind.IoError(5, "x")));
        Assert.True(Connection.IsLost(NativeFind.IoError(53, "x")) && Connection.IsLost(NativeFind.IoError(Gone, "x")));
        Assert.Null(NativeFind.Find(_temp["none"]));
    }
}
