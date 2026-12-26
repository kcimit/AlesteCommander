using System.Windows;
using System.Windows.Controls;
using System.Windows.Shell;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Native;

namespace AlesteCommander.Dialogs;

/// <summary>A field below the panels. All have the same width, so that several stand side by side.</summary>
public abstract class OperationField : Border
{
    protected OperationField()
    {
        this.SetResourceReference(BackgroundProperty, "Ac.Header");
        Width = 600; // fits into the narrowest window
        Padding = new Thickness(10, 3, 10, 8);
        Margin = new Thickness(2, 1, 2, 1);
        CornerRadius = new CornerRadius(4);
    }

    protected static DockPanel Line(UIElement text, UIElement right)
    {
        DockPanel.SetDock(right, Dock.Right);
        var line = new DockPanel();
        line.Children.Add(right);
        line.Children.Add(text);
        return line;
    }
}

/// <summary>Progress of one operation, with pause and cancel. The upper bar is the current file, the lower one everything.</summary>
public sealed class OperationView : OperationField
{
    private readonly FileOperation _operation;
    private readonly ProgressBar _fileBar = Bar(), _bar = Bar();
    private readonly TextBlock _title = Ui.Text("", 12.5, wrap: false), _file = Ui.Text("", 12.5, wrap: false), _filePercent = Ui.Text("", 12.5, dim: true, wrap: false),
        _numbers = Ui.Text("", 12.5, dim: true, wrap: false), _percent = Ui.Text("", 12.5, dim: true, wrap: false);
    private readonly Button _pause;
    private readonly long _created = Environment.TickCount64;
    private long _lastBytes, _lastTime;
    private double _speed;

    public OperationView(FileOperation operation)
    {
        _operation = operation;
        _title.FontWeight = FontWeights.SemiBold;
        _pause = Ui.IconButton(0xE769, "Pause", () => { _operation.TogglePause(); Update(); });
        Child = Ui.Stack(Line(_title, Ui.Row(_pause, Ui.IconButton(0xE711, "Cancel", _operation.Cancel)).Margin(8, 0, -6, 0)),
            Line(_file, _filePercent.Margin(12, 0, 0, 0)), _fileBar, Line(_numbers, _percent.Margin(12, 0, 0, 0)), _bar);
    }

    private static ProgressBar Bar() => new() { Height = 5, Maximum = 1, Margin = new Thickness(0, 3, 0, 4) };

    public long Age => Environment.TickCount64 - _created;

    public void Update()
    {
        long now = Environment.TickCount64, bytes = _operation.BytesDone;
        if (_lastTime == 0) (_lastTime, _lastBytes) = (now, bytes);
        else if (now - _lastTime >= 400)
        {
            double current = (bytes - _lastBytes) * 1000.0 / (now - _lastTime);
            _speed = _speed == 0 ? current : _speed * 0.7 + current * 0.3;
            (_lastTime, _lastBytes) = (now, bytes);
        }
        // The totals still grow then, so there is nothing to compare them with.
        bool isCounting = _operation is { IsCounting: true, State: OperationState.Running or OperationState.Paused };
        _bar.Value = isCounting ? 0 : _operation.Fraction;
        _bar.IsIndeterminate = isCounting && _operation.State == OperationState.Running;
        _pause.Content = Ui.Glyph(_operation.State == OperationState.Paused ? 0xE768 : 0xE769);
        _title.Text = _operation.Title + _operation.State switch { OperationState.Paused => " (paused)", _ => _operation.Retry is > 0 and var retry ? $" (connection lost, retry {retry} of {FileOperation.MostRetries})" : isCounting ? " (counting)" : "" };

        // The end of a path is what differs, and it would be cut off here. The rest is in the hint.
        string path = _operation.CurrentFile;
        _file.Text = PathUtil.FileName(path) is { Length: > 0 } name ? name : path;
        _file.ToolTip = path.Length > 0 ? path : null;
        // Deleting, for example, handles no data, so a file is done at once.
        _fileBar.Visibility = _operation.BytesTotal > 0 ? Visibility.Visible : Visibility.Collapsed;
        long size = isCounting ? 0 : _operation.CurrentTotal;
        _fileBar.Value = size > 0 ? Math.Clamp((double)_operation.CurrentDone / size, 0, 1) : 0;
        _filePercent.Text = size > 0 ? $"{_fileBar.Value * 100:0} %" : "";

        if (isCounting)
        {
            _numbers.Text = $"{SizeFormat.FormatExact(_operation.FilesTotal)} files   {SizeFormat.Format(_operation.BytesTotal / _operation.Passes)}";
            _percent.Text = "";
            return;
        }
        string numbers = $"{_operation.FilesDone}/{_operation.FilesTotal}";
        if (_operation.BytesTotal > 0)
        {
            numbers += $"   {SizeFormat.Format(bytes / _operation.Passes)} of {SizeFormat.Format(_operation.BytesTotal / _operation.Passes)}";
            if (_speed > 1 && _operation.State == OperationState.Running)
            {
                var left = TimeSpan.FromSeconds(Math.Min(359999, (_operation.BytesTotal - bytes) / _speed));
                numbers += $"   {SizeFormat.Format((long)_speed)}/s   {(left.TotalHours >= 1 ? left.ToString(@"h\:mm\:ss") : left.ToString(@"m\:ss"))} left";
            }
        }
        _numbers.Text = numbers;
        _percent.Text = $"{_operation.Fraction * 100:0} %";
    }
}

