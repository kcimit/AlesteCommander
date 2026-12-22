using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AlesteCommander.Controls;
using AlesteCommander.Core.Search;
using AlesteCommander.Dialogs;
using AlesteCommander.Panels;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Tests;

/// <summary>Keys, clicks and the wheel in the tool windows and in the lists.</summary>
[Collection("ui")]
public sealed class ToolWindowTests(UiThread ui)
{
    private static T Show<T>(T window) where T : Window
    {
        (window.WindowStartupLocation, window.Left, window.Top, window.ShowActivated) = (WindowStartupLocation.Manual, -20000, 0, false);
        window.Show();
        window.UpdateLayout();
        return window;
    }

    [Fact]
    public Task Only_a_double_click_on_a_row_goes_to_the_file() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { for (int i = 0; i < 200; i++) temp.File($@"left\{i:000}.txt"); });
        SearchWindow search = Show(new SearchWindow(test.Main, test.Temp["left"]));
        await search.Model.SearchAsync();
        search.UpdateLayout();
        ListView list = Ui.All<ListView>(search).Single();
        void DoubleClick(object where) => list.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent, Source = where });
        DoubleClick(Ui.All<ScrollBar>(list).First(b => b.Orientation == Orientation.Vertical));
        DoubleClick(Ui.All<GridViewColumnHeader>(list).First());
        await Ui.Post(() => { });
        Assert.True(search.IsVisible);
        DoubleClick(Ui.All<TextBlock>(Ui.All<ListViewItem>(list).First()).First());
        await Ui.Until(() => !search.IsVisible, "the way to the file");
    });

    [Fact]
    public Task Esc_closes_an_open_list_before_the_window() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        test.Main.Session.MaskHistory.AddRange(["*.jpg", "*.png"]);
        SearchWindow search = Show(new SearchWindow(test.Main, test.Temp["left"]));

        ComboBox box = Ui.All<ComboBox>(search).First();
        box.IsDropDownOpen = true;
        Ui.Key(search, Key.Escape); // not even when the keyboard is somewhere else
        Assert.Equal((true, false), (search.IsVisible, box.IsDropDownOpen));
        box.IsDropDownOpen = true;
        Ui.Key(box, Key.Escape);
        Assert.Equal((true, true), (search.IsVisible, box.IsDropDownOpen)); // the box does it itself, with the key after this one
        box.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(box)!, 0, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent });
        Assert.False(box.IsDropDownOpen);

        DatePicker date = Ui.All<DatePicker>(search).First();
        date.IsDropDownOpen = true;
        Ui.Key(search, Key.Escape);
        Assert.Equal((true, false), (search.IsVisible, date.IsDropDownOpen));

        TextBox mask = Ui.All<TextBox>(search).Single(t => t.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path == "Mask");
        Popup history = ((Grid)mask.Parent).Children.OfType<Popup>().Single();
        Ui.Key(mask, Key.Down);
        Assert.True(history.IsOpen);
        Ui.Key((ListBox)history.Child, Key.Escape);
        Assert.Equal((true, false), (search.IsVisible, history.IsOpen));
        Ui.Key(mask, Key.Escape);
        Assert.False(search.IsVisible);

        SettingsWindow settings = Show(new SettingsWindow(test.Main, "Colors"));
        Border swatch = Ui.All<Border>(settings).First(b => b.Cursor == Cursors.Hand && b.Parent is StackPanel);
        Popup palette = ((StackPanel)swatch.Parent).Children.OfType<Popup>().Single();
        swatch.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        Assert.True(palette.IsOpen);
        Ui.Key(settings, Key.Escape);
        Assert.Equal((true, false), (settings.IsVisible, palette.IsOpen));
        Ui.Key(settings, Key.Escape);
        Assert.False(settings.IsVisible);
    });

    [Fact]
    public Task Names_that_were_in_the_way_are_free_after_they_were_deleted_in_a_panel() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { temp.File(@"left\a.txt"); temp.File(@"left\b.txt"); });
        test.Main.Left_.SelectName("a.txt");
        MultiRenameWindow window = Show(new MultiRenameWindow(test.Main, test.Main.Left_.SelectedOrCurrent()));
        MultiRenameViewModel model = window.Model;
        void Return() => typeof(Window).GetMethod("OnActivated", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [EventArgs.Empty]);
        model.NameMask = "b";
        await Ui.Until(() => model.Lines[0].Note == "Already exists", "the note");
        Assert.False(model.RenameCommand.CanExecute());
        File.Delete(test.Temp[@"left\b.txt"]);
        await model.Checked;
        Return();
        await Ui.Until(() => model.Lines[0].Note == "", "the end of the note");
        await model.RenameAsync();
        Assert.Equal("1 renamed", model.Status);
        Return();
        await model.Checked;
        Assert.Equal("1 renamed", model.Status); // nothing is new
        window.Close();
    });

    [Fact]
    public Task Tab_leaves_the_keys_as_they_are() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        SettingsWindow settings = Show(new SettingsWindow(test.Main, "Keyboard"));
        TextBox keys = Ui.All<TextBox>(settings).First(t => t.GetBindingExpression(TextBox.TextProperty)?.DataItem is KeysField);
        string before = keys.Text;
        Assert.NotEqual("", before);
        Assert.False(Pressed(Key.Tab)); // moves on
        Assert.Equal(before, keys.Text);
        Assert.True(Pressed(Key.F12));
        Assert.Equal("F12", keys.Text);
        settings.Close();

        bool Pressed(Key key)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(keys)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            keys.RaiseEvent(args);
            return args.Handled;
        }
    });

    [Fact]
    public Task A_change_in_the_directory_does_not_scroll_back_to_the_cursor() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { for (int i = 0; i < 300; i++) temp.File($@"left\{i:000}.txt"); });
        FilePanel panel = test.Main.Left_;
        panel.SelectName("001.txt");
        panel.List.ScrollTo(3000, false);
        double offset = panel.List.Offset;
        Assert.True(offset > 1000 && !panel.List.IsCursorVisible);
        test.Temp.File(@"left\999.txt");
        await panel.RefreshAsync();
        Assert.Contains("999.txt", test.LeftNames);
        Assert.Equal((offset, "001.txt"), (panel.List.Offset, panel.List.Current?.Name));

        File.Delete(test.Temp[@"left\001.txt"]); // now the cursor is on another file
        await panel.RefreshAsync();
        Assert.True(panel.List.IsCursorVisible);

        panel.SelectName("150.txt");
        for (int i = 0; i < 100; i++) File.Delete(test.Temp[$@"left\{i:000}.txt"]);
        await panel.RefreshAsync();
        Assert.Equal((true, "150.txt"), (panel.List.IsCursorVisible, panel.List.Current?.Name)); // it was visible, and stays so
    });

    [Fact]
    public Task Small_movements_of_the_wheel_are_added_up() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { foreach (string side in new[] { "left", "right" }) temp.File($@"{side}\a.txt", string.Concat(Enumerable.Range(1, 500).Select(i => $"line {i}\n"))); });
        static void Turn(UIElement view, params int[] deltas) { foreach (int delta in deltas) view.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = UIElement.MouseWheelEvent }); }

        CompareWindow compare = Show(new CompareWindow(test.Main, test.Temp[@"left\a.txt"], test.Temp[@"right\a.txt"]));
        await Ui.Until(() => compare.Model.Content is not null && !compare.Model.IsBusy, "the comparison");
        CompareView sides = Ui.All<CompareView>(compare).Single();
        Turn(sides, -30, -30, -30, -30);
        Assert.Equal(3, sides.Top);
        Turn(sides, -120, 120, -39, -1);
        Assert.Equal(4, sides.Top);
        compare.Close();

        var view = new ByteView();
        Window window = Show(new Window { Content = view, Width = 600, Height = 400, ShowInTaskbar = false });
        view.Open(test.Temp[@"left\a.txt"]);
        await Ui.Until(() => view.RowCount >= 500, "the lines");
        Turn(view, -30, -30, -30, -30, -120);
        Assert.Equal(6, view.Top);
        view.Dispose();
        window.Close();
    });

    [Fact]
    public Task A_found_text_is_marked() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            temp.File(@"left\a.txt", "one\ntwo needle\n" + new string('x', 900) + "far\n");
            temp.File(@"right\a.txt", "one\ntwo\nthree\n");
        });
        CompareWindow window = Show(new CompareWindow(test.Main, test.Temp[@"left\a.txt"], test.Temp[@"right\a.txt"]));
        await Ui.Until(() => window.Model.Content is not null && !window.Model.IsBusy, "the comparison");
        CompareView view = Ui.All<CompareView>(window).Single();
        await Ui.Shot(window, "compare-before");
        Assert.DoesNotContain(CompareView.Found, Brushes());
        await Find("needle");
        Assert.Contains(CompareView.Found, Brushes());
        await Ui.Shot(window, "compare-found");
        await Find("far"); // it stands far to the right
        Assert.Contains(CompareView.Found, Brushes());
        window.Close();

        async Task Find(string text)
        {
            Task search = Task.CompletedTask;
            await Ui.Post(() => search = window.Model.FindAsync(ask: true));
            InputDialog question = await Ui.Window<InputDialog>();
            Ui.All<TextBox>(question).Single().Text = text;
            await Ui.Click(question, "OK");
            await Ui.Until(() => search.IsCompleted && window.Model.Found is not null, text);
            view.UpdateLayout();
        }

        List<Brush> Brushes()
        {
            var found = new List<Brush>();
            void Collect(DrawingGroup group) { foreach (Drawing part in group.Children) { if (part is DrawingGroup inner) Collect(inner); else if (part is GeometryDrawing { Brush: { } brush }) found.Add(brush); } }
            view.UpdateLayout();
            Collect(VisualTreeHelper.GetDrawing(view));
            return found;
        }
    });
}
