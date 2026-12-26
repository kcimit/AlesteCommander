using System.ComponentModel;
using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Operations;

public enum OperationState { Queued, Running, Paused, Completed, Cancelled, Failed }

public enum ErrorChoice { Retry, Skip, SkipAll, Cancel, AsAdministrator, AllAsAdministrator }

/// <summary>With whose rights something is done. None: the user wants to skip it.</summary>
public enum Rights { None, Own, Administrator }

public enum ConflictChoice { Overwrite, OverwriteAll, OverwriteOlder, OverwriteOtherSize, Skip, SkipAll, Rename, RenameAll, Cancel }

internal static class ConflictChoices
{
    /// <summary>The user is not asked again after these.</summary>
    public static bool IsForAll(this ConflictChoice choice) => choice.MayOverwriteOthers() || choice is ConflictChoice.SkipAll or ConflictChoice.RenameAll;

    /// <summary>They can replace files that the user has not seen, and so are not meant for everything.</summary>
    public static bool MayOverwriteOthers(this ConflictChoice choice) => choice is ConflictChoice.OverwriteAll or ConflictChoice.OverwriteOlder or ConflictChoice.OverwriteOtherSize;
}

public enum ProtectedChoice { Yes, All, Skip, SkipAll, Cancel }

public enum LongNameChoice { Skip, SkipAll, Shorten, ShortenAll, Cancel }

/// <param name="Note">What the user cannot know about the file that is there.</param>
/// <param name="FreeName">A name to propose, where the target is no file on a drive.</param>
/// <param name="HasSize">False when the new file is only going to be written, so that nobody can compare the sizes.</param>
public sealed record Conflict(FileItem Source, FileItem Target, string? Note = null, string? FreeName = null, bool HasSize = true);

/// <summary>Questions an operation may ask. Called on the operation's thread and may block it.</summary>
public interface IOperationPrompts
{
    ErrorChoice OnError(FileOperation operation, string message, string path);
    /// <summary>The rights of the user do not suffice, but those of an administrator may.</summary>
    ErrorChoice OnDenied(FileOperation operation, string message, string path) => OnError(operation, message, path);
    /// <summary>Has Windows give these rights to a helper. Null when the user has refused.</summary>
    Administrator? StartAdministrator(FileOperation operation, CancellationToken ct) => null;
    (ConflictChoice Choice, string? NewName) OnConflict(FileOperation operation, Conflict conflict);
    /// <summary>The target cannot have such a long name.</summary>
    /// <param name="shorter">The name that it could have.</param>
    LongNameChoice OnLongName(FileOperation operation, string message, string path, string shorter) => LongNameChoice.Skip;
    /// <summary>About to delete a write protected file.</summary>
    ProtectedChoice OnWriteProtected(FileOperation operation, string path);
    /// <summary>About to change a write protected archive. False cancels the operation.</summary>
    bool MayChangeProtected(FileOperation operation, string archive);
    string? AskPassword(FileOperation operation, string archive);
    /// <summary>About to read files on other computers, which only a list or a link has named. Windows signs in there by itself.</summary>
    bool MayConnect(FileOperation operation, IReadOnlyList<string> places) => false;
}

