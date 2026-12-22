using System.IO;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Rename;

namespace AlesteCommander.ViewModels;

public sealed record RenameLine(string Old, string New, string Note);

/// <summary>Multi-rename: masks and options, the preview that follows every change, renaming and undoing.</summary>
public sealed class MultiRenameViewModel : ObservableObject
{
    private const string Title = "Multi-rename";

    private readonly IAppHost _host;
    private readonly IDialogs _dialogs;
    private List<FileItem> _items;
    private List<string>? _edited;
    private List<RenameRow> _rows = [];
    private List<(string From, string To)> _done = [];
    private bool _loading, _busy, _filling;
    private readonly CancellationTokenSource _closed = new();
    /// <summary>What is in the directories. Null until they were read.</summary>
    private TakenNames? _taken;

    public MultiRenameViewModel(IAppHost host, IDialogs dialogs, List<FileItem> items)
    {
        (_host, _dialogs, _items) = (host, dialogs, items);
        RenameCommand = new RelayCommand(RenameAsync, () => !_busy && _rows.Any(r => r.Changes && r.Error is null));
        UndoCommand = new RelayCommand(UndoAsync, () => !_busy && _done.Count > 0);
        EditNamesCommand = new RelayCommand(EditNames, () => !_busy);
        ResetCommand = new RelayCommand(Reset);
        SavePresetCommand = new RelayCommand(SavePreset);
        DeletePresetCommand = new RelayCommand(DeletePreset);
        FillPresets(0);
        Preview();
        Checked = CheckAsync();
    }

    /// <summary>Ends when the preview also knows which names exist already.</summary>
    internal Task Checked { get; private set; }

    public string NameMask { get; set => Change(ref field, value); } = "[N]";
    public string ExtensionMask { get; set => Change(ref field, value); } = "[E]";
    public string Find { get; set => Change(ref field, value); } = "";
    public string Replace { get; set => Change(ref field, value); } = "";
    public bool Regex { get; set => Change(ref field, value); }
    public bool CaseSensitive { get; set => Change(ref field, value); }
    public bool OnlyFirst { get; set => Change(ref field, value); }
    public CaseStyle NameCase { get; set => Change(ref field, value); }
    public CaseStyle ExtensionCase { get; set => Change(ref field, value); }
    public string CounterStart { get; set => Change(ref field, value); } = "1";
    public string CounterStep { get; set => Change(ref field, value); } = "1";
    public string CounterWidth { get; set => Change(ref field, value); } = "1";

    public IReadOnlyList<string> Presets { get; private set => Set(ref field, value); } = [];
    /// <summary>Index into Presets. The first one is "none".</summary>
    public int SelectedPreset
    {
        get;
        set { if (Set(ref field, value) && !_filling && Chosen is >= 0 and var chosen) Load(_host.Settings.RenamePresets[chosen]); }
    }

    private int Chosen => NamedChoice.Find(_host.Settings.RenamePresets, p => p.Name, Presets, SelectedPreset);

    public IReadOnlyList<RenameLine> Lines { get; private set => Set(ref field, value); } = [];
    public string Status { get; private set => Set(ref field, value); } = "";

    public RelayCommand RenameCommand { get; }
    public RelayCommand UndoCommand { get; }
    public RelayCommand EditNamesCommand { get; }
    public RelayCommand ResetCommand { get; }
    public RelayCommand SavePresetCommand { get; }
    public RelayCommand DeletePresetCommand { get; }

