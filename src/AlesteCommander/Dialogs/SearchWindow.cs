using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AlesteCommander.Core.Search;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Dialogs;

/// <summary>Alt+F7: finds files by name, contents, date and size. Results appear while the search is running.</summary>
public sealed class SearchWindow : ToolWindow
{
    private readonly TextBox _mask;
    private readonly ListView _list;

    public SearchWindow(MainWindow main, string path) : base(main, "Find files", 1100, 780)
    {
        Model = new SearchViewModel(main, new WindowDialogs(this), path);
        _mask = Ui.Edit(Model, nameof(Model.Mask));
        _list = Table(SelectionMode.Extended, ("Name", "Name", 330, false), ("Directory", "Directory", 440, false), ("Size", "Size", 90, true), ("Date", "Date", 160, true));
        _list.ItemsSource = Model.Hits;
        _list.Bind(Selector.SelectedItemProperty, Model, nameof(Model.Selected));

        static WrapPanel Line(params FrameworkElement[] elements)
        {
            var line = new WrapPanel();
            foreach (FrameworkElement element in elements) line.Children.Add(element.Margin(0, 0, 14, 0));
            return line;
        }
        DatePicker Date(string property) => new DatePicker { Width = 150 }.Bind(DatePicker.SelectedDateProperty, Model, property);
        Grid form = Ui.Form(
            ("Search in", Ui.Edit(Model, nameof(Model.Path))), ("File mask", Ui.WithHistory(_mask, main.Session.MaskHistory)),
            ("", Line(Ui.Check("Part of the name", Model, nameof(Model.PartialNames)), Ui.Check("Regular expression", Model, nameof(Model.NameIsRegex)), Ui.Check("Also directories", Model, nameof(Model.FindDirectories)),
                Ui.Combo(["All subdirectories", "Only this directory", "1 level", "2 levels", "3 levels"], Model, nameof(Model.Depth)))),
            ("Containing text", Ui.WithHistory(Ui.Edit(Model, nameof(Model.Text)), main.Session.SearchTextHistory)),
            ("", Line(Ui.Check("Case sensitive", Model, nameof(Model.CaseSensitive)), Ui.Check("Regular expression", Model, nameof(Model.TextIsRegex)), Ui.Check("Not containing", Model, nameof(Model.NotContaining)))),
            ("Exclude files", Ui.Edit(Model, nameof(Model.ExcludeFiles))), ("Exclude directories", Ui.Edit(Model, nameof(Model.ExcludeDirectories))),
            ("Not older than", Line(Ui.Edit(Model, nameof(Model.Age), 70), Ui.Combo(Enum.GetNames<AgeUnit>(), Model, nameof(Model.AgeUnit)), Ui.Text("or from", wrap: false), Date(nameof(Model.DateFrom)), Ui.Text("to", wrap: false), Date(nameof(Model.DateTo)))),
            ("Size from", Line(Ui.Edit(Model, nameof(Model.SizeFrom), 90), Ui.Text("to", wrap: false), Ui.Edit(Model, nameof(Model.SizeTo), 90), Ui.Combo(["Bytes", "KB", "MB", "GB"], Model, nameof(Model.SizeUnit)))),
            ("Template", Line(Ui.Combo([]).BindChoices(Model, nameof(Model.Templates), nameof(Model.SelectedTemplate)), Ui.Button("Save as …", Model.SaveTemplateCommand), Ui.Button("Delete", Model.DeleteTemplateCommand))));
        var buttons = new StackPanel { Margin = new Thickness(14, 4, 0, 0), Width = 150 };
        foreach (Button button in new[]
                 {
                     Ui.Button("", Model.StartCommand, isDefault: true).Bind(ContentControl.ContentProperty, Model, nameof(Model.StartText)), Ui.Button("Go to file", Model.GoToCommand), Ui.Button("View (F3)", Model.ViewCommand),
                     Ui.Button("Edit (F4)", Model.EditCommand), Ui.Button("Show in panel", Model.ShowInPanelCommand), Ui.Button("Close", Close),
                 })
            buttons.Children.Add(button.Margin(0, 0, 0, 6));
        DockPanel.SetDock(buttons, Dock.Right);
        var top = new DockPanel();
        top.Children.Add(buttons);
        top.Children.Add(form);

        TextBlock status = Ui.Text("", 12.5, dim: true, wrap: false).Bind(TextBlock.TextProperty, Model, nameof(Model.Status));
        var body = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        body.Children.Add(top);
        body.Children.Add(status.Margin(2, 8, 0, 0));
        body.Children.Add(_list.Margin(0, 10, 0, 0));
        Content = body;

        _list.MouseDoubleClick += (_, e) => { if (ItemsControl.ContainerFromElement(_list, (DependencyObject)e.OriginalSource) is ListViewItem) Model.GoToCommand.Execute(); };
        Model.CloseRequested += Close;
        Model.Found += () => { if (IsActive && !_mask.IsKeyboardFocusWithin) { _list.Focus(); _list.SelectedIndex = 0; } };
        Loaded += (_, _) => FocusMask();
        Activated += (_, _) => Model.RenewTemplates();
        Closed += (_, _) => Model.Stop();
    }

    public SearchViewModel Model { get; }

    private void FocusMask()
    {
        _mask.Focus();
        _mask.SelectAll();
    }

    protected override bool OnKey(Key key, ModifierKeys modifiers)
    {
        switch (key, modifiers)
        {
            case (Key.Escape, 0) when Model.IsRunning: Model.Stop(); return true;
            case (Key.F9, 0): Model.StartCommand.Execute(); return true;
            case (Key.F3, 0): Model.ViewCommand.Execute(); return true;
            case (Key.F4, 0): Model.EditCommand.Execute(); return true;
            case (Key.F7, 0): FocusMask(); return true;
            case (Key.Enter, 0) when _list.IsKeyboardFocusWithin: Model.GoToCommand.Execute(); return true;
            default: return base.OnKey(key, modifiers);
        }
    }
}