/// <summary>A long running job on its own thread. The UI polls the progress properties instead of being called back.</summary>
public abstract class FileOperation
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly ManualResetEventSlim _gate = new(true);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _skipAllErrors;
    private ProtectedChoice? _protectedForAll;
    private Administrator? _administrator;
    private bool _allAsAdministrator;
    /// <summary>What an administrator may remove, with everything below it.</summary>
    private readonly HashSet<string> _removable = new(StringComparer.OrdinalIgnoreCase);

    private long _bytesDone, _bytesTotal, _currentDone, _currentTotal;
    private int _filesDone, _filesTotal;
    private volatile string _currentFile = "";
    private volatile bool _isCounting;

    /// <summary>So often a step is tried again by itself when the connection was lost.</summary>
    public const int MostRetries = 10;
    private volatile int _retry;
    private int _retries;
    private string? _retriedPath;
    /// <summary>A computer in the network has answered, and since then nothing was given up. Whoever types a wrong name or has switched the server off wants to know that at once.</summary>
    private bool _isReached;

    public abstract string Title { get; }
    /// <summary>What it is about, as short as possible, because operations that wait have nothing else to tell them apart.</summary>
    public virtual string Subject => "";
    /// <summary>How often all data are handled: twice when copies are read back. The byte counts contain every pass.</summary>
    public virtual int Passes => 1;
    public OperationState State { get; private set; } = OperationState.Queued;
    public Exception? Error { get; private set; }
    public int Skipped { get; private set; }
    public DateTime Started { get; private set; }
    public Task Completion => _finished.Task;

    /// <summary>Directories whose contents may have changed, for refreshing panels without a watcher.</summary>
    public List<string> TouchedDirectories { get; } = [];

    /// <summary>True as long as the totals are only what was found so far. Nothing is copied yet then.</summary>
    public bool IsCounting { get => _isCounting; protected set => _isCounting = value; }

    /// <summary>The number of the try that runs or is waited for after the connection was lost, until something arrives again. Otherwise 0.</summary>
    public int Retry => _retry;

    /// <summary>For tests: how long to wait before a try. Together it is a little more than a minute, which is enough for a wireless network, but not for a server that starts anew.</summary>
    internal Func<int, TimeSpan> RetryPause { get; init; } = number => TimeSpan.FromSeconds(Math.Min(2 * number, 10));

    public string CurrentFile { get => _currentFile; protected set => _currentFile = value; }
    public long BytesDone => Interlocked.Read(ref _bytesDone);
    public long BytesTotal => Interlocked.Read(ref _bytesTotal);
    public long CurrentDone => Interlocked.Read(ref _currentDone);
    public long CurrentTotal => Interlocked.Read(ref _currentTotal);
    public int FilesDone => Volatile.Read(ref _filesDone);
    public int FilesTotal => Volatile.Read(ref _filesTotal);
    public bool IsActive => State is OperationState.Queued or OperationState.Running or OperationState.Paused;
    /// <summary>One that was cancelled before its turn stays in the queue until then, but does not wait for anything any more.</summary>
    public bool IsWaiting => State == OperationState.Queued && !_cancel.IsCancellationRequested;

    public double Fraction
    {
        get
        {
            if (State == OperationState.Completed) return 1;
            if (BytesTotal > 0) return Math.Clamp((double)BytesDone / BytesTotal, 0, 1);
            return FilesTotal > 0 ? Math.Clamp((double)FilesDone / FilesTotal, 0, 1) : 0;
        }
    }

    public required IOperationPrompts Prompts { get; init; }
    protected CancellationToken Token => _cancel.Token;

    protected abstract void Execute();

    private protected static string Describe(IReadOnlyList<TransferItem> items) => items.Count == 1 ? PathUtil.FileName(items[0].Source) : $"{items.Count} items";

    /// <summary>Runs to the end on the calling thread. Never throws; see State and Error.</summary>
    public void Run()
    {
        try
        {
            Token.ThrowIfCancellationRequested();
            Started = DateTime.UtcNow;
            State = OperationState.Running;
            Execute();
            State = OperationState.Completed;
        }
        catch (OperationCanceledException)
        {
            State = OperationState.Cancelled;
        }
        catch (Exception e)
        {
            Error = e;
            State = OperationState.Failed;
        }
        finally
        {
            _administrator?.Dispose();
            _finished.TrySetResult();
        }
    }

    public void Cancel()
    {
        _cancel.Cancel();
        _gate.Set();
    }

    public void TogglePause()
    {
        if (State == OperationState.Running) { _gate.Reset(); State = OperationState.Paused; }
        else if (State == OperationState.Paused) { State = OperationState.Running; _gate.Set(); }
    }

    /// <summary>Waits while paused and throws when cancelled.</summary>
    protected void Checkpoint()
    {
        if (!_gate.IsSet) _gate.Wait(Token);
        Token.ThrowIfCancellationRequested();
    }

    protected void SetTotals(int files, long bytes)
    {
        Volatile.Write(ref _filesTotal, files);
        Interlocked.Exchange(ref _bytesTotal, bytes);
    }

    protected void AddTotals(int files, long bytes)
    {
        Interlocked.Add(ref _filesTotal, files);
        Interlocked.Add(ref _bytesTotal, bytes);
    }

    /// <summary>Adds the paths and everything below them to the totals, the directories as well.</summary>
    private protected void CountTrees(IReadOnlyList<string> paths, bool withBytes)
    {
        IsCounting = true;
        using var ahead = new ReadAhead(NativeFind.List, Token);
        FileItem?[] items = ReadAhead.Get(paths, NativeFind.Get, Token);
        ahead.Expect(paths.Where((_, i) => items[i] is { IsDirectory: true, IsLink: false }).Select(p => (p, true)));
        for (int i = 0; i < items.Length; i++)
        {
            CurrentFile = paths[i];
            AddTotals(1, withBytes ? items[i]?.Length ?? 0 : 0);
            if (items[i] is { IsDirectory: true, IsLink: false })
                AddTotals(ListingService.Measure(paths[i], ahead, (files, bytes) => { AddTotals(files, withBytes ? bytes : 0); Checkpoint(); }).Directories, 0);
        }
        IsCounting = false;
    }

    protected void BeginFile(string path, long size)
    {
        CurrentFile = path;
        Interlocked.Exchange(ref _currentDone, 0);
        Interlocked.Exchange(ref _currentTotal, size);
    }

    /// <summary>Moves the current file to an absolute position and the total by the difference.</summary>
    protected void ReportFile(long done)
    {
        if (done > 0) (_isReached, _retry) = (true, 0);
        MoveTo(done);
    }

    private void MoveTo(long done)
    {
        long before = Interlocked.Exchange(ref _currentDone, done);
        Interlocked.Add(ref _bytesDone, done - before);
    }

    protected void EndFile(int files = 1)
    {
        MoveTo(CurrentTotal);
        Interlocked.Add(ref _filesDone, files);
    }

    /// <summary>Runs an action until it succeeds. Returns false when the user chose to skip it.</summary>
    protected bool Attempt(string path, Action action)
    {
        while (true)
        {
            Checkpoint();
            try
            {
                action();
                _retry = _retries = 0;
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or NotSupportedException or InvalidDataException)
            {
                if (!MayRetry(e, path)) return false;
            }
        }
    }

    /// <summary>To be called when something has come from this path or got there.</summary>
    protected void Reached(string path) => _isReached |= PathUtil.IsRemote(path);

    /// <summary>How often the user was asked about an error. Until then nobody can have changed anything about it.</summary>
    protected int Questions { get; private set; }

    /// <summary>Waits a moment after the connection was lost. False when it is time to ask the user.</summary>
    private bool RetriesItself(Exception error, string path)
    {
        if (path != _retriedPath) (_retriedPath, _retries) = (path, 0);
        // What goes wrong with the same file after that can still come from it: a server holds an unfinished copy open for a while.
        if (!_isReached || !(Connection.IsLost(error) || (_retries > 0 && Connection.IsOfWindows(error)))) return false;
        // The next file is not waited for as long, when the user or "Skip all" goes on without this one.
        if (_retries == MostRetries) { _isReached = false; return false; }
        _retry = ++_retries;
        Token.WaitHandle.WaitOne(RetryPause(_retries));
        Token.ThrowIfCancellationRequested();
        return true;
    }

    /// <summary>Tries again by itself after the connection was lost, and otherwise asks what to do about an error. Returns false when the user chose to skip the item.</summary>
    protected bool MayRetry(Exception error, string path)
    {
        Token.ThrowIfCancellationRequested();
        if (RetriesItself(error, path)) return true;
        string message = LongNames.Explain(error, path) + (_retries > 0 ? $"\n\nThe connection was lost before. {_retries} more {(_retries == 1 ? "try" : "tries")} did not help." : "");
        _retry = _retries = 0;
        if (!_skipAllErrors) Questions++;
        ErrorChoice choice = _skipAllErrors ? ErrorChoice.SkipAll : Prompts.OnError(this, message, path);
        if (choice == ErrorChoice.Retry) _isReached = true;
        if (choice == ErrorChoice.Retry) return true;
        if (choice == ErrorChoice.Cancel) throw new OperationCanceledException();
        _skipAllErrors = choice == ErrorChoice.SkipAll;
        Skipped++;
        return false;
    }

    private LongNameChoice? _forLongNames;

    /// <summary>Asks what to do with a name that the target cannot have. Null when the item is to be skipped.</summary>
    protected string? AskForShorterName(string message, string path, string shorter)
    {
        LongNameChoice choice = _forLongNames ?? (_skipAllErrors ? LongNameChoice.SkipAll : Prompts.OnLongName(this, message, path, shorter));
        if (choice == LongNameChoice.Cancel) throw new OperationCanceledException();
        if (choice is LongNameChoice.ShortenAll or LongNameChoice.SkipAll) _forLongNames = choice;
        if (choice is LongNameChoice.Shorten or LongNameChoice.ShortenAll) return shorter;
        Skipped++;
        return null;
    }

    /// <summary>The helper, after AskForRights has answered that an administrator may do it.</summary>
    protected Administrator Helper => _administrator!;

    /// <summary>True when the user has agreed already that an administrator does what is needed there.</summary>
    protected bool HasAgreed(HashSet<string> agreed, string place) => _allAsAdministrator || IsBelow(place, agreed);

    /// <summary>
    /// Finds out with whose rights something can be done, and asks the user before it is those of an administrator. Belongs into an Attempt, because the helper may not start.
    /// </summary>
    /// <param name="agreed">What the user has agreed to so far. It counts for everything below as well.</param>
    /// <param name="isDenied">Asked again after "Retry", because the rights may have been changed.</param>
    protected Rights AskForRights(HashSet<string> agreed, string place, Func<bool> isDenied, string message, string path)
    {
        while (isDenied())
        {
            Checkpoint();
            bool isKnown = HasAgreed(agreed, place), forAll = false;
            if (!isKnown)
            {
                ErrorChoice choice = _skipAllErrors ? ErrorChoice.SkipAll : Prompts.OnDenied(this, message, path);
                if (choice == ErrorChoice.Retry) continue;
                if (choice == ErrorChoice.Cancel) throw new OperationCanceledException();
                if (choice is ErrorChoice.Skip or ErrorChoice.SkipAll)
                {
                    _skipAllErrors = choice == ErrorChoice.SkipAll;
                    Skipped++;
                    return Rights.None;
                }
                forAll = choice == ErrorChoice.AllAsAdministrator;
            }
            if (_administrator is not { IsThere: true })
            {
                _administrator?.Dispose();
                _administrator = Prompts.StartAdministrator(this, Token);
                // Refused in the window of Windows. Nothing is agreed to any more, or that window would come again and again.
                if (_administrator is null) { _allAsAdministrator = false; agreed.Clear(); continue; }
            }
            _allAsAdministrator |= forAll;
            if (!isKnown) agreed.Add(place);
            return Rights.Administrator;
        }
        return Rights.Own;
    }

    /// <summary>With whose rights something can be removed.</summary>
    protected Rights RightsToRemove(string path) =>
        AskForRights(_removable, path, () => Administrator.IsRemovalDenied(path), $"You need administrator rights to remove this:\n\n{path}", path);

    /// <summary>Removes something, as administrator when the rights of the user do not suffice and the user agrees. Returns false when it is skipped. Belongs into an Attempt.</summary>
    /// <param name="other">What the administrator does with the path. Otherwise it is deleted for good.</param>
    protected bool Remove(string path, Action own, Action<Administrator, string>? other = null)
    {
        // Finding out about the rights first would take time with every file.
        try { own(); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && Administrator.IsRemovalDenied(path)) { }
        switch (RightsToRemove(path))
        {
            case Rights.None: return false;
            case Rights.Own: own(); return true;
        }
        string place = Administrator.PlaceOf(path) ?? throw new IOException("Not found: " + path);
        if (other is null) Helper.Delete(place); else other(Helper, place);
        return true;
    }

    protected bool AttemptRemoval(string path, Action own, Action<Administrator, string>? other = null)
    {
        bool isRemoved = true;
        return Attempt(path, () => isRemoved = Remove(path, own, other)) && isRemoved;
    }

    protected static bool IsBelow(string path, HashSet<string> directories)
    {
        for (string? d = path; d is not null; d = Path.GetDirectoryName(d))
            if (directories.Contains(d)) return true;
        return false;
    }

    /// <summary>For something that is skipped without an error.</summary>
    protected void LeaveOut() => Skipped++;

    protected bool MayTouchProtected(string path)
    {
        ProtectedChoice choice = _protectedForAll ?? Prompts.OnWriteProtected(this, path);
        if (choice is ProtectedChoice.All or ProtectedChoice.SkipAll) _protectedForAll = choice;
        if (choice == ProtectedChoice.Cancel) throw new OperationCanceledException();
        bool allowed = choice is ProtectedChoice.Yes or ProtectedChoice.All;
        if (!allowed) Skipped++;
        return allowed;
    }

    protected void Touch(string? directory)
    {
        if (directory is null) return;
        lock (TouchedDirectories)
            if (!TouchedDirectories.Contains(directory, StringComparer.OrdinalIgnoreCase)) TouchedDirectories.Add(directory);
    }
}

