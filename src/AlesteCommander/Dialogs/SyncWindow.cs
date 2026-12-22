using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Dialogs;

/// <summary>Compares two directories and copies or deletes what differs.</summary>
public sealed class SyncWindow : ToolWindow
{
    private readonly ListView _list = Table(SelectionMode.Extended, ("Name", "Name", 400, false), ("Size", "LeftSize", 80, true), ("Date", "LeftDate", 150, true), ("", "Arrow", 70, false), ("Date", "RightDate", 150, true), ("Size", "RightSize", 80, true));

    public SyncWindow(MainWindow main, string left, string right) : base(main, "Synchronize directories", 1080, 740)
    {
        Model = new SyncViewModel(main, new WindowDialogs(this), left, right);
        _list.Bind(ItemsControl.ItemsSourceProperty, Model, nameof(Model.Lines)).Bind(Selector.SelectedItemProperty, Model, nameof(Model.Selected));

        var paths = new Grid();
        paths.ColumnDefinitions.Add(new ColumnDefinition());
        paths.ColumnDefinitions.Add(new ColumnDefinition());
        TextBox rightPath = Ui.Edit(Model, nameof(Model.Right));
        Grid.SetColumn(rightPath, 1);
        paths.Children.Add(Ui.Edit(Model, nameof(Model.Left)).Margin(0, 0, 4, 0));
        paths.Children.Add(rightPath.Margin(4, 0, 0, 0));
        var options = new WrapPanel();
        foreach (FrameworkElement element in new FrameworkElement[]
                 {
                     Ui.Button("", Model.CompareCommand, isDefault: true).Bind(ContentControl.ContentProperty, Model, nameof(Model.CompareText)), Ui.Text("Mask", wrap: false), Ui.Edit(Model, nameof(Model.Mask), 160),
                     Ui.Check("Subdirectories", Model, nameof(Model.Subdirectories)), Ui.Check("By content", Model, nameof(Model.ByContent)), Ui.Check("Ignore date", Model, nameof(Model.IgnoreDate)),
                     Ui.Check("Mirror left to right (deletes)", Model, nameof(Model.Mirror)), Ui.Check("Show equal", Model, nameof(Model.ShowEqual)), Ui.Check("Show singles", Model, nameof(Model.ShowSingles)),
                 })
            options.Children.Add(element.Margin(0, 4, 14, 4));

        var bottom = new DockPanel();
        StackPanel actions = Ui.Row(Ui.Button("Synchronize …", Model.SynchronizeCommand), Ui.Button("Close", Close));
        DockPanel.SetDock(actions, Dock.Right);
        bottom.Children.Add(actions);
        bottom.Children.Add(Ui.Text("", 12.5, dim: true, wrap: false).Bind(TextBlock.TextProperty, Model, nameof(Model.Status)));
        var body = new DockPanel { Margin = new Thickness(14) };
        FrameworkElement top = Ui.Stack(paths, options.Margin(0, 8, 0, 0));
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        body.Children.Add(top);
        body.Children.Add(bottom.Margin(0, 10, 0, 0));
        body.Children.Add(_list.Margin(0, 8, 0, 0));
        Content = body;
        Closed += (_, _) => Model.Close();
    }

    public SyncViewModel Model { get; }

    /// <summary>Same keys as in Double Commander: Ctrl+L/R choose a direction, M none, D the default, W the reverse.</summary>
    protected override bool OnKey(Key key, ModifierKeys modifiers)
    {
        if (modifiers == ModifierKeys.Control && Keyboard.FocusedElement is not TextBox)
        {
            SyncChoice? choice = key switch { Key.M => SyncChoice.None, Key.D => SyncChoice.Default, Key.L => SyncChoice.ToTheRight, Key.R => SyncChoice.ToTheLeft, Key.W => SyncChoice.Reverse, _ => null };
            if (choice is not null)
            {
                Model.Choose(choice.Value, _list.SelectedItems.Cast<SyncLine>().ToList());
                return true;
            }
        }
        if (key == Key.F3 && Model.Selected is not null) { Model.ViewCommand.Execute(); return true; }
        if (key == Key.Escape && Model.IsComparing) { Model.Stop(); return true; }
        return base.OnKey(key, modifiers);
    }
}
