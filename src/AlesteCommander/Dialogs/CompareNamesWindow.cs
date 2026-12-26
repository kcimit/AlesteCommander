using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Dialogs;

/// <summary>Shows which files of the other panel have a counterpart among the marked ones. The caller marks the result.</summary>
public sealed class CompareNamesWindow : ToolWindow
{
    private sealed record Line(string Name, Brush Color, FontWeight Weight);

    private static readonly (MatchMode Mode, string Text, string Hint)[] Modes =
    [
        (MatchMode.Loose, "Loose", "The name without extensions, or its part before the last _ or -, occurs in the name of a marked file"),
        (MatchMode.Exact, "Exact", "The same name"),
        (MatchMode.ExactBase, "Exact except extension", "The same name, whatever stands behind the last dot: IMG_1.jpg and IMG_1.cr3"),
        (MatchMode.Size, "By size", "The same size, whatever the name"),
        (MatchMode.Content, "By content", "The same content, whatever the name"),
    ];

    private static MatchMode _mode = MatchMode.Exact; // the last choice, for the next time

    private readonly IReadOnlyList<FileItem> _sources, _candidates;
    private readonly ListBox _result = List();
    private readonly CheckBox _invert = Ui.Check("Invert selection");
    private readonly TextBlock _status = Ui.Text("", 12.5, dim: true, wrap: false);
    private readonly Button _mark;
    private List<FileItem> _matches = [];
    private CancellationTokenSource? _cancel;

    /// <summary>Paths to mark, or null when the window was cancelled.</summary>
    public HashSet<string>? Result { get; private set; }

    public CompareNamesWindow(MainWindow main, IReadOnlyList<FileItem> sources, IReadOnlyList<FileItem> candidates) : base(main, "Compare names", 900, 640)
    {
        (_sources, _candidates) = (sources, candidates);
        _mark = Ui.Button("Mark", () => { Result = Chosen().Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase); Close(); }, isDefault: true);
        _invert.Click += (_, _) => ShowResult();

        var options = new WrapPanel();
        // Archives can be compared by name and size only.
        bool canRead = sources.Concat(candidates).All(i => i.InnerPath is null);
        if (!canRead && _mode == MatchMode.Content) _mode = MatchMode.Exact;
        foreach (var (mode, text, hint) in Modes)
        {
            var choice = new RadioButton
            {
                Content = text, ToolTip = hint, IsChecked = mode == _mode, IsEnabled = canRead || mode != MatchMode.Content, FontSize = 13.5, MinHeight = 26, MinWidth = 0,
                VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 0, 1),
            };
            choice.Checked += (_, _) => { _mode = mode; _ = CompareAsync(); };
            options.Children.Add(choice.Margin(0, 0, 22, 0));
        }
        options.Children.Add(_invert);

        ListBox marked = List();
        marked.ItemsSource = sources.Select(i => Row(i, false)).ToList();
        var lists = new Grid();
        lists.ColumnDefinitions.Add(new ColumnDefinition());
        lists.ColumnDefinitions.Add(new ColumnDefinition());
        lists.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        lists.RowDefinitions.Add(new RowDefinition());
        void Place(FrameworkElement element, int row, int column) { Grid.SetRow(element, row); Grid.SetColumn(element, column); lists.Children.Add(element); }
        Place(Ui.Text($"Marked here ({sources.Count})", wrap: false).Margin(2, 0, 0, 4), 0, 0);
        Place(Ui.Text($"Other panel ({candidates.Count})", wrap: false).Margin(6, 0, 0, 4), 0, 1);
        Place(marked.Margin(0, 0, 4, 0), 1, 0);
        Place(_result.Margin(4, 0, 0, 0), 1, 1);

        var bottom = new DockPanel();
        StackPanel buttons = Ui.Row(_mark, Ui.Button("Cancel", Close));
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons);
        bottom.Children.Add(_status);
        var body = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(options, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        body.Children.Add(options);
        body.Children.Add(bottom.Margin(0, 10, 0, 0));
        body.Children.Add(lists.Margin(0, 10, 0, 0));
        Content = body;
        Loaded += (_, _) => { _mark.Focus(); _ = CompareAsync(); };
        Closed += (_, _) => _cancel?.Cancel();
    }

    private static ListBox List()
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding(nameof(Line.Name)) { Mode = BindingMode.OneWay });
        text.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Line.Color)) { Mode = BindingMode.OneWay });
        text.SetBinding(TextBlock.FontWeightProperty, new Binding(nameof(Line.Weight)) { Mode = BindingMode.OneWay });
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        var list = new ListBox
        {
            FontSize = 13, BorderThickness = new Thickness(1), ItemTemplate = new DataTemplate { VisualTree = text },
            ItemContainerStyle = (Style)Application.Current.FindResource("Ac.PickerItem"),
        };
        list.SetResourceReference(BackgroundProperty, "Ac.ListBack");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        return list;
    }

    private Line Row(FileItem item, bool isMatch) => new(item.IsDirectory ? $"[{item.Name}]" : item.Name,
        isMatch ? Theme.Brush(Main.Settings.Colors.Mark, Colors.Red) : (Brush)FindResource("Ac.WindowText"), isMatch ? FontWeights.SemiBold : FontWeights.Normal);

    private async Task CompareAsync()
    {
        _cancel?.Cancel();
        CancellationToken token = (_cancel = new CancellationTokenSource()).Token;
        MatchMode mode = _mode;
        _mark.IsEnabled = false;
        _status.Text = "Comparing …";
        try { _matches = await Task.Run(() => FileMatcher.Find(_sources, _candidates, mode, token), token); }
        catch (OperationCanceledException) { return; }
        if (!token.IsCancellationRequested) ShowResult();
    }

    private IEnumerable<FileItem> Chosen() => _invert.IsChecked == true ? _candidates.Except(_matches) : _matches;

    private void ShowResult()
    {
        var chosen = Chosen().ToHashSet();
        var lines = _candidates.Select(i => Row(i, chosen.Contains(i))).ToList();
        _result.ItemsSource = lines;
        int first = _candidates.TakeWhile(i => !chosen.Contains(i)).Count();
        if (first < lines.Count) _result.ScrollIntoView(lines[first]);
        _status.Text = $"{chosen.Count} of {_candidates.Count} in the other panel";
        _mark.IsEnabled = chosen.Count > 0;
    }
}
