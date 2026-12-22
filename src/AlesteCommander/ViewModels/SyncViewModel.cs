using System.IO;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Settings;
using AlesteCommander.Core.Sync;

namespace AlesteCommander.ViewModels;

/// <summary>What the user wants to happen with the chosen files.</summary>
public enum SyncChoice { None, Default, ToTheRight, ToTheLeft, Reverse }

public sealed class SyncLine(SyncEntry entry, BehaviorSettings format) : ObservableObject
{
    public SyncEntry Entry => entry;
    public string Name => entry.RelativePath;
    public string LeftSize => entry.Left is null ? "" : SizeFormat.Format(entry.Left.Length);
    public string LeftDate => entry.Left is null ? "" : format.DateText(entry.Left);
    public string RightSize => entry.Right is null ? "" : SizeFormat.Format(entry.Right.Length);
    public string RightDate => entry.Right is null ? "" : format.DateText(entry.Right);
    public string Arrow => entry.Action switch
    {
        SyncAction.CopyRight => "→", SyncAction.CopyLeft => "←", SyncAction.DeleteRight => "✕ right", SyncAction.DeleteLeft => "✕ left",
        _ => entry.Problem is not null ? "?" : entry.State == SyncState.Equal ? "=" : "≠",
    };

    public void Choose(SyncChoice choice)
    {
        entry.Action = choice switch
        {
            SyncChoice.Default => entry.Default,
            SyncChoice.ToTheRight => entry.Left is null ? SyncAction.None : SyncAction.CopyRight,
            SyncChoice.ToTheLeft => entry.Right is null ? SyncAction.None : SyncAction.CopyLeft,
            SyncChoice.Reverse => entry.Action switch
            {
                SyncAction.CopyRight => entry.Right is null ? SyncAction.DeleteLeft : SyncAction.CopyLeft,
                SyncAction.CopyLeft => entry.Left is null ? SyncAction.DeleteRight : SyncAction.CopyRight,
                SyncAction.DeleteLeft => SyncAction.CopyRight,
                SyncAction.DeleteRight => SyncAction.CopyLeft,
                _ => SyncAction.None,
            },
            _ => SyncAction.None,
        };
        Notify(nameof(Arrow));
    }
}

/// <summary>Synchronize directories: the options, the compared files and what will happen with them.</summary>
public sealed class SyncViewModel : ObservableObject
{
    private const string Title = "Synchronize";

    private readonly IAppHost _host;
    private readonly IDialogs _dialogs;
    private List<SyncLine> _all = [];
    private (string Left, string Right) _compared;
    private CancellationTokenSource? _cancel;
    private bool _synchronizing, _closed;

    public SyncViewModel(IAppHost host, IDialogs dialogs, string left, string right)
    {
        (_host, _dialogs, Left, Right) = (host, dialogs, left, right);
        CompareCommand = new RelayCommand(() =>
        {
            if (!IsComparing) return CompareAsync();
            Stop();
            return Task.CompletedTask;
        });
        SynchronizeCommand = new RelayCommand(SynchronizeAsync, () => !_synchronizing && !IsComparing && Work.Count > 0);
        ViewCommand = new RelayCommand(() => { if ((Selected?.Entry.Left ?? Selected?.Entry.Right) is { } item) _dialogs.View([item.FullPath], 0); });
    }

    public string Left { get; set { if (Set(ref field, value)) Forget(); } }
    public string Right { get; set { if (Set(ref field, value)) Forget(); } }
    public string Mask { get; set { if (Set(ref field, value)) Forget(); } } = "*";
    public bool Subdirectories { get; set { if (Set(ref field, value)) Forget(); } } = true;
    public bool ByContent { get; set { if (Set(ref field, value)) Forget(); } }
    public bool IgnoreDate { get; set { if (Set(ref field, value)) Forget(); } }
    /// <summary>Make the right side like the left one, including deletions.</summary>
    public bool Mirror { get; set { if (Set(ref field, value)) Forget(); } }
    public bool ShowEqual { get; set { if (Set(ref field, value)) Filter(); } }
    public bool ShowSingles { get; set { if (Set(ref field, value)) Filter(); } } = true;

