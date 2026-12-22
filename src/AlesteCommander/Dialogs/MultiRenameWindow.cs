using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AlesteCommander.Core.Files;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Dialogs;

/// <summary>Ctrl+M: renames many files by masks, with a live preview and undo.</summary>
public sealed class MultiRenameWindow : ToolWindow
{
    private static readonly string[] CaseNames = ["Unchanged", "UPPER", "lower", "First letter", "Each Word"];

    public MultiRenameWindow(MainWindow main, List<FileItem> items) : base(main, "Multi-rename", 1060, 760)
    {
        Model = new MultiRenameViewModel(main, new WindowDialogs(this), items);
        TextBox name = Ui.Edit(Model, nameof(Model.NameMask));

        static FrameworkElement MaskRow(TextBox box, params (string Text, string Hint)[] placeholders)
        {
            var row = new DockPanel();
            StackPanel buttons = Ui.Row();
            foreach (var (text, hint) in placeholders)
            {
                var button = new Button { Content = text, ToolTip = hint, Padding = new Thickness(6, 3, 6, 4), Margin = new Thickness(4, 0, 0, 0), MinWidth = 0, Focusable = false };
                button.Click += (_, _) => { box.SelectedText = text; box.CaretIndex = box.SelectionStart + box.SelectionLength; box.Focus(); };
                buttons.Children.Add(button);
            }
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            row.Children.Add(box);
            return row;
        }
        Grid left = Ui.Form(
            ("Name", MaskRow(name, ("[N]", "Name"), ("[N1:3]", "Characters 1 to 3 of the name, negative numbers count from the end"), ("[C]", "Counter"), ("[P]", "Parent directory"), ("[YYYY]-[MM]-[DD]", "Date of the file"), ("[hh][nn][ss]", "Time of the file"))),
            ("Extension", MaskRow(Ui.Edit(Model, nameof(Model.ExtensionMask)), ("[E]", "Extension"))),
            ("Find", Ui.Edit(Model, nameof(Model.Find))), ("Replace", Ui.Edit(Model, nameof(Model.Replace))),
            ("", Ui.Row(Ui.Check("Regular expression", Model, nameof(Model.Regex)).Margin(0, 0, 14, 0), Ui.Check("Case sensitive", Model, nameof(Model.CaseSensitive)).Margin(0, 0, 14, 0), Ui.Check("Only first", Model, nameof(Model.OnlyFirst)))));
        ((FrameworkElement)left.Children[^1]).Margin = new Thickness(0);
        Grid right = Ui.Form(
            ("Counter", Ui.Row(Ui.Edit(Model, nameof(Model.CounterStart), 66), Ui.Text("step", wrap: false).Margin(8, 0, 8, 0), Ui.Edit(Model, nameof(Model.CounterStep), 54), Ui.Text("digits", wrap: false).Margin(8, 0, 8, 0), Ui.Edit(Model, nameof(Model.CounterWidth), 54))),
            ("Name case", Ui.Combo(CaseNames, Model, nameof(Model.NameCase))), ("Extension case", Ui.Combo(CaseNames, Model, nameof(Model.ExtensionCase))),
            ("Preset", Ui.Combo([]).BindChoices(Model, nameof(Model.Presets), nameof(Model.SelectedPreset))),
            ("", Ui.Row(Ui.Button("Save as …", Model.SavePresetCommand).Margin(0, 0, 8, 0), Ui.Button("Delete", Model.DeletePresetCommand).Margin(0, 0, 0, 0))));

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition());
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(400) });
        Grid.SetColumn(right, 1);
        top.Children.Add(left);
        top.Children.Add(right.Margin(22, 0, 0, 0));

        var bottom = new DockPanel();
        StackPanel actions = Ui.Row(Ui.Button("Edit names (F4)", Model.EditNamesCommand), Ui.Button("Reset", Model.ResetCommand), Ui.Button("Undo", Model.UndoCommand), Ui.Button("Rename (F9)", Model.RenameCommand, isDefault: true), Ui.Button("Close", Close));
        DockPanel.SetDock(actions, Dock.Right);
        bottom.Children.Add(actions);
        bottom.Children.Add(Ui.Text("", 12.5, dim: true, wrap: false).Bind(TextBlock.TextProperty, Model, nameof(Model.Status)));

        ListView list = Table(SelectionMode.Single, ("Old name", "Old", 400, false), ("New name", "New", 400, false), ("", "Note", 150, false));
        list.Bind(ItemsControl.ItemsSourceProperty, Model, nameof(Model.Lines));
        var body = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        body.Children.Add(top);
        body.Children.Add(bottom.Margin(0, 10, 0, 0));
        body.Children.Add(list.Margin(0, 10, 0, 0));
        Content = body;
        Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        Activated += (_, _) => { Model.RenewPresets(); Model.CheckAgain(); };
        Closed += (_, _) => Model.Close();
    }

    public MultiRenameViewModel Model { get; }

    protected override bool OnKey(Key key, ModifierKeys modifiers)
    {
        switch (key, modifiers)
        {
            case (Key.F9, 0): Model.RenameCommand.Execute(); return true;
            case (Key.F4, 0): Model.EditNamesCommand.Execute(); return true;
            case (Key.R, ModifierKeys.Control): Model.ResetCommand.Execute(); return true;
            default: return base.OnKey(key, modifiers);
        }
    }
}
