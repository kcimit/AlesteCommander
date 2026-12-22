using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AlesteCommander.Commands;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Dialogs;

/// <summary>Draws the pages of SettingsViewModel: one kind of control for each kind of field.</summary>
public sealed class SettingsWindow : ToolWindow
{
    private readonly ContentControl _host = new();

    public SettingsWindow(MainWindow main, string page) : base(main, $"Settings – Aleste Commander {App.Version}", 1060, 780)
    {
        Model = new SettingsViewModel(main, new WindowDialogs(this), page) { ShowList = ShowList };
        ListBox pages = new ListBox { Width = 190, BorderThickness = new Thickness(0), Background = Brushes.Transparent, FontSize = 14, ItemContainerStyle = (Style)FindResource("Ac.ListItem"), ItemsSource = SettingsViewModel.PageNames }
            .Bind(Selector.SelectedItemProperty, Model, nameof(Model.SelectedPage));
        var frame = new Border { Padding = new Thickness(20, 6, 8, 0), Child = _host };
        var buttons = Ui.ButtonBar(Ui.Button("OK", Model.AcceptCommand), Ui.Button("Apply", Model.ApplyCommand), Ui.Button("Cancel", Close));
        var body = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(pages, Dock.Left);
        DockPanel.SetDock(buttons, Dock.Bottom);
        body.Children.Add(buttons);
        body.Children.Add(pages);
        body.Children.Add(frame);
        Content = body;
        Model.CloseRequested += Close;
        Model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Model.Page)) ShowPage(); };
        ShowPage();
    }

    public SettingsViewModel Model { get; }

    private void ShowPage() => _host.Content = Model.Page switch
    {
        FormPage form => Scroll(Fields(form.Fields)),
        ListPage list => List(list),
        ScriptsPage scripts => Scripts(scripts),
        _ => null,
    };

    private void ShowList(string title, ListPage page) =>
        new Window { Title = title, Owner = this, Width = 860, Height = 520, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Background, Content = List(page).Margin(14, 14, 14, 14) }.ShowDialog();

    private static ScrollViewer Scroll(UIElement content) => new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new Border { Padding = new Thickness(0, 0, 16, 0), Child = content } };

    // ---------------------------------------------------------------- fields

    private static StackPanel Fields(IReadOnlyList<SettingField> fields)
    {
        var stack = new StackPanel();
        var rows = new List<(string?, FrameworkElement)>();
        void EndForm()
        {
            if (rows.Count > 0) stack.Children.Add(Ui.Form([.. rows]));
            rows.Clear();
        }
        foreach (SettingField field in fields)
        {
            FrameworkElement control = Control(field);
            if (field.Label.Length > 0) { rows.Add((field.Label, control)); continue; }
            EndForm();
            if (field.Above > 0 || field.Below > 0) control.Margin(0, field.Above, 0, field.Below);
            stack.Children.Add(control);
        }
        EndForm();
        return stack;
    }

    private static FrameworkElement Control(SettingField field) => field switch
    {
        HeadingField heading => Ui.Text(heading.Text, 17).Margin(0, 14, 0, 4),
        NoteField note => Note(note),
        FlagField flag => Ui.Check(flag.Text, flag, nameof(flag.Value)),
        TextField { Width: > 0 } text => AlignLeft(Ui.Edit(text, nameof(text.Text), text.Width)),
        TextField text => Ui.Edit(text, nameof(text.Text)),
        ChoiceField choice => Choice(choice),
        ColorField color => Color(color),
        KeysField keys => Keys(keys),
        CommandField command => Command(command),
        ActionField action => Actions(action),
        RowField row => Ui.Row(row.Fields.Select((f, i) => Control(f).Margin(i == 0 ? 0 : 8, 0, 0, 0)).ToArray<UIElement>()),
        DependentFields dependent => Dependent(dependent),
        _ => throw new NotSupportedException(field.GetType().Name),
    };

    private static T AlignLeft<T>(T control) where T : FrameworkElement
    {
        control.HorizontalAlignment = HorizontalAlignment.Left;
        return control;
    }

    private static TextBlock Note(NoteField note)
    {
        var (size, dim) = note.Style switch { NoteStyle.Text => (13, true), NoteStyle.Plain => (13, false), NoteStyle.Result => (13.5, false), NoteStyle.Warning => (12.5, false), _ => (12.5, true) };
        TextBlock text = Ui.Text("", size, dim).Bind(TextBlock.TextProperty, note, nameof(note.Text));
        if (note.Style == NoteStyle.Warning) text.Foreground = Brushes.Tomato;
        return text;
    }

    private static ComboBox Choice(ChoiceField choice)
    {
        ComboBox box = AlignLeft(Ui.Combo(choice.Choices, choice, nameof(choice.Index)));
        box.MinWidth = 220;
        return box;
    }

    /// <summary>A color as text beside a swatch that opens a palette.</summary>
    private static StackPanel Color(ColorField color)
    {
        Border swatch = new Border { Width = 30, Height = 26, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = Brushes.Gray, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 8, 0) }
            .Bind(Border.BackgroundProperty, color, nameof(color.Color), new BrushConverter(() => Brushes.Magenta));
        TextBox text = Ui.Edit(color, nameof(color.Text), 110);
        color.PropertyChanged += (_, _) => { if (color.IsValid) text.ClearValue(ForegroundProperty); else text.Foreground = Brushes.Tomato; };
        // It stands beside the swatch, so that the window finds it when Esc is pressed.
        var popup = new Popup { PlacementTarget = swatch, StaysOpen = false, AllowsTransparency = true };
        swatch.MouseLeftButtonUp += (_, _) =>
        {
            var grid = new UniformGrid { Columns = 9 };
            foreach (string choice in ColorField.Palette)
            {
                var cell = new Border { Width = 24, Height = 24, Margin = new Thickness(2), CornerRadius = new CornerRadius(3), Background = Theme.Brush(choice, Colors.Black), BorderBrush = Brushes.DimGray, BorderThickness = new Thickness(1), Cursor = Cursors.Hand };
                cell.MouseLeftButtonUp += (_, _) => { color.Text = choice; popup.IsOpen = false; };
                grid.Children.Add(cell);
            }
            popup.Child = new Border { Background = (Brush)Application.Current.FindResource("Ac.Header"), BorderBrush = Brushes.DimGray, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(6), Child = grid };
            popup.IsOpen = true;
        };
        return Ui.Row(swatch, text, popup);
    }

    private static TextBox Keys(KeysField keys)
    {
        TextBox box = Ui.Edit(keys, nameof(keys.Text));
        box.IsReadOnly = true;
        box.PreviewKeyDown += (_, e) =>
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            // Whoever goes through the fields with the keyboard must get out of here again, and does not want to change anything.
            if (key == Key.Tab && Keyboard.Modifiers is 0 or ModifierKeys.Shift) return;
            e.Handled = true;
            if (KeyChord.From(key, Keyboard.Modifiers) is { } chord) keys.Text = chord.ToString();
        };
        return box;
    }

    private static Button Command(CommandField command) => new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Left, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 30, Command = command.ChooseCommand,
        Content = Ui.Text("", 13.5, wrap: false).Bind(TextBlock.TextProperty, command, nameof(command.Text)),
    };

    private static FrameworkElement Actions(ActionField field)
    {
        var buttons = field.Actions.Select((a, i) => Ui.Button(a.Text, a.Command).Margin(i == 0 ? 0 : 8, 0, 0, 0)).ToArray();
        return buttons.Length == 1 ? buttons[0] : Ui.Row(buttons);
    }

    private static ContentControl Dependent(DependentFields dependent)
    {
        var host = new ContentControl { Content = Fields(dependent.Fields) };
        dependent.PropertyChanged += (_, _) => host.Content = Fields(dependent.Fields);
        return host;
    }

    // ---------------------------------------------------------------- lists

    /// <param name="missing">For text that is no color, and for none at all.</param>
    private sealed class BrushConverter(Func<Brush> missing) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is string text && ColorText.Parse(text) is { } color ? new SolidColorBrush(color) : missing();
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
    }

    private static FrameworkElementFactory Text(string path, double size, bool dim, double width = double.NaN)
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding(path) { Mode = BindingMode.OneWay });
        text.SetValue(TextBlock.FontSizeProperty, size);
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        text.SetValue(WidthProperty, width);
        text.SetResourceReference(TextBlock.ForegroundProperty, dim ? "Ac.Dim" : "Ac.WindowText");
        return text;
    }

    private static DataTemplate Parts(Orientation orientation, params FrameworkElementFactory[] parts)
    {
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.OrientationProperty, orientation);
        foreach (FrameworkElementFactory part in parts) panel.AppendChild(part);
        return new DataTemplate { VisualTree = panel };
    }

    private static Grid List(ListPage page)
    {
        var style = new Style(typeof(ListBoxItem), (Style)Application.Current.FindResource("Ac.ListItem"));
        style.Setters.Add(new Setter(ForegroundProperty, new Binding(nameof(ListEntry.Color)) { Converter = new BrushConverter(() => Theme.Current.WindowText) }));
        var list = new ListBox { FontSize = 13.5, BorderThickness = new Thickness(1), ItemContainerStyle = style, ItemsSource = page.Entries };
        if (page.HasLead) list.ItemTemplate = Parts(Orientation.Horizontal, Text(nameof(ListEntry.Lead), 13.5, dim: false, width: 140), Text(nameof(ListEntry.Title), 13.5, dim: false));
        else list.DisplayMemberPath = nameof(ListEntry.Title);
        list.SetResourceReference(BackgroundProperty, "Ac.ListBack");
        list.Bind(Selector.SelectedIndexProperty, page, nameof(page.SelectedIndex));
        list.SelectionChanged += (_, _) => { if (list.SelectedItem is { } item) list.ScrollIntoView(item); };

        var editor = new ContentControl { Margin = new Thickness(18, 0, 0, 0), Content = Scroll(Fields(page.Editor)) };
        page.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(page.Editor)) editor.Content = Scroll(Fields(page.Editor)); };
        StackPanel buttons = Ui.Row(Ui.IconButton(0xE710, "Add", page.AddCommand), Ui.IconButton(0xE74D, "Remove", page.RemoveCommand), Ui.IconButton(0xE74A, "Move up", page.MoveUpCommand), Ui.IconButton(0xE74B, "Move down", page.MoveDownCommand));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(page.ListWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        left.Children.Add(buttons.Margin(0, 6, 0, 0));
        left.Children.Add(list);
        Grid.SetColumn(editor, 1);
        grid.Children.Add(left);
        grid.Children.Add(editor);
        return grid;
    }

    private DockPanel Scripts(ScriptsPage page)
    {
        var list = new ListBox { FontSize = 13.5, ItemContainerStyle = (Style)FindResource("Ac.ListItem"), ItemTemplate = Parts(Orientation.Vertical, Text(nameof(ScriptLine.Name), 14, dim: false), Text(nameof(ScriptLine.Detail), 12, dim: true)) };
        list.SetResourceReference(BackgroundProperty, "Ac.ListBack");
        list.Bind(ItemsControl.ItemsSourceProperty, page, nameof(page.Scripts)).Bind(Selector.SelectedItemProperty, page, nameof(page.Selected));
        StackPanel buttons = Ui.Row(Ui.Button("New …", page.NewCommand).Margin(0, 0, 0, 0), Ui.Button("Edit", page.EditCommand), Ui.Button("Open directory", page.OpenDirectoryCommand), Ui.Button("Reload", page.ReloadCommand));
        var body = new DockPanel();
        TextBlock help = Ui.Text("Scripts are PowerShell files. Each one is a command: bind it to a key, put it on the toolbar, or run it with Shift+F12. " +
            "Available: Get-AcPanel, Set-AcPath, Select-AcItem, Invoke-Ac cm_…, Show-AcMessage, Confirm-Ac, Read-AcInput. Output appears below the panels.", 13, dim: true).Margin(0, 0, 0, 10);
        DockPanel.SetDock(help, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        body.Children.Add(help);
        body.Children.Add(buttons.Margin(0, 10, 0, 0));
        body.Children.Add(list);
        return body;
    }
}
