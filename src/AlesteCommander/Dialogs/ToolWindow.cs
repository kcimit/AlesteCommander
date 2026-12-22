using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using AlesteCommander.Commands;

namespace AlesteCommander.Dialogs;

/// <summary>Base of the resizable tool windows: search, multi-rename, synchronize, help and settings.</summary>
public abstract class ToolWindow : Window
{
    protected ToolWindow(MainWindow main, string title, double width, double height)
    {
        Main = main;
        Title = title;
        Width = Math.Min(width, SystemParameters.WorkArea.Width * 0.95);
        Height = Math.Min(height, SystemParameters.WorkArea.Height * 0.95);
        MinWidth = 560;
        MinHeight = 360;
        Owner = main;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        this.SetResourceReference(BackgroundProperty, "Ac.Window");
        this.SetResourceReference(ForegroundProperty, "Ac.WindowText");
        PreviewKeyDown += (_, e) =>
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape && Ui.EscapeIsForList(this, e)) return;
            if (OnKey(key, Keyboard.Modifiers)) e.Handled = true;
        };
        Closed += (_, _) => main.Activate();
    }

    protected MainWindow Main { get; }

    /// <summary>Return true when the key was used.</summary>
    protected virtual bool OnKey(Key key, ModifierKeys modifiers)
    {
        if (key != Key.Escape || modifiers != 0) return false;
        Close();
        return true;
    }

    protected static ListView Table(SelectionMode mode, params (string Title, string Path, double Width, bool Right)[] columns)
    {
        var view = new GridView();
        foreach (var (title, path, width, right) in columns)
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding(path) { Mode = BindingMode.OneWay });
            text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            if (right) text.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
            view.Columns.Add(new GridViewColumn { Header = title, Width = width, CellTemplate = new DataTemplate { VisualTree = text } });
        }
        var list = new ListView
        {
            View = view, SelectionMode = mode, FontSize = 13, BorderThickness = new Thickness(1),
            ItemContainerStyle = (Style)Application.Current.FindResource("Ac.DenseItem"),
        };
        list.SetResourceReference(Control.BackgroundProperty, "Ac.ListBack");
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        return list;
    }
}

/// <summary>F1: all keys, read from the current settings so that the list is always right.</summary>
public sealed class HelpWindow : ToolWindow
{
    private sealed record Line(string Keys, string Action, string Category);

    public HelpWindow(MainWindow main) : base(main, "Keyboard", 860, 800)
    {
        var lines = new List<Line>
        {
            new("Tab", "Switch to the other panel", "Panel"), new("Enter", "Open; with text in the command line: run it", "Panel"),
            new("Shift+Enter", "Run the command line in a terminal that stays open", "Panel"),
            new("BkSp", "Parent directory", "Panel"), new("Left / Right", "Parent directory / enter directory", "Panel"),
            new("Ins", "Mark and move down", "Panel"), new("Space", "Mark, and calculate the size of a directory", "Panel"),
            new("Shift+Up / Down / PgUp / PgDn / Home / End", "Mark while moving", "Panel"), new("Letters", "Quick search", "Panel"), new("Esc", "Cancel loading, clear filter and command line", "Panel"),
            new("Up / Down", "Earlier and later commands; Down behind the last one leaves the command line", "Command line"),
        };
        lines.AddRange(main.Settings.Hotkeys.Where(h => main.Commands.Find(h.Command) is not null).Select(h =>
        {
            Command command = main.Commands.Find(h.Command)!;
            return new Line(h.Keys, command.Title + (h.Parameter.Contains("reverse") ? " permanently" : h.Parameter.Length > 0 ? $" ({h.Parameter.Replace("index=", "")})" : ""), command.Category);
        }));
        lines.AddRange(
        [
            new("F1", "The keys for what the viewer shows", "Viewer"), .. ViewerKey.All.Select(k => new Line(k.Keys, k.Action, "Viewer")),
            new("F2", "Save", "Editor"), new("F7, F3, Shift+F3", "Find and replace, next, previous", "Editor"), new("Ctrl+G", "Go to line", "Editor"),
        ]);
        ListView table = Table(SelectionMode.Single, ("Keys", "Keys", 290, false), ("Action", "Action", 390, false), ("Area", "Category", 120, false));
        table.ItemsSource = lines;
        TextBox filter = Ui.Edit();
        filter.TextChanged += (_, _) => table.ItemsSource = lines.Where(l => $"{l.Keys} {l.Action} {l.Category}".Contains(filter.Text, StringComparison.CurrentCultureIgnoreCase)).ToList();
        var body = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(filter, Dock.Top);
        body.Children.Add(filter.Margin(0, 0, 0, 8));
        body.Children.Add(table);
        Content = body;
        Loaded += (_, _) => filter.Focus();
    }
}