    /// <summary>The visible lines. Only these are executed, so hiding singles really leaves them alone.</summary>
    public IReadOnlyList<SyncLine> Lines { get; private set => Set(ref field, value); } = [];
    public SyncLine? Selected { get; set => Set(ref field, value); }
    public string Status { get; private set => Set(ref field, value); } = "Press Compare.";
    public bool IsComparing { get; private set { if (Set(ref field, value)) { Notify(nameof(CompareText)); SynchronizeCommand.Refresh(); } } }
    public string CompareText => IsComparing ? "Stop" : "Compare";

    public RelayCommand CompareCommand { get; }
    public RelayCommand SynchronizeCommand { get; }
    public RelayCommand ViewCommand { get; }

    private List<SyncEntry> Work => Lines.Select(l => l.Entry).Where(e => e.Action != SyncAction.None).ToList();

    public void Stop() => _cancel?.Cancel();

    /// <summary>Drops the lines when they no longer belong to the directories and options that are shown. Nothing may be done with them then.</summary>
    private void Forget()
    {
        Stop();
        if (_all.Count == 0) return;
        _all = [];
        Lines = [];
        Status = "Press Compare.";
        SynchronizeCommand.Refresh();
    }

    public void Close()
    {
        _closed = true;
        Stop();
    }

    public void Choose(SyncChoice choice, IEnumerable<SyncLine> lines)
    {
        foreach (SyncLine line in lines) line.Choose(choice);
        UpdateStatus();
    }

    public async Task CompareAsync()
    {
        if (IsComparing) return;
        var options = new SyncOptions { Subdirectories = Subdirectories, ByContent = ByContent, IgnoreDate = IgnoreDate, Asymmetric = Mirror, Masks = Mask };
        string left = PathUtil.FromInput(Left, _host.ActiveDirectory.Path), right = PathUtil.FromInput(Right, _host.ActiveDirectory.Path);
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        IsComparing = true;
        Status = "Comparing …";
        IProgress<string> progress = new Progress<string>(path => { if (_cancel == cancel) Status = "Comparing " + path; });
        long last = 0;
        try
        {
            var entries = await Task.Run(() => DirectoryComparer.Compare(left, right, options, path =>
            {
                if (Environment.TickCount64 - last < 100) return;
                last = Environment.TickCount64;
                progress.Report(path);
            }, cancel.Token), cancel.Token);
            // A directory may have been changed at the last moment.
            cancel.Token.ThrowIfCancellationRequested();
            _cancel = null;
            _compared = (left, right);
            _all = entries.Select(e => new SyncLine(e, _host.Settings.Behavior)).ToList();
            Filter();
        }
        catch (OperationCanceledException) { Forget(); Status = "Stopped."; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Forget();
            Status = "";
            _dialogs.Message(Title, e.Message);
        }
        finally
        {
            _cancel = null;
            IsComparing = false;
        }
    }

    private void Filter()
    {
        Lines = _all.Where(l => l.Entry.State switch
        {
            SyncState.Equal => ShowEqual,
            SyncState.LeftOnly or SyncState.RightOnly => ShowSingles,
            _ => true,
        }).ToList();
        UpdateStatus();
    }

    private static string Summary(List<SyncEntry> work)
    {
        (int Count, long Bytes) Sum(SyncAction action) => (work.Count(e => e.Action == action), work.Where(e => e.Action == action).Sum(e => (action is SyncAction.CopyRight or SyncAction.DeleteLeft ? e.Left : e.Right)?.Length ?? 0));
        var parts = new List<string>();
        foreach (var (action, text) in new[] { (SyncAction.CopyRight, "copy to the right"), (SyncAction.CopyLeft, "copy to the left"), (SyncAction.DeleteRight, "DELETE on the right"), (SyncAction.DeleteLeft, "DELETE on the left") })
            if (Sum(action) is { Count: > 0 } sum) parts.Add($"{text}: {sum.Count} ({SizeFormat.Format(sum.Bytes)})");
        return string.Join(",  ", parts);
    }

