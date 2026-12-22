using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Dialogs;

/// <summary>Asks for the kind of checksums and where to save them.</summary>
public sealed class ChecksumDialog : DialogBase
{
    /// <param name="List">The file for all of them, or null for one next to each file.</param>
    public sealed record Result(ChecksumKind Kind, string? List);

    private Result? _result;

    private ChecksumDialog(Window owner, string subject, string name, ChecksumKind kind) : base(owner, "Calculate checksums", 680)
    {
        ChecksumKind[] kinds = [.. Checksums.All];
        TextBox edit = Ui.Edit(name + Checksums.Extension(kind));
        ComboBox choice = Ui.Combo(kinds.Select(Checksums.Title), Math.Max(0, Array.IndexOf(kinds, kind)));
        CheckBox separate = Ui.Check("One file next to each, such as photo.jpg" + Checksums.Extension(kind));
        choice.SelectionChanged += (_, _) =>
        {
            string extension = Checksums.Extension(kinds[choice.SelectedIndex]);
            string stem = kinds.Select(Checksums.Extension).Where(e => edit.Text.EndsWith(e, StringComparison.OrdinalIgnoreCase)).Select(e => edit.Text[..^e.Length]).FirstOrDefault() ?? edit.Text;
            edit.Text = stem + extension;
            separate.Content = "One file next to each, such as photo.jpg" + extension;
        };
        separate.Click += (_, _) => edit.IsEnabled = separate.IsChecked != true;
        SetBody(Ui.Stack(Ui.Text($"Calculate the checksums of {subject} and save them as:", 14).Margin(0, 0, 0, 8), edit,
            Ui.Form(("Kind", choice), (null, separate)).Margin(0, 8, 0, 0),
            Ui.ButtonBar(Ui.Button("Calculate", () =>
            {
                if (separate.IsChecked != true && edit.Text.Trim().Length == 0) return;
                _result = new Result(kinds[choice.SelectedIndex], separate.IsChecked == true ? null : edit.Text.Trim());
                Close();
            }, isDefault: true), Ui.Button("Cancel", Close))));
        Loaded += (_, _) => { edit.Focus(); int start = edit.Text.LastIndexOf('\\') + 1; edit.Select(start, Math.Max(0, edit.Text.Length - start - Checksums.Extension(kind).Length)); };
    }

    public static Result? Show(Window owner, string subject, string name, ChecksumKind kind)
    {
        var dialog = new ChecksumDialog(owner, subject, name, kind);
        dialog.ShowDialog();
        return dialog._result;
    }
}

/// <summary>Which files still have the checksums they should have. The others come first.</summary>
public sealed class ChecksumWindow : ToolWindow
{
    private sealed record Line(string State, string Name, string Details, ChecksumResult Result);

    private readonly ListView _table = Table(SelectionMode.Single, ("Result", nameof(Line.State), 110, false), ("File", nameof(Line.Name), 430, false), ("Details", nameof(Line.Details), 330, false));

    public ChecksumWindow(MainWindow main, IReadOnlyList<ChecksumResult> results, int notUnderstood) : base(main, "Checksums", 940, 620)
    {
        _table.ItemsSource = results.OrderBy(r => r.State).Select(r => new Line(Word(r.State), r.Entry.Name, r.Details.Length > 0 ? r.Details : Checksums.Title(r.Entry.Kind), r)).ToList();
        if (results.Count > 0) _table.SelectedIndex = 0;
        _table.MouseDoubleClick += (_, e) => { if (ItemsControl.ContainerFromElement(_table, (DependencyObject)e.OriginalSource) is ListViewItem) GoTo(); };

        bool good = results.All(r => r.State == ChecksumState.Same);
        TextBlock headline = Ui.Text(Summary(results), 15);
        headline.FontWeight = FontWeights.SemiBold;
        headline.Foreground = good ? Brushes.LightGreen : Theme.Brush(main.Settings.Colors.Mark, Colors.Red);
        StackPanel top = Ui.Stack(headline);
        if (notUnderstood > 0) top.Children.Add(Ui.Text(notUnderstood == 1 ? "1 line is no checksum and was left out." : $"{notUnderstood} lines are no checksums and were left out.", dim: true).Margin(0, 4, 0, 0));
        Button go = Ui.Button("Go to file", GoTo), close = Ui.Button("Close", Close, isDefault: true);
        go.IsEnabled = results.Count > 0;
        DockPanel buttons = Ui.ButtonBar(go, close);
        var body = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        body.Children.Add(top);
        body.Children.Add(buttons);
        body.Children.Add(_table.Margin(0, 10, 0, 0));
        Content = body;
        Loaded += (_, _) => close.Focus();
    }

    private static string Word(ChecksumState state) => state switch
    {
        ChecksumState.Different => "Changed", ChecksumState.Missing => "Missing", ChecksumState.Unreadable => "Not readable", ChecksumState.NotChecked => "Not checked", _ => "OK",
    };

    internal static string Summary(IReadOnlyList<ChecksumResult> results)
    {
        int same = results.Count(r => r.State == ChecksumState.Same);
        if (same == results.Count) return results.Count == 1 ? "The checksum is right: the file is unchanged." : $"All {results.Count} files are unchanged.";
        var parts = results.Where(r => r.State != ChecksumState.Same).GroupBy(r => r.State).OrderBy(g => g.Key).Select(g => $"{g.Count()} {Word(g.Key).ToLowerInvariant()}");
        return $"{string.Join(", ", parts)}, {same} of {results.Count} unchanged";
    }

    private void GoTo()
    {
        if (_table.SelectedItem is not Line { Result.Entry.Path: var path } || Path.GetDirectoryName(path) is not { } directory) return;
        _ = ((IAppHost)Main).GoToAsync(directory, PathUtil.FileName(path));
        Main.Activate();
    }
}