    private void Change<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        if (Set(ref field, value, name)) Preview();
    }

    public RenamePreset Build()
    {
        static int Number(string text, int fallback) => int.TryParse(text, out int value) ? value : fallback;
        return new RenamePreset
        {
            NameMask = NameMask, ExtensionMask = ExtensionMask, Find = Find, Replace = Replace, Regex = Regex, CaseSensitive = CaseSensitive, OnlyFirst = OnlyFirst, NameCase = NameCase, ExtensionCase = ExtensionCase,
            CounterStart = Number(CounterStart, 1), CounterStep = Number(CounterStep, 1), CounterWidth = Math.Clamp(Number(CounterWidth, 1), 1, 20),
        };
    }

    public void Load(RenamePreset preset)
    {
        _loading = true; // one preview at the end is enough
        (NameMask, ExtensionMask, Find, Replace) = (preset.NameMask, preset.ExtensionMask, preset.Find, preset.Replace);
        (Regex, CaseSensitive, OnlyFirst) = (preset.Regex, preset.CaseSensitive, preset.OnlyFirst);
        (NameCase, ExtensionCase) = (preset.NameCase, preset.ExtensionCase);
        (CounterStart, CounterStep, CounterWidth) = (preset.CounterStart.ToString(), preset.CounterStep.ToString(), preset.CounterWidth.ToString());
        _loading = false;
        Preview();
    }

    private void Reset()
    {
        _edited = null;
        Load(new RenamePreset());
        SelectedPreset = 0;
    }

    private void FillPresets(int selected)
    {
        _filling = true; // the masks stay as they are
        Presets = NamedChoice.Names(_host.Settings.RenamePresets, p => p.Name);
        SelectedPreset = selected;
        _filling = false;
        Notify(nameof(SelectedPreset)); // the new list has made the window forget it
    }

    /// <summary>Another window may have saved or deleted presets in the meantime.</summary>
    public void RenewPresets()
    {
        var names = NamedChoice.Names(_host.Settings.RenamePresets, p => p.Name);
        if (!names.SequenceEqual(Presets)) FillPresets(Math.Max(0, names.IndexOf(Presets[SelectedPreset])));
    }

    private void SavePreset()
    {
        if (_dialogs.Ask("Save preset", "Name:") is not { Length: > 0 } name) return;
        var presets = _host.Settings.RenamePresets;
        presets.RemoveAll(p => p.Name == name);
        presets.Add(Build() with { Name = name });
        _host.SaveSettings();
        FillPresets(presets.Count);
    }

    private void DeletePreset()
    {
        if (SelectedPreset <= 0) return;
        if (Chosen is >= 0 and var chosen)
        {
            _host.Settings.RenamePresets.RemoveAt(chosen);
            _host.SaveSettings();
        }
        FillPresets(0);
    }

    /// <summary>Runs at every letter that is typed, so it never asks the disk: that takes seconds with many files on a network drive.</summary>
    private void Preview()
    {
        if (_loading) return;
        bool Exists(string path) => _taken?.Contains(path) == true;
        _rows = _edited is null ? RenameEngine.Preview(_items, Build(), Exists) : RenameEngine.Validate(_items, _edited, exists: Exists);
        Lines = _rows.Select(r => new RenameLine(PathUtil.FileName(r.Item.FullPath), r.NewName, r.Error ?? (r.Changes ? "" : "unchanged"))).ToList();
        int errors = _rows.Count(r => r.Error is not null), changes = _rows.Count(r => r.Changes && r.Error is null);
        Status = $"{changes} of {_rows.Count} will be renamed" + (errors > 0 ? $", {errors} cannot be" : "") + (_edited is null ? "" : "  (edited names)");
        RenameCommand.Refresh();
    }

    private async Task CheckAsync()
    {
        var items = _items;
        try
        {
            TakenNames taken = await Task.Run(() => TakenNames.Read(items, _closed.Token), _closed.Token);
            if (_busy || !ReferenceEquals(items, _items)) return; // renaming reads them itself
            var before = _taken;
            _taken = taken;
            // Otherwise the list stays where it is, and the status goes on showing what the last renaming has done.
            if (before is null || _rows.Select(r => PathUtil.Combine(Path.GetDirectoryName(r.Item.FullPath) ?? "", r.NewName)).Any(p => before.Contains(p) != taken.Contains(p))) Preview();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The user may have deleted in a panel what was in the way.</summary>
    public void CheckAgain()
    {
        if (!_busy && Checked.IsCompleted) Checked = CheckAsync();
    }

    public void Close() => _closed.Cancel();

    private void EditNames()
    {
        string? text = _dialogs.Ask("Edit names", "One name per line, in the same order (F2 accepts):", string.Join("\r\n", _rows.Select(r => r.NewName)), multiline: true);
        if (text is null) return;
        string[] names = text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        if (names.Length != _items.Count) { _dialogs.Message("Edit names", $"{_items.Count} names are needed, but there are {names.Length}."); return; }
        _edited = [.. names];
        Preview();
    }

    public async Task RenameAsync()
    {
        var (items, rows) = (_items, _rows);
        SetBusy(true);
        try
        {
            // Other programs may have made files since the directories were read.
            _taken = await Task.Run(() => TakenNames.Read(items));
            var now = RenameEngine.Validate(items, rows.Select(r => r.NewName).ToList(), exists: _taken.Contains);
            rows = rows.Zip(now, (before, after) => before.Error is null or RenameEngine.Exists ? after : before).ToList();
            int errors = rows.Count(r => r.Error is not null);
            if (errors > 0 && !_dialogs.Confirm(Title, $"{errors} file(s) cannot be renamed and will be skipped. Continue?", "Continue")) { Preview(); return; }
        }
        finally { SetBusy(false); }
        // As long as nothing has a new name, the last renaming can still be undone.
        await ExecuteAsync(() =>
        {
            var (done, errors) = RenameEngine.Execute(rows);
            return (done, errors, done.Count > 0 ? done : _done);
        });
    }

    public Task UndoAsync()
    {
        var renamed = _done;
        return ExecuteAsync(() => RenameEngine.Undo(renamed), "\"Undo\" tries them again.");
    }

    /// <param name="work">Renames, and also returns what can be undone afterwards.</param>
    private async Task ExecuteAsync(Func<(List<(string From, string To)> Done, List<string> Errors, List<(string From, string To)> Undo)> work, string advice = "")
    {
        SetBusy(true);
        List<(string From, string To)> done;
        List<string> errors;
        try
        {
            (done, errors, _done) = await Task.Run(work);
            var before = _items;
            (_items, _taken) = await Task.Run(() =>
            {
                var items = RenameEngine.ReadAgain(before, done);
                return (items, TakenNames.Read(items));
            });
        }
        finally { SetBusy(false); }
        Reset();
        Status = $"{done.Count} renamed" + (errors.Count > 0 ? $", {errors.Count} failed" : "");
        if (errors.Count > 0)
            _dialogs.Message(Title, string.Join("\n", errors.Take(20)) + (errors.Count > 20 ? $"\n… and {errors.Count - 20:N0} more" : "") + (advice.Length > 0 ? "\n\n" + advice : ""));
        _host.RefreshPanels(done);
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        RenameCommand.Refresh();
        UndoCommand.Refresh();
        EditNamesCommand.Refresh();
    }
}