    private void UpdateStatus()
    {
        var work = Work;
        string unread = _all.Count(l => l.Entry.Problem is not null) is > 0 and var count ? $"  {count} could not be compared (?)." : "";
        Status = work.Count == 0 ? $"{_all.Count} files compared, nothing to do.{unread}" : $"{_all.Count} files compared.{unread}  {Summary(work)}";
        SynchronizeCommand.Refresh();
    }

    /// <summary>Files that are still as they were compared, and still missing on the other side. What is gone already is in neither list.</summary>
    private static (List<string> Deletions, List<string> Changed) StillSuperfluous(List<(FileItem Item, string Other)> files)
    {
        var (deletions, changed) = (new List<string>(), new List<string>());
        foreach (var (item, other) in files)
        {
            if (NativeFind.Get(item.FullPath) is not { } now) continue;
            bool same = (now.Length, now.ModifiedUtcTicks) == (item.Length, item.ModifiedUtcTicks) && NativeFind.Get(other) is null;
            (same ? deletions : changed).Add(item.FullPath);
        }
        return (deletions, changed);
    }

    public async Task SynchronizeAsync()
    {
        var work = Work;
        if (_synchronizing || IsComparing || work.Count == 0) return;
        var (left, right) = _compared;
        if (!_dialogs.Confirm(Title, $"Left: {left}\nRight: {right}\n\n" + Summary(work).Replace(",  ", "\n") + "\n\nExisting files are overwritten. Deleted files go to the recycle bin where the drive has one.", "Synchronize")) return;
        var copies = work.Where(e => e.Action is SyncAction.CopyRight or SyncAction.CopyLeft).Select(e => e.Action == SyncAction.CopyRight
            ? new TransferItem(e.Left!.FullPath, PathUtil.Combine(right, e.RelativePath)) : new TransferItem(e.Right!.FullPath, PathUtil.Combine(left, e.RelativePath))).ToList();
        // The policy is only for files that are still as they were shown.
        var known = new Dictionary<string, FileItem?>(StringComparer.OrdinalIgnoreCase);
        foreach (SyncEntry e in work)
            if (e.Action == SyncAction.CopyRight) known[PathUtil.Combine(right, e.RelativePath)] = e.Right;
            else if (e.Action == SyncAction.CopyLeft) known[PathUtil.Combine(left, e.RelativePath)] = e.Left;
        var superfluous = work.Where(e => e.Action is SyncAction.DeleteLeft or SyncAction.DeleteRight)
            .Select(e => e.Action == SyncAction.DeleteLeft ? (Item: e.Left!, Other: PathUtil.Combine(right, e.RelativePath)) : (Item: e.Right!, Other: PathUtil.Combine(left, e.RelativePath))).ToList();
        _synchronizing = true;
        SynchronizeCommand.Refresh();
        Status = "Synchronizing …";
        try
        {
            FileOperation? copy = copies.Count == 0 ? null : new TransferOperation(copies, false) { Prompts = _dialogs.Prompts, Policy = ConflictChoice.OverwriteAll, Known = known, Verify = _host.Settings.Behavior.VerifyCopies };
            if (copy is not null) await _host.Operations.Start(copy);
            if (superfluous.Count > 0 && copy?.State is null or OperationState.Completed)
            {
                var (deletions, changed) = await Task.Run(() => StillSuperfluous(superfluous));
                if (changed.Count > 0)
                    _dialogs.Message(Title, "These files were changed after the directories had been compared, or are on both sides now. They were not deleted:\n\n"
                        + string.Join("\n", changed.Take(20)) + (changed.Count > 20 ? $"\n… and {changed.Count - 20} more" : ""));
                foreach (var group in deletions.GroupBy(DeleteOperation.HasRecycleBin))
                    await _host.Operations.Start(new DeleteOperation(group.ToList(), group.Key ? DeleteMode.RecycleBin : DeleteMode.Permanent) { Prompts = _dialogs.Prompts });
            }
        }
        finally
        {
            _synchronizing = false;
            SynchronizeCommand.Refresh();
        }
        if (!_closed) await CompareAsync();
    }
}
