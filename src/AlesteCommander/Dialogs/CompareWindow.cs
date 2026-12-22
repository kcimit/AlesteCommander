using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AlesteCommander.Controls;
using AlesteCommander.Core.Files;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Dialogs;

/// <summary>Shows two files side by side and takes over differences from one to the other.</summary>
public sealed class CompareWindow : ToolWindow
{
    private readonly CompareView _view;

    public CompareWindow(MainWindow main, string left, string right) : base(main, $"{PathUtil.FileName(left)} – {PathUtil.FileName(right)} – Compare", main.ActualWidth * 0.92, main.ActualHeight * 0.92)
    {
        Model = new CompareViewModel(main, new WindowDialogs(this), left, right);
        var bar = new ScrollBar { Style = (Style)FindResource("Ac.ScrollBar") };
        _view = new CompareView(Model, bar);

        var tools = new WrapPanel { Margin = new Thickness(6, 4, 6, 2) };
        foreach (FrameworkElement element in new FrameworkElement[]
                 {
                     Ui.IconButton(0xE74A, "Previous difference (Alt+Up)", Model.PreviousCommand), Ui.IconButton(0xE74B, "Next difference (Alt+Down)", Model.NextCommand),
                     Ui.IconButton(0xE72B, "Copy this difference to the left (Alt+Left)", Model.CopyLeftCommand), Ui.IconButton(0xE72A, "Copy this difference to the right (Alt+Right)", Model.CopyRightCommand),
                     Ui.IconButton(0xE7A7, "Undo (Ctrl+Z)", Model.UndoCommand), Ui.IconButton(0xE74E, "Save (Ctrl+S)", Model.SaveCommand),
                     Ui.IconButton(0xE72C, "Read both files again (Ctrl+R)", Model.ReloadCommand), Ui.IconButton(0xE721, "Find (F7)", Model.FindCommand),
                     Ui.Check("Ignore case", Model, nameof(Model.IgnoreCase)).Bind(IsEnabledProperty, Model, nameof(Model.IsText)).Margin(14, 0, 14, 0),
                     Ui.Check("Ignore blanks", Model, nameof(Model.IgnoreSpace)).Bind(IsEnabledProperty, Model, nameof(Model.IsText)),
                 })
            tools.Children.Add(element);

        var titles = new Grid { Margin = new Thickness(8, 0, 34, 4) };
        titles.ColumnDefinitions.Add(new ColumnDefinition());
        titles.ColumnDefinitions.Add(new ColumnDefinition());
        TextBlock rightTitle = Title(nameof(Model.RightTitle));
        Grid.SetColumn(rightTitle, 1);
        titles.Children.Add(Title(nameof(Model.LeftTitle)).Margin(0, 0, 8, 0));
        titles.Children.Add(rightTitle.Margin(6, 0, 0, 0));

        var body = new DockPanel();
        TextBlock status = Ui.Text("", 12.5, wrap: false).Bind(TextBlock.TextProperty, Model, nameof(Model.Status)).Margin(8, 4, 8, 5);
        DockPanel.SetDock(tools, Dock.Top);
        DockPanel.SetDock(titles, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        DockPanel.SetDock(bar, Dock.Right);
        foreach (UIElement part in new UIElement[] { tools, titles, status, bar, _view }) body.Children.Add(part);
        Content = body;

        Loaded += async (_, _) => { _view.Focus(); await Model.LoadAsync(); };
        Closing += (_, e) => e.Cancel = !Model.CanClose();
        Closed += (_, _) => Model.Close();

        TextBlock Title(string path) => Ui.Text("", 13, wrap: false).Bind(TextBlock.TextProperty, Model, path);
    }

    public CompareViewModel Model { get; }

    /// <summary>Same keys as in Double Commander.</summary>
    protected override bool OnKey(Key key, ModifierKeys modifiers)
    {
        RelayCommand? command = (key, modifiers) switch
        {
            (Key.Up, ModifierKeys.Alt) => Model.PreviousCommand,
            (Key.Down, ModifierKeys.Alt) => Model.NextCommand,
            (Key.Home, ModifierKeys.Alt) => Model.FirstCommand,
            (Key.End, ModifierKeys.Alt) => Model.LastCommand,
            (Key.Left, ModifierKeys.Alt) => Model.CopyLeftCommand,
            (Key.Right, ModifierKeys.Alt) => Model.CopyRightCommand,
            (Key.Z, ModifierKeys.Control) => Model.UndoCommand,
            (Key.S, ModifierKeys.Control) => Model.SaveCommand,
            (Key.R, ModifierKeys.Control) => Model.ReloadCommand,
            (Key.F, ModifierKeys.Control) or (Key.F7, 0) => Model.FindCommand,
            (Key.F3, 0) => Model.FindNextCommand,
            _ => null,
        };
        if (command is not null) { command.Execute(); return true; }
        if (key == Key.Escape && Model.IsSearching) { Model.StopSearch(); return true; }
        if (key == Key.X && modifiers == ModifierKeys.Alt) { Close(); return true; }
        return base.OnKey(key, modifiers);
    }
}