/// <summary>All operations that wait for their turn, in one field: they have no progress to show yet, and there can be hundreds of them.</summary>
public sealed class WaitingView : OperationField
{
    private readonly TextBlock _title = Ui.Text("", 12.5, wrap: false), _next = Ui.Text("", 12.5, dim: true, wrap: false);
    private readonly Button _each;
    private readonly StackPanel _rows = new();
    private readonly ScrollViewer _list;
    private bool _isOpen;

    public WaitingView()
    {
        _title.FontWeight = FontWeights.SemiBold;
        _each = Ui.IconButton(0xE70D, "Show each of them", () => { _isOpen = !_isOpen; Update(); });
        _list = new ScrollViewer { Content = _rows, MaxHeight = 180, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Child = Ui.Stack(Line(_title, Ui.Row(_each, Ui.IconButton(0xE711, "Cancel all that wait", () => { foreach (FileOperation operation in Operations) operation.Cancel(); })).Margin(8, 0, -6, 0)), _next, _list);
        Update();
    }

    public IReadOnlyList<FileOperation> Operations { get; private set; } = [];

    /// <param name="operations">The next one first.</param>
    public void Show(IReadOnlyList<FileOperation> operations)
    {
        if (operations.SequenceEqual(Operations)) return; // a new row would lose the click that has just begun on the old one
        Operations = operations;
        Update();
    }

    private void Update()
    {
        Visibility = Operations.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool isList = _isOpen && Operations.Count > 1;
        _each.Visibility = Operations.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _each.Content = Ui.Glyph(isList ? 0xE70E : 0xE70D);
        _list.Visibility = isList ? Visibility.Visible : Visibility.Collapsed;
        _next.Visibility = isList ? Visibility.Collapsed : Visibility.Visible;
        _title.Text = $"{Operations.Count} waiting";
        _next.Text = Operations.Count > 0 ? "Next: " + Describe(Operations[0]) : "";
        _rows.Children.Clear();
        if (isList)
            foreach (FileOperation operation in Operations) _rows.Children.Add(Line(Ui.Text(Describe(operation), 12.5, dim: true, wrap: false), Ui.IconButton(0xE711, "Cancel", operation.Cancel, 11)));
    }

    private static string Describe(FileOperation operation) => $"{operation.Title} {operation.Subject}".TrimEnd();
}

/// <summary>
/// What the button on the taskbar shows of all operations together. Those that have ended do not count: a small one beside a large copy would make that look nearly done.
/// </summary>
internal static class TaskbarProgress
{
    /// <param name="asking">A question waits for an answer, perhaps behind another window: red.</param>
    public static (TaskbarItemProgressState State, double Value) Of(IReadOnlyCollection<FileOperation> operations, bool asking)
    {
        if (operations.Count == 0) return (TaskbarItemProgressState.None, 0);
        double value = Together(operations);
        if (asking) return (TaskbarItemProgressState.Error, value);
        if (operations.Any(o => o.State == OperationState.Paused) && !operations.Any(o => o.State == OperationState.Running)) return (TaskbarItemProgressState.Paused, value);
        // As long as files are counted, nobody knows how far it is.
        return (operations.All(o => o.IsCounting || o is { FilesTotal: 0, BytesTotal: 0 }) ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.Normal, value);
    }

    /// <summary>All data together, so that a small operation counts less than a large one. One that handles no data, such as deleting, only counts when no other does.</summary>
    private static double Together(IReadOnlyCollection<FileOperation> operations)
    {
        long bytes = operations.Sum(o => o.BytesTotal);
        // How much a waiting one will have to do is not known yet. Then all count the same.
        bool isKnown = operations.All(o => !o.IsCounting && (o.FilesTotal > 0 || o.BytesTotal > 0));
        return isKnown && bytes > 0 ? Math.Clamp((double)operations.Sum(o => o.BytesDone) / bytes, 0, 1) : operations.Average(o => o.Fraction);
    }
}

/// <summary>Brings the questions of background operations to the UI thread, one at a time.</summary>
public sealed class UiPrompts(Window owner) : IOperationPrompts
{
    private readonly object _turn = new();

