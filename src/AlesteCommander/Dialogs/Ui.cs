using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace AlesteCommander.Dialogs;

/// <summary>Small helpers for dialogs that are built in code.</summary>
internal static class Ui
{
    public static TextBlock Text(string text, double size = 13, bool dim = false, bool wrap = true) => new()
    {
        Text = text, FontSize = size, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)Application.Current.FindResource(dim ? "Ac.Dim" : "Ac.WindowText"),
    };

    public static TextBox Edit(string text = "", double width = double.NaN) => new()
    {
        Text = text, Width = width, FontSize = 13.5, Padding = new Thickness(6, 4, 6, 4), MinHeight = 30, VerticalContentAlignment = VerticalAlignment.Center,
    };

    public static CheckBox Check(string text, bool value = false) => new()
    {
        Content = text, IsChecked = value, MinHeight = 26, FontSize = 13.5, VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 0, 1),
    };

    public static ComboBox Combo(IEnumerable<string> items, int selected = 0, bool editable = false) => new()
    {
        ItemsSource = items.ToList(), SelectedIndex = selected, IsEditable = editable, MinHeight = 30, FontSize = 13.5, Padding = new Thickness(6, 3, 6, 3),
    };

    public static Button Button(string text, Action click, bool isDefault = false, bool isCancel = false)
    {
        var button = new Button { Content = text, IsDefault = isDefault, IsCancel = isCancel, MinWidth = 88, Padding = new Thickness(14, 5, 14, 6), Margin = new Thickness(8, 0, 0, 0) };
        if (isDefault) button.SetResourceReference(Control.BackgroundProperty, "Ac.ActivePath");
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Connects a property of a control to one of a view model. Input arrives there at once, not when the focus leaves.</summary>
    public static T Bind<T>(this T element, DependencyProperty property, object source, string path, IValueConverter? converter = null) where T : FrameworkElement
    {
        element.SetBinding(property, new Binding(path) { Source = source, Converter = converter, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        return element;
    }

    public static TextBox Edit(object source, string path, double width = double.NaN) => Edit("", width).Bind(TextBox.TextProperty, source, path);

    public static CheckBox Check(string text, object source, string path) => Check(text).Bind(ToggleButton.IsCheckedProperty, source, path);

    /// <summary>The property holds the index of the choice, as a number or as an enumeration.</summary>
    public static ComboBox Combo(IEnumerable<string> items, object source, string path) => Combo(items, -1).Bind(Selector.SelectedIndexProperty, source, path, IndexConverter.Instance);

    /// <summary>For choices that can change. They are bound first, as an index without a list would be dropped.</summary>
    public static ComboBox BindChoices(this ComboBox box, object source, string items, string index) =>
        box.Bind(ItemsControl.ItemsSourceProperty, source, items).Bind(Selector.SelectedIndexProperty, source, index, IndexConverter.Instance);

    public static Button Button(string text, ICommand command, bool isDefault = false)
    {
        Button button = Button(text, () => { }, isDefault);
        button.Command = command;
        return button;
    }

    private sealed class IndexConverter : IValueConverter
    {
        public static readonly IndexConverter Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => System.Convert.ToInt32(value);
        /// <summary>While its list is being replaced, a combo box has no choice. That is not a choice of the user.</summary>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is not int index || index < 0 ? Binding.DoNothing : targetType.IsEnum ? Enum.ToObject(targetType, index) : index;
    }

    public static StackPanel Stack(params UIElement[] children) => Fill(new StackPanel(), children);

    public static StackPanel Row(params UIElement[] children) => Fill(new StackPanel { Orientation = Orientation.Horizontal }, children);

    private static StackPanel Fill(StackPanel panel, UIElement[] children)
    {
        foreach (UIElement child in children) panel.Children.Add(child);
        return panel;
    }

    public static T Margin<T>(this T element, double left, double top, double right, double bottom) where T : FrameworkElement
    {
        element.Margin = new Thickness(left, top, right, bottom);
        return element;
    }

    /// <summary>Rows of "label: control" with aligned columns. A null label lets the control use the whole width.</summary>
    public static Grid Form(params (string? Label, FrameworkElement Control)[] rows)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var (label, control) = rows[i];
            control.Margin = new Thickness(0, 4, 0, 4);
            Grid.SetRow(control, i);
            if (label is null) Grid.SetColumnSpan(control, 2);
            else
            {
                TextBlock text = Text(label, wrap: false).Margin(0, 4, 14, 4);
                Grid.SetRow(text, i);
                Grid.SetColumn(control, 1);
                grid.Children.Add(text);
            }
            grid.Children.Add(control);
        }
        return grid;
    }

    public static DockPanel ButtonBar(params Button[] buttons)
    {
        var bar = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 14, 0, 0) };
        foreach (Button button in buttons.Reverse()) { DockPanel.SetDock(button, Dock.Right); bar.Children.Add(button); }
        return bar;
    }

    public static string Glyph(int code) => char.ConvertFromUtf32(code);

    /// <summary>Flat button with an icon from the Windows icon font.</summary>
    public static Button IconButton(int glyph, string hint, Action click, double size = 15)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.FindResource("Ac.FlatButton"), FontFamily = (FontFamily)Application.Current.FindResource("Ac.Icons"),
            FontSize = size, Content = Glyph(glyph), ToolTip = hint, Padding = new Thickness(7, 5, 7, 5),
        };
        button.Click += (_, _) => click();
        return button;
    }

    public static Button IconButton(int glyph, string hint, ICommand command)
    {
        Button button = IconButton(glyph, hint, () => { });
        button.Command = command;
        return button;
    }

    /// <summary>Connects a text box to a list of earlier entries: arrow down opens it.</summary>
    public static Grid WithHistory(TextBox edit, IReadOnlyList<string> history)
    {
        var grid = new Grid();
        grid.Children.Add(edit);
        var list = new ListBox { ItemContainerStyle = (Style)Application.Current.FindResource("Ac.ListItem"), MaxHeight = 260, MinWidth = 300, Background = (Brush)Application.Current.FindResource("Ac.Field") };
        var popup = new Popup { PlacementTarget = edit, Child = list, StaysOpen = false };
        grid.Children.Add(popup);
        void Take() { if (list.SelectedItem is string text) { edit.Text = text; edit.CaretIndex = text.Length; } popup.IsOpen = false; edit.Focus(); }
        edit.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Down || history.Count == 0) return;
            // A copy: the history goes on growing, and a list that changes without telling the control breaks every layout that follows.
            list.ItemsSource = history.ToList();
            list.Width = edit.ActualWidth;
            popup.IsOpen = true;
            list.SelectedIndex = 0;
            list.UpdateLayout();
            (list.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
            e.Handled = true;
        };
        list.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Take(); e.Handled = true; }
            else if (e.Key == Key.Escape) { popup.IsOpen = false; edit.Focus(); e.Handled = true; }
        };
        list.PreviewMouseLeftButtonUp += (_, _) => Take();
        return grid;
    }

    /// <summary>
    /// Esc first closes a list that is open, and only the next one the window. A window sees the key before its controls do, so it has to ask here.
    /// </summary>
    public static bool EscapeIsForList(Window window, KeyEventArgs e)
    {
        // Lists and menus that have the keyboard close themselves, and put the old choice back.
        for (var part = e.OriginalSource as DependencyObject; part is not null and not Window; part = LogicalTreeHelper.GetParent(part) ?? (part is Visual ? VisualTreeHelper.GetParent(part) : null))
            if (part is ContextMenu or Popup { IsOpen: true } or ComboBox { IsDropDownOpen: true } or DatePicker { IsDropDownOpen: true }) return true;
        if (OpenPopup(window) is not { } popup) return false;
        if (popup.TemplatedParent is ComboBox box) box.IsDropDownOpen = false;
        else if (popup.TemplatedParent is DatePicker date) date.IsDropDownOpen = false;
        else popup.IsOpen = false;
        return e.Handled = true;
    }

    private static Popup? OpenPopup(DependencyObject root)
    {
        if (root is Popup { IsOpen: true } open) return open;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (OpenPopup(VisualTreeHelper.GetChild(root, i)) is { } popup) return popup;
        return null;
    }
}

/// <summary>Common frame of all dialogs: dark, centered on the main window, Escape closes.</summary>
public abstract class DialogBase : Window
{
    protected DialogBase(Window? owner, string title, double width)
    {
        if (owner is { IsLoaded: true }) Owner = owner;
        Title = title;
        Width = width;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        this.SetResourceReference(BackgroundProperty, "Ac.Window");
        this.SetResourceReference(ForegroundProperty, "Ac.WindowText");
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !e.Handled && CloseOnEscape && !Ui.EscapeIsForList(this, e)) { e.Handled = true; Close(); } };
    }

    protected virtual bool CloseOnEscape => true;

    protected void SetBody(UIElement body) => Content = new Border { Padding = new Thickness(18, 14, 18, 16), Child = body };
}
