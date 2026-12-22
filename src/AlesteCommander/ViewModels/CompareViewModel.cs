using System.IO;
using AlesteCommander.Core.Compare;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;

namespace AlesteCommander.ViewModels;

/// <summary>Two files side by side: steps through the differences and takes them over from one file to the other.</summary>
public sealed class CompareViewModel : ObservableObject
{
    /// <summary>Larger texts are compared byte by byte, and still larger files not here at all.</summary>
    private const long MaxText = 32 << 20, MaxBinary = 256 << 20;

    private readonly IAppHost _host;
    private readonly IDialogs _dialogs;
    private readonly Stack<TextEdit> _undo = new();
    private readonly RelayCommand[] _all;
    private CancellationTokenSource? _running, _searching;
    private TextDocument? _left, _right;
    private string _lastSearch = "";

    public CompareViewModel(IAppHost host, IDialogs dialogs, string left, string right)
    {
        (_host, _dialogs, LeftPath, RightPath) = (host, dialogs, left, right);
        bool HasNext() => Content is { } c && Current < c.Differences.Count - 1;
        bool HasPrevious() => Content is not null && Current > 0;
        bool CanCopy() => Content is TextComparison && !IsBusy && Current >= 0;
        _all =
        [
            FirstCommand = new RelayCommand(() => GoTo(0), HasPrevious),
            PreviousCommand = new RelayCommand(() => GoTo(Current - 1), HasPrevious),
            NextCommand = new RelayCommand(() => GoTo(Current + 1), HasNext),
            LastCommand = new RelayCommand(() => GoTo(Content!.Differences.Count - 1), HasNext),
            CopyRightCommand = new RelayCommand(() => CopyAsync(true), CanCopy),
            CopyLeftCommand = new RelayCommand(() => CopyAsync(false), CanCopy),
            UndoCommand = new RelayCommand(UndoAsync, () => _undo.Count > 0 && !IsBusy),
            SaveCommand = new RelayCommand(() => Save(), () => IsModified && !IsBusy),
            ReloadCommand = new RelayCommand(ReloadAsync, () => !IsBusy),
            FindCommand = new RelayCommand(() => FindAsync(true), () => Content is not null),
            FindNextCommand = new RelayCommand(() => FindAsync(false), () => Content is not null && !IsSearching),
        ];
    }

    public string LeftPath { get; }
    public string RightPath { get; }
    public string LeftTitle => Title(LeftPath, _left);
    public string RightTitle => Title(RightPath, _right);
    public bool IsModified => _left?.IsModified == true || _right?.IsModified == true;

    public RelayCommand FirstCommand { get; }
    public RelayCommand PreviousCommand { get; }
    public RelayCommand NextCommand { get; }
    public RelayCommand LastCommand { get; }
    public RelayCommand CopyRightCommand { get; }
    public RelayCommand CopyLeftCommand { get; }
    public RelayCommand UndoCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand ReloadCommand { get; }
    public RelayCommand FindCommand { get; }
    public RelayCommand FindNextCommand { get; }

    /// <summary>Asks the window to show a row.</summary>
    public event Action<int>? RowRequested;

    public Comparison? Content { get; private set => Set(ref field, value); }

    /// <summary>What the last search has found, until the next one.</summary>
    public CompareHit? Found { get; private set => Set(ref field, value); }

    public bool IsSearching { get; private set { if (Set(ref field, value)) Update(); } }

    /// <summary>Index of the current difference, -1 when there is none.</summary>
    public int Current { get; private set { if (Set(ref field, value)) Update(); } } = -1;

    public bool IgnoreCase { get; set { if (Set(ref field, value)) _ = CompareAsync(0); } }
    public bool IgnoreSpace { get; set { if (Set(ref field, value)) _ = CompareAsync(0); } }

    /// <summary>Ignoring something makes sense for text only.</summary>
    public bool IsText { get; private set => Set(ref field, value); } = true;
    public bool IsBusy { get; private set { if (Set(ref field, value)) Update(); } }
    public string Status { get; private set => Set(ref field, value); } = "";

    private static string Title(string path, TextDocument? document) => document is null ? path : $"{(document.IsModified ? "* " : "")}{path}   {document.EncodingName}";

    public async Task LoadAsync()
    {
        StopSearch();
        IsBusy = true;
        Status = "Reading …";
        (_left, _right, Content) = (null, null, null);
        _undo.Clear();
        try
        {
            var (left, right, binary) = await Task.Run<(TextDocument?, TextDocument?, Comparison?)>(() =>
            {
                long size = Math.Max(new FileInfo(PathUtil.Extended(LeftPath)).Length, new FileInfo(PathUtil.Extended(RightPath)).Length);
                if (size > MaxBinary) throw new IOException($"Files of more than {SizeFormat.Format(MaxBinary)} cannot be shown side by side.");
                byte[] a = File.ReadAllBytes(PathUtil.Extended(LeftPath)), b = File.ReadAllBytes(PathUtil.Extended(RightPath));
                if (size > MaxText || IsBinary(a) || IsBinary(b)) return (null, null, new BinaryComparison(a, b));
                return (new TextDocument(LeftPath, a), new TextDocument(RightPath, b), null);
            });
            (_left, _right, IsText) = (left, right, binary is null);
            if (binary is null) { await CompareAsync(0); return; }
            Show(binary, 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status = e.Message;
            _dialogs.Message("Compare", e.Message);
        }
        finally
        {
            IsBusy = false;
            Update();
        }

        static bool IsBinary(byte[] bytes) => TextEncoding.LooksBinary(bytes.AsSpan(0, Math.Min(bytes.Length, 8192)));
    }

    /// <param name="current">The difference to go to afterwards.</param>
    private async Task CompareAsync(int current)
    {
        if (_left is not { } left || _right is not { } right) return;
        _running?.Cancel();
        var cancel = _running = new CancellationTokenSource();
        IsBusy = true;
        bool ignoreCase = IgnoreCase, ignoreSpace = IgnoreSpace;
        try
        {
            var content = await Task.Run(() => new TextComparison(left, right, ignoreCase, ignoreSpace, cancel.Token), cancel.Token);
            if (!cancel.IsCancellationRequested) Show(content, current);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_running == cancel) { IsBusy = false; Update(); }
        }
    }

