using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AlesteCommander.Dialogs;

/// <param name="Hidden">Is found as well, but not shown.</param>
public sealed record PickerItem(string Title, string Detail = "", string Right = "", object? Value = null, Func<FrameworkElement>? Icon = null, string Hidden = "");

/// <summary>
/// A list that filters while you type. Serves the command palette, drives, histories, favorites and tabs,
/// which is why the program needs no menus.
/// </summary>
public sealed class PickerDialog : DialogBase
{
    private readonly IReadOnlyList<PickerItem> _items;
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, MaxHeight = 520 };
    private readonly TextBox _edit;
    private PickerItem? _result;
    private bool _closing;

    private PickerDialog(Window owner, string title, IReadOnlyList<PickerItem> items, double width, int selected) : base(owner, title, width)
    {
        _items = items;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        _list.ItemContainerStyle = (Style)FindResource("Ac.PickerItem");
        _list.ItemTemplate = null;
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(_list, true);

        _edit = new TextBox { Style = (Style)FindResource("Ac.LineEdit"), Height = 30, FontSize = 15, Padding = new Thickness(8, 0, 8, 0) };
        _edit.TextChanged += (_, _) => Filter(0);
        _edit.PreviewKeyDown += OnKey;
        var frame = new Border
        {
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Margin = new Thickness(12), Padding = new Thickness(8),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.6 },
            Child = Ui.Stack(Ui.Text(title, 12, dim: true).Margin(6, 0, 0, 6), _edit, _list.Margin(0, 8, 0, 0)),
        };
        frame.SetResourceReference(Border.BackgroundProperty, "Ac.Window");
        frame.SetResourceReference(Border.BorderBrushProperty, "Ac.Line");
        Content = frame;
        _list.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(_list, (DependencyObject)e.OriginalSource) is ListBoxItem { Content: FrameworkElement { Tag: PickerItem item } }) Accept(item);
        };
        Loaded += (_, _) => { _edit.Focus(); Filter(selected); };
        Closing += (_, _) => _closing = true;
        Deactivated += (_, _) => { if (!_closing) Close(); };
    }

    private void Accept(PickerItem? item) { _result = item; Close(); }

    private static FrameworkElement Row(PickerItem item)
    {
        var row = new DockPanel { Tag = item, LastChildFill = true };
        if (item.Icon is not null) row.Children.Add(new Border { Child = item.Icon(), Margin = new Thickness(0, 0, 8, 0) });
        if (item.Right.Length > 0)
        {
            TextBlock right = Ui.Text(item.Right, 12, dim: true, wrap: false).Margin(12, 0, 0, 0);
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);
        }
        TextBlock title = Ui.Text(item.Title, 14, wrap: false);
        if (item.Detail.Length > 0) title.Inlines.Add(new System.Windows.Documents.Run("   " + item.Detail) { FontSize = 12, Foreground = (Brush)Application.Current.FindResource("Ac.Dim") });
        row.Children.Add(title);
        return row;
    }

    /// <summary>All words must occur; matches at the start of the title come first.</summary>
    private void Filter(int selected)
    {
        string[] words = _edit.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<PickerItem> found = _items;
        if (words.Length > 0)
            found = _items.Where(i => words.All(w => (i.Title + " " + i.Detail + " " + i.Right + " " + i.Hidden).Contains(w, StringComparison.CurrentCultureIgnoreCase)))
                .OrderBy(i => i.Title.StartsWith(words[0], StringComparison.CurrentCultureIgnoreCase) ? 0 : i.Title.Contains(words[0], StringComparison.CurrentCultureIgnoreCase) ? 1 : 2);
        _list.ItemsSource = found.Take(400).Select(Row).ToList();
        _list.SelectedIndex = Math.Clamp(selected, 0, Math.Max(0, _list.Items.Count - 1));
        if (_list.SelectedItem is not null) _list.ScrollIntoView(_list.SelectedItem);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        int step = e.Key switch { Key.Down => 1, Key.Up => -1, Key.PageDown => 12, Key.PageUp => -12, _ => 0 };
        if (step != 0 && _list.Items.Count > 0)
        {
            int count = _list.Items.Count, index = _list.SelectedIndex + step;
            _list.SelectedIndex = Math.Abs(step) == 1 ? (index + count) % count : Math.Clamp(index, 0, count - 1);
            _list.ScrollIntoView(_list.SelectedItem);
        }
        else if (e.Key == Key.Enter) Accept((_list.SelectedItem as FrameworkElement)?.Tag as PickerItem);
        else return;
        e.Handled = true;
    }

    public static PickerItem? Pick(Window owner, string title, IReadOnlyList<PickerItem> items, double width = 640, int selected = 0)
    {
        var dialog = new PickerDialog(owner, title, items, width, selected);
        dialog.ShowDialog();
        return dialog._result;
    }
}