    public bool IsAsking { get; private set; }

    private T Ask<T>(Func<T> question)
    {
        lock (_turn)
            return owner.Dispatcher.Invoke(() =>
            {
                IsAsking = true;
                try { return question(); }
                finally { IsAsking = false; }
            });
    }

    public ErrorChoice OnError(FileOperation operation, string message, string path) => Ask(() =>
        MessageDialog.Show(owner, operation.Title, message.Contains(path, StringComparison.OrdinalIgnoreCase) ? message : $"{message}\n\n{path}", ["Retry", "Skip", "Skip all", "Cancel"], 1) switch
        {
            0 => ErrorChoice.Retry, 1 => ErrorChoice.Skip, 2 => ErrorChoice.SkipAll, _ => ErrorChoice.Cancel,
        });

    public ErrorChoice OnDenied(FileOperation operation, string message, string path) => Ask(() =>
    {
        // "Skip" stays the answer of Enter, because these rights are nothing to agree to by accident.
        string[] buttons = operation.FilesTotal > 1 ? ["As administrator", "All as administrator", "Retry", "Skip", "Skip all", "Cancel"] : ["As administrator", "Retry", "Skip", "Cancel"];
        int answer = MessageDialog.Show(owner, operation.Title, message, buttons, Array.IndexOf(buttons, "Skip"));
        return (answer < 0 ? "" : buttons[answer]) switch
        {
            "As administrator" => ErrorChoice.AsAdministrator, "All as administrator" => ErrorChoice.AllAsAdministrator, "Retry" => ErrorChoice.Retry,
            "Skip" => ErrorChoice.Skip, "Skip all" => ErrorChoice.SkipAll, _ => ErrorChoice.Cancel,
        };
    });

    /// <summary>Not on the thread of the window, because Windows may ask for a password meanwhile.</summary>
    public Administrator? StartAdministrator(FileOperation operation, CancellationToken ct) =>
        Administrator.Start(pipe => Shell.StartAsAdministrator(Environment.ProcessPath!, $"{Administrator.Argument} {pipe}"), ct);

    public (ConflictChoice Choice, string? NewName) OnConflict(FileOperation operation, Conflict conflict) => Ask(() => ConflictDialog.Show(owner, conflict));

    // "Skip" stays the answer of Enter and of S, as in all other questions.
    public LongNameChoice OnLongName(FileOperation operation, string message, string path, string shorter) => Ask(() =>
        MessageDialog.Show(owner, operation.Title, $"{message}\n\n{path}\n\n\"Shorten\" gives it this name there:\n{shorter}", ["Skip", "Skip all", "Shorten", "Shorten all", "Cancel"]) switch
        {
            0 => LongNameChoice.Skip, 1 => LongNameChoice.SkipAll, 2 => LongNameChoice.Shorten, 3 => LongNameChoice.ShortenAll, _ => LongNameChoice.Cancel,
        });

    public ProtectedChoice OnWriteProtected(FileOperation operation, string path) => Ask(() =>
        MessageDialog.Show(owner, operation.Title, $"This file is write protected. Delete it anyway?\n\n{path}", ["Delete", "Delete all", "Skip", "Skip all", "Cancel"], 2) switch
        {
            0 => ProtectedChoice.Yes, 1 => ProtectedChoice.All, 2 => ProtectedChoice.Skip, 3 => ProtectedChoice.SkipAll, _ => ProtectedChoice.Cancel,
        });

    public bool MayChangeProtected(FileOperation operation, string archive) => Ask(() =>
        MessageDialog.Confirm(owner, operation.Title, $"This archive is write protected. Change it anyway?\n\n{archive}", "Change"));

    public string? AskPassword(FileOperation operation, string archive) => Ask(() => PasswordDialog.Show(owner, $"Password for {PathUtil.FileName(archive)}:"));

    public bool MayConnect(FileOperation operation, IReadOnlyList<string> places) => Ask(() => MessageDialog.Confirm(owner, operation.Title, QuestionToConnect(places), "Connect", careful: true));

    /// <summary>The answer counts for all of them, so all have to be there to be read. The question stands above them, where it is seen without scrolling.</summary>
    internal static string QuestionToConnect(IReadOnlyList<string> places)
    {
        const int most = 200;
        return (places.Count == 1 ? "Some of the files are on another computer. Connect to it and read them as well?"
            : $"Some of the files are in {places.Count} places on other computers. Connect to all of them and read these files as well?")
            + "\n\n" + string.Join("\n", places.Take(most)) + (places.Count > most ? $"\n… and {places.Count - most} more" : "");
    }
}