    private void Show(Comparison content, int current)
    {
        StopSearch();
        Found = null;
        Current = -1;
        Content = content;
        Current = Math.Min(current, content.Differences.Count - 1);
        if (Current >= 0) RowRequested?.Invoke(content.Differences[Current].Row);
    }

    private void GoTo(int difference)
    {
        Current = difference;
        RowRequested?.Invoke(Content!.Differences[difference].Row);
    }

    /// <summary>Makes the difference at a row the current one.</summary>
    public void Select(int row)
    {
        if (Content?.DifferenceAt(row) is >= 0 and var difference) Current = difference;
    }

    private async Task CopyAsync(bool toRight)
    {
        var content = (TextComparison)Content!;
        TextDocument target = toRight ? content.Right : content.Left;
        if (!target.IsLossless)
        {
            _dialogs.Message("Compare", $"This file contains bytes that are no text in {target.Encoding.WebName}. Saving would damage it, so it cannot be changed here:\n\n{target.Path}");
            return;
        }
        _undo.Push(content.Copy(Current, toRight));
        await CompareAsync(Current); // the next difference has moved up to the same number
    }

    private async Task UndoAsync()
    {
        TextEdit edit = _undo.Pop();
        edit.Document.Undo(edit);
        await CompareAsync(Math.Max(0, Current));
    }

    /// <summary>Returns false when something could not be saved.</summary>
    private bool Save()
    {
        try
        {
            foreach (TextDocument document in new[] { _left!, _right! }.Where(d => d.IsModified))
            {
                if (document.IsChangedOnDisk && !_dialogs.Confirm("Compare", $"Another program has changed this file in the meantime. Overwrite it?\n\n{document.Path}", "Overwrite")) return false;
                document.Save();
            }
            _host.RefreshPanels();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _dialogs.Message("Compare", e.Message);
            return false;
        }
        finally { Update(); }
    }

    private async Task ReloadAsync()
    {
        if (IsModified && !_dialogs.Confirm("Compare", "Read the files again and drop your changes?", "Read again")) return;
        await LoadAsync();
    }

    /// <summary>Asks what to do with unsaved changes. False keeps the window open.</summary>
    public bool CanClose()
    {
        if (!IsModified) return true;
        return _dialogs.Choose("Compare", "Save the changed files?", "Save", "Discard", "Cancel") switch { 0 => Save(), 1 => true, _ => false };
    }

    public void Close()
    {
        _running?.Cancel();
        StopSearch();
    }

    public void StopSearch()
    {
        _searching?.Cancel();
        _searching = null;
        IsSearching = false;
    }

    /// <summary>Large files take seconds, so it runs in the background and can be stopped.</summary>
    internal async Task FindAsync(bool ask)
    {
        if (ask || _lastSearch.Length == 0)
        {
            if (_dialogs.Ask("Find", "Find text:", _lastSearch) is not { Length: > 0 } text) return;
            _lastSearch = text;
        }
        StopSearch();
        if (Content is not { } content) return; // read again while the question was open
        var cancel = _searching = new CancellationTokenSource();
        var (wanted, after) = (_lastSearch, Found?.Row ?? -1);
        IsSearching = true;
        CompareHit? hit;
        try { hit = await Task.Run(() => content.Find(wanted, after, cancel.Token), cancel.Token); }
        catch (OperationCanceledException) { return; }
        if (cancel.IsCancellationRequested) return;
        StopSearch();
        Found = hit;
        if (hit is not null) RowRequested?.Invoke(hit.Row);
        else _dialogs.Message("Find", $"\"{wanted}\" was not found.");
    }

    private void Update()
    {
        if (IsSearching) Status = "Searching …  Esc stops.";
        else if (!IsBusy && Content is { } content)
            Status = content.Differences.Count == 0 ? Sameness() : $"Difference {Current + 1} of {content.Differences.Count}" + (IsText ? "" : $"    {content.RowCount:N0} rows of 16 bytes");
        Notify(nameof(LeftTitle));
        Notify(nameof(RightTitle));
        foreach (RelayCommand command in _all) command.Refresh();
    }

    private string Sameness()
    {
        if (_left is null || _right is null) return "The files are identical.";
        var reasons = new List<string>();
        if (_left.EncodingName != _right.EncodingName) reasons.Add("the encoding");
        bool text = true, breaks = true;
        for (int i = 0; i < Math.Min(_left.Lines.Count, _right.Lines.Count); i++)
        {
            text &= _left.Lines[i].Text == _right.Lines[i].Text;
            breaks &= _left.Lines[i].End == _right.Lines[i].End;
        }
        if (!breaks) reasons.Add("the line breaks");
        if (!text) reasons.Add("what is ignored");
        return reasons.Count == 0 ? "The files are identical." : $"The same text. Different are only {string.Join(" and ", reasons)}.";
    }
}
