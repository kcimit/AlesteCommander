using System.ComponentModel;
using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Operations;

public enum OperationState { Queued, Running, Paused, Completed, Cancelled, Failed }

public enum ErrorChoice { Retry, Skip, SkipAll, Cancel }

public enum ConflictChoice { Overwrite, OverwriteAll, OverwriteOlder, Skip, SkipAll, Rename, RenameAll, Cancel }

public enum ProtectedChoice { Yes, All, Skip, SkipAll, Cancel }

/// <param name="Note">What the user cannot know about the file that is there.</param>
/// <param name="FreeName">A name to propose, where the target is no file on a drive.</param>
public sealed record Conflict(FileItem Source, FileItem Target, string? Note = null, string? FreeName = null);

/// <summary>Questions an operation may ask. Called on the operation's thread and may block it.</summary>
public interface IOperationPrompts
{
    ErrorChoice OnError(FileOperation operation, string message, string path);
    (ConflictChoice Choice, string? NewName) OnConflict(FileOperation operation, Conflict conflict);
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

    private long _bytesDone, _bytesTotal, _currentDone, _currentTotal;
    private int _filesDone, _filesTotal;
    private volatile string _currentFile = "";

    public abstract string Title { get; }
    /// <summary>How often all data are handled: twice when copies are read back. The byte counts contain every pass.</summary>
    public virtual int Passes => 1;
    public OperationState State { get; private set; } = OperationState.Queued;
    public Exception? Error { get; private set; }
    public int Skipped { get; private set; }
    public DateTime Started { get; private set; }
    public Task Completion => _finished.Task;

    /// <summary>Directories whose contents may have changed, for refreshing panels without a watcher.</summary>
    public List<string> TouchedDirectories { get; } = [];

    public string CurrentFile { get => _currentFile; protected set => _currentFile = value; }
    public long BytesDone => Interlocked.Read(ref _bytesDone);
    public long BytesTotal => Interlocked.Read(ref _bytesTotal);
    public long CurrentDone => Interlocked.Read(ref _currentDone);
    public long CurrentTotal => Interlocked.Read(ref _currentTotal);
    public int FilesDone => Volatile.Read(ref _filesDone);
    public int FilesTotal => Volatile.Read(ref _filesTotal);
    public bool IsActive => State is OperationState.Queued or OperationState.Running or OperationState.Paused;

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

    protected void BeginFile(string path, long size)
    {
        CurrentFile = path;
        Interlocked.Exchange(ref _currentDone, 0);
        Interlocked.Exchange(ref _currentTotal, size);
    }

    /// <summary>Moves the current file to an absolute position and the total by the difference.</summary>
    protected void ReportFile(long done)
    {
        long before = Interlocked.Exchange(ref _currentDone, done);
        Interlocked.Add(ref _bytesDone, done - before);
    }

    protected void EndFile(int files = 1)
    {
        ReportFile(CurrentTotal);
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
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or NotSupportedException or InvalidDataException)
            {
                if (!MayRetry(e, path)) return false;
            }
        }
    }

    /// <summary>Asks what to do about an error. Returns false when the user chose to skip the item.</summary>
    protected bool MayRetry(Exception error, string path)
    {
        Token.ThrowIfCancellationRequested();
        ErrorChoice choice = _skipAllErrors ? ErrorChoice.SkipAll : Prompts.OnError(this, error.Message, path);
        if (choice == ErrorChoice.Retry) return true;
        if (choice == ErrorChoice.Cancel) throw new OperationCanceledException();
        _skipAllErrors = choice == ErrorChoice.SkipAll;
        Skipped++;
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

    public IReadOnlyList<FileOperation> Active { get { lock (_lock) return [.. _active]; } }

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
