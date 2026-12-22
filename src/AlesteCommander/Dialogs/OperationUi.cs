using System.Windows;
using System.Windows.Controls;
using System.Windows.Shell;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;

namespace AlesteCommander.Dialogs;

/// <summary>Progress line of one operation below the panels, with pause and cancel.</summary>
public sealed class OperationView : Border
{
    private readonly FileOperation _operation;
    private readonly ProgressBar _bar = new() { Height = 5, Maximum = 1, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _text = Ui.Text("", 12.5, wrap: false), _numbers = Ui.Text("", 12.5, dim: true, wrap: false);
    private readonly Button _pause;
    private readonly long _created = Environment.TickCount64;
    private long _lastBytes, _lastTime;
    private double _speed;

    public OperationView(FileOperation operation)
    {
        _operation = operation;
        this.SetResourceReference(BackgroundProperty, "Ac.Header");
        Padding = new Thickness(10, 5, 6, 6);
        Margin = new Thickness(2, 1, 2, 1);
        CornerRadius = new CornerRadius(4);
        _pause = Ui.IconButton(0xE769, "Pause", () => { _operation.TogglePause(); Update(); });
        var buttons = Ui.Row(_pause, Ui.IconButton(0xE711, "Cancel", _operation.Cancel));
        DockPanel.SetDock(buttons, Dock.Right);
        DockPanel.SetDock(_numbers, Dock.Right);
        var line = new DockPanel();
        line.Children.Add(_numbers.Margin(12, 0, 8, 0));
        line.Children.Add(_text);
        var body = new DockPanel();
        body.Children.Add(buttons);
        body.Children.Add(Ui.Stack(line, _bar));
        Child = body;
    }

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
        _bar.Value = _operation.Fraction;
        _pause.Content = Ui.Glyph(_operation.State == OperationState.Paused ? 0xE768 : 0xE769);
        string state = _operation.State switch { OperationState.Paused => " (paused)", OperationState.Queued => " (queued)", _ => "" };
        _text.Text = $"{_operation.Title}{state}:  {_operation.CurrentFile}";

        string numbers = $"{_operation.FilesDone}/{_operation.FilesTotal}";
        if (_operation.BytesTotal > 0)
        {
            numbers += $"   {SizeFormat.Format(bytes / _operation.Passes)} of {SizeFormat.Format(_operation.BytesTotal / _operation.Passes)}";
            if (_speed > 1 && _operation.State == OperationState.Running)
            {
                var left = TimeSpan.FromSeconds(Math.Min(359999, (_operation.BytesTotal - bytes) / _speed));
                numbers += $"   {SizeFormat.Format((long)_speed)}/s   {(left.TotalHours >= 1 ? left.ToString(@"h\:mm\:ss") : left.ToString(@"m\:ss"))}";
            }
        }
        _numbers.Text = numbers + $"   {_operation.Fraction * 100:0} %";
    }
}

/// <summary>What the button on the taskbar shows of all operations together.</summary>
internal static class TaskbarProgress
{
    /// <param name="finished">Operations that have ended while others went on. They count, so that the progress does not run back.</param>
    /// <param name="asking">A question waits for an answer, perhaps behind another window: red.</param>
    public static (TaskbarItemProgressState State, double Value) Of(IReadOnlyCollection<FileOperation> operations, int finished, bool asking)
    {
        if (operations.Count == 0) return (TaskbarItemProgressState.None, 0);
        double value = (finished + operations.Sum(o => o.Fraction)) / (finished + operations.Count);
        if (asking) return (TaskbarItemProgressState.Error, value);
        if (operations.Any(o => o.State == OperationState.Paused) && !operations.Any(o => o.State == OperationState.Running)) return (TaskbarItemProgressState.Paused, value);
        // As long as files are counted, nobody knows how far it is.
        return (finished == 0 && operations.All(o => o is { FilesTotal: 0, BytesTotal: 0 }) ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.Normal, value);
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

    public (ConflictChoice Choice, string? NewName) OnConflict(FileOperation operation, Conflict conflict) => Ask(() => ConflictDialog.Show(owner, conflict));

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