/// <summary>Starts operations at once, or one after another when they are queued.</summary>
public sealed class OperationManager
{
    private readonly object _lock = new();
    private readonly List<FileOperation> _active = [];
    private Task _queue = Task.CompletedTask;

    /// <summary>Raised on a background thread.</summary>
    public event Action<FileOperation>? Finished;
    public event Action<FileOperation>? Added;

    /// <summary>In the order in which they were started, without those that were cancelled before their turn.</summary>
    public IReadOnlyList<FileOperation> Active { get { lock (_lock) return [.. _active.Where(o => o.State != OperationState.Queued || o.IsWaiting)]; } }

    public Task Start(FileOperation operation, bool queued = false)
    {
        lock (_lock)
        {
            _active.Add(operation);
            if (queued) _queue = _queue.ContinueWith(_ => Launch(operation), TaskScheduler.Default).Unwrap();
            else _ = Launch(operation);
        }
        Added?.Invoke(operation);
        return operation.Completion;
    }

    /// <summary>Pauses what is running. Only when nothing is, all paused ones go on.</summary>
    public void TogglePauseAll()
    {
        var active = Active;
        OperationState from = active.Any(o => o.State == OperationState.Running) ? OperationState.Running : OperationState.Paused;
        foreach (FileOperation operation in active.Where(o => o.State == from)) operation.TogglePause();
    }

    private Task Launch(FileOperation operation)
    {
        // The shell's recycle bin functions need a single threaded apartment.
        var thread = new Thread(() =>
        {
            operation.Run();
            lock (_lock) _active.Remove(operation);
            Finished?.Invoke(operation);
        }) { IsBackground = true, Name = operation.Title };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return operation.Completion;
    }
}
