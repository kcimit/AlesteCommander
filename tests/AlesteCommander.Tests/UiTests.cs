using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AlesteCommander.Commands;
using AlesteCommander.Controls;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Settings;
using AlesteCommander.Dialogs;
using AlesteCommander.Panels;

namespace AlesteCommander.Tests;

[Collection("ui")]
public sealed class UiTests(UiThread ui)
{
    private static void Files(TempDirectory temp)
    {
        temp.File(@"left\alpha.txt", "alpha");
        temp.File(@"left\beta.jpg", "beta");
        temp.File(@"left\gamma.txt", "gamma");
        temp.File(@"left\sub\inner.txt", new string('x', 5000));
        temp.File(@"right\other.txt", "other");
    }

    [Fact]
    public Task Default_keys_and_toolbar_only_use_commands_that_exist() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        foreach (HotkeyBinding binding in DefaultSettings.Hotkeys())
        {
            Assert.True(test.Main.Commands.Find(binding.Command) is not null, binding.Command);
            Assert.Equal(binding.Keys, KeyChord.Parse(binding.Keys)!.Value.ToString());
        }
        Assert.Equal(DefaultSettings.Hotkeys().Count, DefaultSettings.Hotkeys().DistinctBy(h => KeyChord.Parse(h.Keys)).Count());
        foreach (ToolbarItem item in DefaultSettings.Toolbar().Where(t => t.Kind == ToolbarKind.Command)) Assert.True(test.Main.Commands.Find(item.Target) is not null, item.Target);
    });

    [Fact]
    public void Keys_map_to_the_names_of_double_commander()
    {
        Assert.Equal("Ctrl+PgDn", KeyChord.From(Key.Next, ModifierKeys.Control)!.Value.ToString());
        Assert.Equal("Shift+Num+", KeyChord.From(Key.Add, ModifierKeys.Shift)!.Value.ToString());
        Assert.Equal("Alt+F7", KeyChord.From(Key.F7, ModifierKeys.Alt)!.Value.ToString());
        Assert.Equal("Ctrl+\\", KeyChord.From(Key.Oem102, ModifierKeys.Control)!.Value.ToString());
        Assert.Equal(KeyChord.Parse("ctrl+enter"), KeyChord.From(Key.Return, ModifierKeys.Control));
        Assert.True(KeyChord.Parse("Ctrl+C")!.Value.BelongsToTextField);
        Assert.True(KeyChord.Parse("Num+")!.Value.BelongsToTextField);
        Assert.False(KeyChord.Parse("F5")!.Value.BelongsToTextField);
        Assert.False(KeyChord.Parse("Alt+X")!.Value.BelongsToTextField);
    }

    [Fact]
    public Task Network_button_lists_the_computers() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        NetworkPlaces.Remember([@"\\localhost"]);
        FilePanel panel = test.Main.Left_;
        Button button = Ui.All<Button>(panel).Single(b => b.Content as string == @"\\");
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Ui.Until(() => panel.Tab.Path == @"\\", "the start page");
        panel.SelectName("Network");
        test.Key(Key.Enter);
        await Ui.Until(() => panel.Tab.Path == Places.Network, "the network");
        Assert.Contains("localhost", test.LeftNames);
        panel.SelectName("localhost");
        test.Key(Key.Enter);
        await Ui.Until(() => panel.Tab.Path == @"\\localhost", "the shares");
        test.Key(Key.Back); // up again, with the cursor on the computer
        await Ui.Until(() => panel.Tab.Path == Places.Network, "the network again");
        Assert.Equal("localhost", panel.Current!.Name);
        await panel.GoBackAsync(false);
        await panel.GoBackAsync(false);
        await panel.GoBackAsync(false);
        await panel.GoBackAsync(false);
        Assert.Equal(test.Temp["left"], panel.Tab.Path);
    });

    [Fact]
    public Task Small_tools_run_from_the_panel() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            temp.File(@"left\sets\01 One [S] Jan 2, 2020\p1.jpg");
            temp.File(@"left\p9.jpg");
            temp.File(@"left\p10.jpg");
            foreach (string name in new[] { "a", "b" })
            {
                using ZipArchive zip = ZipFile.Open(temp[$@"left\{name}.zip"], ZipArchiveMode.Create);
                zip.CreateEntry("in.txt").Open().Dispose();
            }
        });
        FilePanel panel = test.Main.Left_;
        panel.SelectName("sets");
        await test.Main.RunCommandAsync("cm_RenameSets");
        Assert.True(Directory.Exists(test.Temp[@"left\sets\One 2020-01-02 [S]"]));
        panel.Mark(i => i.Extension == "jpg", true);
        await test.Main.RunCommandAsync("cm_PadNumbers");
        Assert.Contains("p09.jpg", test.LeftNames);
        panel.Mark(_ => true, false);
        panel.Mark(i => i.Extension == "zip", true);
        await test.Main.RunCommandAsync("cm_UnzipEach");
        Assert.True(File.Exists(test.Temp[@"left\a\in.txt"]) && File.Exists(test.Temp[@"left\b\in.txt"]));
        Assert.Empty(Directory.GetFiles(test.Temp["left"], "*.zip"));
    });

    /// <summary>An operation that does what the test says.</summary>
    private sealed class Steps : FileOperation
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _steps = [];
        public override string Title => "Steps";
        public override string Subject => Name;
        public string Name { get; init; } = "";
        protected override void Execute() { foreach (Action step in _steps.GetConsumingEnumerable(Token)) { step(); Checkpoint(); } }
        public void Count(int files, long bytes) => _steps.Add(() => { IsCounting = true; AddTotals(files, bytes); CurrentFile = @"W:\Music"; });
        public void Lose() => _steps.Add(() => { Reached(@"\\server\share"); Attempt(@"W:\Music", () => throw FileCopy.Failure(64, @"W:\Music")); });
        public void Counted() => _steps.Add(() => IsCounting = false);
        public void Total(int files) => _steps.Add(() => SetTotals(files, 0));
        public void Files(int count) => _steps.Add(() => EndFile(count));
        public void Bytes(long done, long total) => _steps.Add(() => { SetTotals(1, total); BeginFile("x", total); ReportFile(done); });
        public void File(string path, long done, long size) => _steps.Add(() => { BeginFile(path, size); ReportFile(done); });
        public void Data(int files, long total) => _steps.Add(() => SetTotals(files, total));
        public void EndOfFile() => _steps.Add(() => EndFile());
        public void Ask() => _steps.Add(() => Prompts.OnError(this, "Problem", @"c:\x"));
        public void End() => _steps.CompleteAdding();
    }

    [Fact]
    public Task Closing_asks_before_it_stops_operations() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        Steps first = new() { Prompts = new FakePrompts() }, second = new() { Prompts = new FakePrompts() };
        _ = test.Main.Operations.Start(first, queued: true);
        await Ui.Post(test.Main.Close);
        MessageDialog question = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(question), t => t.Text.StartsWith("One operation is"));
        Assert.Equal("Keep running", Ui.All<Button>(question).Single(b => b.IsDefault).Content);
        await Ui.Click(question, "Keep running");
        await Ui.Until(() => !question.IsVisible, "the end of the question");
        Assert.True(test.Main.IsVisible && first.State == OperationState.Running);

        _ = test.Main.Operations.Start(second, queued: true); // waits for the first one
        await Ui.Post(test.Main.Close);
        question = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(question), t => t.Text.StartsWith("2 operations are"));
        await Ui.Shot(question, "closing");
        await Ui.Click(question, "Stop and exit");
        await Ui.Until(() => !test.Main.IsVisible, "the end of the program");
        Assert.Equal((OperationState.Cancelled, OperationState.Cancelled), (first.State, second.State));
    });

    [Fact]
    public Task The_taskbar_shows_the_progress_of_operations() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        var info = test.Main.TaskbarItemInfo;
        Task Shows(System.Windows.Shell.TaskbarItemProgressState state, double value) =>
            Ui.Until(() => info.ProgressState == state && Math.Abs(info.ProgressValue - value) < 0.001, $"{state} {value} instead of {info.ProgressState} {info.ProgressValue}");
        Assert.Equal(System.Windows.Shell.TaskbarItemProgressState.None, info.ProgressState);

        var prompts = (UiPrompts)typeof(MainWindow).GetField("_prompts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(test.Main)!;
        Steps first = new() { Prompts = prompts }, second = new() { Prompts = prompts };
        Task done = test.Main.Operations.Start(first);
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Indeterminate, 0); // still counting
        first.Total(4);
        first.Files(1);
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Normal, 0.25);
        first.TogglePause();
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Paused, 0.25);
        first.TogglePause();
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Normal, 0.25);
        first.Ask();
        MessageDialog question = await Ui.Window<MessageDialog>();
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Error, 0.25);
        await Ui.Click(question, "Skip");
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Normal, 0.25);

        // Two together. When the first one ends, only the other one counts, as in the window.
        Task both = test.Main.Operations.Start(second);
        second.Total(2);
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Normal, 0.125);
        first.End();
        await done;
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Normal, 0);
        second.Files(1);
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Normal, 0.5);
        second.End();
        await both;
        await Shows(System.Windows.Shell.TaskbarItemProgressState.None, 0);

        // With data, a small copy counts less than a large one, and deleting beside them does not count.
        Steps large = new() { Prompts = prompts }, small = new() { Prompts = prompts }, deleting = new() { Prompts = prompts }, waiting = new() { Prompts = prompts };
        Task all = Task.WhenAll(new[] { large, small, deleting }.Select(o => test.Main.Operations.Start(o)));
        large.Bytes(100, 900);
        small.Bytes(80, 100);
        deleting.Total(4);
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Normal, 0.18);
        Task last = test.Main.Operations.Start(waiting); // nobody knows yet how much that will be
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Normal, (100 / 900.0 + 0.8) / 4);
        foreach (Steps one in new[] { small, deleting, waiting }) one.End();
        await last;
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Normal, 100 / 900.0);
        large.End();
        await all;

        // What is only counted so far says nothing about the progress.
        Steps counting = new() { Prompts = prompts };
        done = test.Main.Operations.Start(counting);
        counting.Count(1200, 3 << 20);
        counting.Count(34, 1 << 20);
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Indeterminate, 0);
        string[] Texts() => [.. Ui.All<OperationView>(test.Main).SelectMany(v => Ui.All<TextBlock>(v)).Select(t => t.Text)];
        await Ui.Until(() => Texts().Contains("1 234 files   4.0 M"), "the count instead of " + string.Join(" | ", Texts()));
        Assert.Contains("Steps (counting)", Texts());
        Assert.Contains("Music", Texts());
        await Ui.Shot(test.Main, "counting");
        counting.Counted();
        await Ui.Until(() => Texts().Any(t => t.StartsWith("0/1234   0 of 4.0 M")), "the progress");
        await Shows(System.Windows.Shell.TaskbarItemProgressState.Normal, 0);
        counting.Lose();
        await Ui.Until(() => Texts().Contains("Steps (connection lost, retry 1 of 10)"), "the retry");
        counting.Cancel();
        await done;
    });

    [Fact]
    public Task Operations_stand_side_by_side_with_a_bar_for_the_file_and_one_for_all() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        test.Main.Width = 1100;
        var prompts = new FakePrompts();
        Steps copy = new() { Prompts = prompts }, delete = new() { Prompts = prompts }, third = new() { Prompts = prompts };
        Task copying = test.Main.Operations.Start(copy);
        copy.Data(4, 4000);
        copy.File(@"W:\Music\first.mp3", 1000, 1000);
        copy.EndOfFile();
        string name = string.Concat(Enumerable.Repeat("A very long name ", 12)) + ".mp3";
        copy.File(@"W:\Music\" + name, 500, 2000);
        OperationView[] Views() => [.. Ui.All<OperationView>(test.Main)];
        ProgressBar[] Bars(OperationView view) => [.. Ui.All<ProgressBar>(view).Where(b => b.Visibility == Visibility.Visible)];
        string[] Texts(OperationView view) => [.. Ui.All<TextBlock>(view).Select(t => t.Text)];
        await Ui.Until(() => Views() is [var view] && Bars(view) is [{ Value: 0.25 }, { Value: 0.375 }], "both bars");
        test.Main.UpdateLayout();
        Assert.Equal((600, true), (Views()[0].ActualWidth, new[] { "Steps", name, "25 %", "38 %" }.All(Texts(Views()[0]).Contains)));
        Assert.Equal(@"W:\Music\" + name, Ui.All<TextBlock>(Views()[0]).Single(t => t.Text == name).ToolTip);

        // Where no data are handled, one bar says everything.
        Task deleting = test.Main.Operations.Start(delete), waiting = test.Main.Operations.Start(third);
        delete.Total(4);
        delete.File(@"C:\a.txt", 0, 0);
        delete.EndOfFile();
        third.Data(2, 500);
        third.File(@"C:\b.txt", 100, 400);
        await Ui.Until(() => Views() is [_, var second, var last] && Bars(second) is [{ Value: 0.25 }] && Bars(last) is [{ Value: 0.25 }, { Value: 0.2 }], "the others");

        // The speed, and how long it still takes.
        const long all = 3L << 30;
        Steps moving = new() { Prompts = prompts };
        Task moved = test.Main.Operations.Start(moving);
        moving.Data(347, all);
        for (int i = 1; i <= 12; i++)
        {
            moving.File(@"W:\Music\a.mp3", (long)i << 20, 28 << 20);
            await Task.Delay(100);
        }
        await Ui.Until(() => Texts(Views()[^1]).Any(t => System.Text.RegularExpressions.Regex.IsMatch(t, @"^0/347   [\d.]+ M of 3\.0 G   [\d.]+ M/s   [\d:]+ left$")), "the speed instead of " + string.Join(" | ", Texts(Views()[^1])));
        await Ui.Shot(test.Main, "operations");
        moving.End();
        await moved;
        await Ui.Until(() => Views().Length == 3, "the end of it");
        (double X, double Y)[] Places() { test.Main.UpdateLayout(); return [.. Views().Select(v => v.TranslatePoint(new Point(), test.Main.OperationList)).Select(p => (Math.Round(p.X), Math.Round(p.Y)))]; } // the scale of the screen gives fractions
        Assert.True(Places() is [(2, 1), (2, > 50 and var y2), (2, var y3)] && y3 > y2, string.Join(" ", Places()));
        test.Main.Width = 1400;
        await Ui.Until(() => Places() is [(2, 1), (606, 1), (2, > 50)], "two beside each other");
        foreach (Steps one in new[] { copy, delete, third }) one.End();
        await Task.WhenAll(copying, deleting, waiting);
        await Ui.Until(() => Views().Length == 0, "the empty place");
    });

    [Fact]
    public Task Waiting_operations_share_one_field() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        Steps[] all = [.. new[] { "a.zip", "b.zip", "c.zip", "d.zip", "e.zip" }.Select(n => new Steps { Prompts = new FakePrompts(), Name = n })];
        Task[] ends = [.. all.Select(o => test.Main.Operations.Start(o, queued: true))];
        all[0].Total(4);
        WaitingView waiting = Ui.All<WaitingView>(test.Main).Single();
        string[] Texts() => [.. Ui.All<TextBlock>(waiting).Where(t => t.IsVisible).Select(t => t.Text).Where(t => t.Any(char.IsAsciiLetter))];
        Button[] Buttons(string hint) => [.. Ui.All<Button>(waiting).Where(b => b.IsVisible && b.ToolTip is string text && text == hint)];
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Ui.Until(() => Texts() is ["4 waiting", "Next: Steps b.zip"] && Ui.All<OperationView>(test.Main).Count() == 1, "the field instead of " + string.Join(" | ", Texts()));
        test.Main.UpdateLayout();
        Assert.Same(waiting, test.Main.OperationList.Children[^1]);
        await Ui.Shot(test.Main, "waiting");

        // Each can be cancelled alone, and is gone at once, although its turn comes later.
        Click(Buttons("Show each of them").Single());
        await Ui.Until(() => Texts() is ["4 waiting", "Steps b.zip", "Steps c.zip", "Steps d.zip", "Steps e.zip"], "the list");
        await Ui.Shot(test.Main, "waiting-list");
        Click(Buttons("Cancel")[1]);
        await Ui.Until(() => Texts() is ["3 waiting", "Steps b.zip", "Steps d.zip", "Steps e.zip"], "the shorter list");
        Assert.Equal([all[0], all[1], all[3], all[4]], test.Main.Operations.Active);

        // The next one gets a field of its own when its turn comes.
        all[0].End();
        await ends[0];
        await Ui.Until(() => Texts() is ["2 waiting", "Steps d.zip", "Steps e.zip"] && Ui.All<OperationView>(test.Main).Count() == 1, "the second one");
        Click(Buttons("Cancel all that wait").Single());
        await Ui.Until(() => !waiting.IsVisible, "the end of the waiting ones");
        Assert.Equal(OperationState.Running, all[1].State);
        all[1].End();
        await Task.WhenAll(ends);
        Assert.Equal([OperationState.Completed, OperationState.Completed, OperationState.Cancelled, OperationState.Cancelled, OperationState.Cancelled], all.Select(o => o.State));
        await Ui.Until(() => !Ui.All<OperationView>(test.Main).Any() && test.Main.TaskbarItemInfo.ProgressState == System.Windows.Shell.TaskbarItemProgressState.None, "the empty place");
    });

    [Fact]
    public Task Menu_buttons_list_their_entries_with_icons() => ui.Run(async () =>
    {
        ToolbarItem Entry(string command, string hint, string icon) => new() { Kind = ToolbarKind.Command, Target = command, Hint = hint, Icon = icon };
        await using TestWindow test = await TestWindow.OpenAsync(temp => { temp.File(@"left\p9.jpg"); temp.File(@"left\p10.jpg"); }, settings => settings.Toolbar =
        [
            new ToolbarItem { Kind = ToolbarKind.Menu, Hint = "Helpers", Icon = @"%windir%\System32\shell32.dll,35", Items =
                [Entry("cm_CompareNames", "Compare", ""), new ToolbarItem { Kind = ToolbarKind.Separator }, Entry("cm_PadNumbers", "Add zeros", @"%windir%\System32\shell32.dll,86")] },
        ]);
        test.Main.Left_.Mark(i => i.Extension == "jpg", true);
        Button button = test.Main.Toolbar.Children.OfType<Button>().Single();
        Assert.IsType<Image>(button.Content);
        await Ui.Post(() => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)));
        PickerDialog menu = await Ui.Window<PickerDialog>();
        ListBox list = Ui.All<ListBox>(menu).Single();
        await Ui.Until(() => list.Items.Count == 2, "the entries");
        await Ui.Shot(menu, "menu-button");
        Assert.Single(Ui.All<Image>(list)); // the other one shows the symbol of its command
        Ui.All<TextBox>(menu).Single().Text = "zeros";
        Assert.Single(list.Items);
        Ui.Key(Ui.All<TextBox>(menu).Single(), Key.Enter);
        await Ui.Until(() => test.LeftNames.Contains("p09.jpg"), "the renamed file");
    });

    [Fact]
    public Task Downloaded_sets_go_into_their_directory() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { temp.File(@"left\v.mp4"); temp.File(@"left\p.zip"); });
        MainWindow main = test.Main;
        main.Settings.Tools.VideoAndImagesDirectory = test.Temp["right"];
        async Task<DownloadedSetDialog> Open(string text)
        {
            await Ui.Post(() => _ = main.RunCommandAsync("cm_DownloadedSet"));
            var dialog = await Ui.Window<DownloadedSetDialog>();
            Ui.All<TextBox>(dialog).First().Text = text;
            return dialog;
        }
        bool Enabled(DownloadedSetDialog dialog, string text) => Ui.All<Button>(dialog).Single(b => b.Content as string == text).IsEnabled;

        var window = await Open("Title\nThe Site\nName");
        Assert.Equal(["Name [TheSite] Title", test.Temp["right"]], Ui.All<TextBox>(window).Skip(1).Select(t => t.Text));
        Assert.False(Enabled(window, "Move files")); // nothing is marked
        await Ui.Click(window, "Only create directory");
        await Ui.Until(() => test.RightNames.Contains("Name [TheSite] Title"), "the new directory");

        main.Left_.Mark(_ => true, true);
        window = await Open("Other: Title\nThe Site\nName");
        await Ui.Shot(window, "downloaded-set");
        await Ui.Click(window, "Move files");
        await Ui.Until(() => test.RightNames.Contains("Name [TheSite] Other Title") && test.LeftNames.Length == 0, "the files to move");
        Assert.Equal(["4k.mp4", "images.zip"], Directory.GetFiles(test.Temp[@"right\Name [TheSite] Other Title"]).Select(Path.GetFileName));
    });

    /// <summary>What F5 would copy, and where to.</summary>
    private static async Task<string> CopyAsync(TestWindow test)
    {
        await test.Press("F5");
        var dialog = await Ui.Window<CopyDialog>();
        string said = Ui.All<TextBlock>(dialog).First(t => t.Text.StartsWith("Copy \"", StringComparison.Ordinal)).Text + " " + Path.GetFileName(Path.GetDirectoryName(Ui.All<TextBox>(dialog).First().Text));
        await Ui.Click(dialog, "Cancel");
        await Ui.Until(() => !dialog.IsLoaded, "the dialog to close");
        return said;
    }

    private static void TwoFiles(TempDirectory temp) { temp.File(@"left\a.txt"); temp.File(@"right\b.txt"); }
    private const string FromTheLeft = "Copy \"a.txt\" to: right", FromTheRight = "Copy \"b.txt\" to: left";

    [Fact]
    public Task Files_are_copied_from_the_panel_that_was_clicked_last() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(TwoFiles);
        MainWindow main = test.Main;
        main.Left_.SelectName("a.txt");
        main.Right_.SelectName("b.txt");
        await test.Press("Ctrl+Shift+F8"); // the tree of the left panel
        var wrong = new List<string>();
        foreach (FrameworkElement part in new FrameworkElement[] { main.Left_.Header, main.Left_.Bar, main.Left_.Tree, main.Left_.SpaceRow, main.Left_.Status, main.Left_.SearchRow })
        {
            main.SetActive(main.Right_);
            main.Right_.FocusList();
            part.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent });
            if (await CopyAsync(test) != FromTheLeft || main.Right_.IsKeyboardFocusWithin) wrong.Add(part.Name);
        }
        Assert.Equal("", string.Join(" ", wrong));

        // A quick view covers the other panel, and a click into it changes nothing.
        await test.Press("Ctrl+Q");
        ((UIElement)main.Right_.PreviewHost.Child).RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent });
        Assert.Same(main.Left_, main.Active);
        Assert.NotNull(main.Right_.PreviewHost.Child);
    });

    [Fact]
    public Task Tab_changes_the_panel_only_once_while_it_is_held_down() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(TwoFiles);
        MainWindow main = test.Main;
        main.Left_.SelectName("a.txt");
        main.Right_.SelectName("b.txt");
        main.Activate();
        main.SetActive(main.Right_);
        main.Right_.FocusList();
        Assert.Same(main.Right_.List, Keyboard.FocusedElement);

        Ui.Key(main.Right_.List, Key.Tab);
        Assert.Same(main.Left_, main.Active);
        Ui.Key(main.Left_.List, Key.Tab, repeated: true);
        Assert.Equal(FromTheLeft, await CopyAsync(test));

        // Of a key that went down in another program, such as Tab of Alt+Tab, only the message of Windows tells that it is held.
        main.Left_.FocusList();
        void Post(int message, long flags) => PostMessageW(new WindowInteropHelper(main).Handle, message, (nint)0x09, (nint)(0x000F0001 | flags));
        Post(0x100, 1L << 30);
        Post(0x101, 3L << 30);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(main.Left_, main.Active);
        Post(0x100, 0);
        Post(0x101, 3L << 30);
        await Ui.Until(() => main.Active == main.Right_, "the other panel");
        Assert.Equal(FromTheRight, await CopyAsync(test));
    });

    [Fact]
    public Task Only_the_active_panel_fills_the_row_of_the_cursor() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(TwoFiles);
        MainWindow main = test.Main;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(("#808080", "#808080"), Colors(main.Left_.List));
        Assert.Equal(("#808080", "#000000"), Colors(main.Right_.List));

        // The top edge and the middle of the first row, where no attributes are shown.
        (string Edge, string Middle) Colors(FileListView list)
        {
            double scale = VisualTreeHelper.GetDpi(main).PixelsPerDip;
            var bitmap = new RenderTargetBitmap((int)(main.ActualWidth * scale), (int)(main.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(main);
            string At(double y)
            {
                Point point = list.TranslatePoint(new Point(list.ActualWidth - 8, y), main);
                byte[] pixel = new byte[4];
                bitmap.CopyPixels(new Int32Rect((int)(point.X * scale), (int)(point.Y * scale), 1, 1), pixel, 4, 0);
                return $"#{pixel[2]:X2}{pixel[1]:X2}{pixel[0]:X2}";
            }
            Assert.Equal(0, list.Cursor);
            return (At(0.5 / scale), At(Theme.Current.RowHeight / 2));
        }
    });

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint window, int message, nint w, nint l);

    [Fact]
    public Task Cursor_marks_and_navigation() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        MainWindow main = test.Main;
        Assert.Equal(["sub", "alpha.txt", "beta.jpg", "gamma.txt"], test.LeftNames);
        Assert.Same(main.Left_, main.Active);

        test.Key(Key.Down);
        Assert.Equal("sub", main.Active.Current!.Name);
        test.Key(Key.Space); // marks, moves down, and measures
        Assert.Equal("alpha.txt", main.Active.Current!.Name);
        await Ui.Until(() => main.Left_.Tab.View.Single(i => i.Name == "sub").CalculatedSize == 5000, "the directory size");
        test.Key(Key.Insert);
        Assert.Equal(["sub", "alpha.txt"], main.Active.SelectedOrCurrent().Select(i => i.Name));
        await test.Press("Num*"); // inverts files only, as in Double Commander
        Assert.Equal(["sub", "beta.jpg", "gamma.txt"], main.Active.SelectedOrCurrent().Select(i => i.Name));
        await test.Press("Ctrl+Num-");
        test.Key(Key.Home);
        test.Key(Key.End, ModifierKeys.Shift);
        Assert.Equal(4, main.Active.SelectedOrCurrent().Count);
        await test.Press("Ctrl+Num-");

        main.Active.SelectName("sub");
        test.Key(Key.Enter);
        await Ui.Until(() => main.Active.Tab.Path.EndsWith("sub"), "entering the directory");
        Assert.Equal(["inner.txt"], test.LeftNames);
        test.Key(Key.Back);
        await Ui.Until(() => main.Active.Tab.Path.EndsWith("left"), "leaving the directory");
        Assert.Equal("sub", main.Active.Current!.Name);
        await test.Press("Alt+Left");
        await Ui.Until(() => main.Active.Tab.Path.EndsWith("sub"), "history back");

        test.Key(Key.Tab);
        Assert.Same(main.Right_, main.Active);
        await test.Press("Ctrl+U");
        await Ui.Until(() => main.Right_.Tab.Path.EndsWith("sub") && main.Left_.Tab.Path.EndsWith("right"), "swapped panels");
    });

    [Fact]
    public Task Search_filter_and_sorting() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        MainWindow main = test.Main;
        main.HandleTyping("g", TypingAction.QuickSearch);
        Assert.Equal("gamma.txt", main.Active.Current!.Name);
        main.HandleTyping("txt", TypingAction.QuickFilter);
        Assert.Equal(["alpha.txt", "gamma.txt"], test.LeftNames);
        Assert.Equal("gamma.txt", main.Active.Current!.Name);
        test.Key(Key.Escape);
        Assert.Equal(4, test.LeftNames.Length);
        await test.Press("Ctrl+F4");
        Assert.Equal(["sub", "beta.jpg", "alpha.txt", "gamma.txt"], test.LeftNames);
        await test.Press("Ctrl+F3");
        await test.Press("Ctrl+F3");
        Assert.Equal(["sub", "gamma.txt", "beta.jpg", "alpha.txt"], test.LeftNames);
    });

    [Fact]
    public Task The_version_is_shown_and_its_changes_are_listed() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        Assert.Equal(test.Temp["left"], test.Main.Title); // on the taskbar only the location is of interest
        // Whoever raises the version writes down what has changed, and the other way round.
        string newest = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "CHANGELOG.md")).First(l => l.StartsWith("## "));
        Assert.StartsWith($"## {App.Version} (", newest);

        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_About"));
        MessageDialog about = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(about), t => t.Text.StartsWith($"Aleste Commander {App.Version}\n") && t.Text.Contains(test.Temp["config"]));
        await Ui.Shot(about, "about");
        await Ui.Click(about, "Changes");
        ViewerWindow changes = await Ui.Window<ViewerWindow>();
        await Ui.Until(() => changes.Title.StartsWith("CHANGELOG.md"), "the list of changes");
        await Ui.Shot(changes, "changes");
        changes.Close();
    });

    [Fact]
    public Task Directories_tell_that_their_size_is_calculated() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { foreach (string name in new[] { "a", "b" }) temp.File($@"left\{name}\x.bin", new string('x', 700)); temp.File(@"left\y.txt", "12345"); });
        FilePanel panel = test.Main.Left_;
        using var gate = new SemaphoreSlim(0);
        panel.MeasureDirectory = (path, ct) => { gate.Wait(ct); return ListingService.Measure(path, ct); };
        string Sizes() => string.Join(' ', panel.Tab.View.Where(i => i.IsDirectory && !i.IsParent).Select(test.Main.Settings.Behavior.SizeText));
        Assert.Equal("<DIR> <DIR>", Sizes());

        Task all = test.Main.RunCommandAsync("cm_CountDirContent");
        Assert.Equal("<CALC> <WAIT>", Sizes());
        await panel.RefreshAsync();
        Assert.Equal("<CALC> <WAIT>", Sizes()); // a refresh does not lose it
        await Ui.Shot(test.Main, "calculating");
        PanelTab tab = panel.Tab;
        panel.NewTab(test.Temp["right"]);
        gate.Release();
        await Ui.Until(() => tab.Listing!.Items.Single(i => i.Name == "a").CalculatedSize == 700, "the first size, although another tab is in front");
        panel.SwitchTo(tab);
        Assert.Equal("700 <CALC>", Sizes());
        gate.Release();
        await all;
        Assert.Equal("700 700", Sizes());

        // The same when the occupied space is asked for.
        panel.Mark(_ => true, true, includeDirectories: true);
        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_CalculateSpace"));
        Assert.Equal("<CALC> <WAIT>", Sizes());
        gate.Release(2);
        MessageDialog answer = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(answer), t => t.Text.Contains($"({SizeFormat.FormatExact(1405)} bytes)"));
        Assert.Contains(Ui.All<TextBlock>(answer), t => t.Text.Contains("3 files, 2 directories"));
    });

    [Fact]
    public Task Sizes_of_directories_in_archives_are_calculated() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            using ZipArchive zip = ZipFile.Open(temp[@"left\pack.zip"], ZipArchiveMode.Create);
            foreach (var (name, size) in new[] { ("in/a/x.bin", 700), ("in/b/y.bin", 300), ("in/b/deep/z.bin", 200), ("in/c.txt", 5) })
                using (Stream entry = zip.CreateEntry(name).Open()) entry.Write(new byte[size]);
        });
        FilePanel panel = test.Main.Left_;
        string Sizes() => string.Join(' ', panel.Tab.View.Where(i => i.IsDirectory && !i.IsParent).Select(test.Main.Settings.Behavior.SizeText));
        await panel.NavigateAsync(test.Temp[@"left\pack.zip\in"]);
        Assert.Equal("<DIR> <DIR>", Sizes());
        panel.SelectName("b");
        test.Key(Key.Space);
        await Ui.Until(() => Sizes() == "<DIR> 500", "the size of the marked directory");
        Assert.StartsWith("Selected: 500 ", panel.Status.Text);
        await panel.RefreshAsync();
        Assert.Equal("<DIR> 500", Sizes());
        await test.Main.RunCommandAsync("cm_CountDirContent");
        Assert.Equal("700 500", Sizes());

        panel.Mark(_ => true, true, includeDirectories: true);
        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_CalculateSpace"));
        MessageDialog answer = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(answer), t => t.Text.Contains($"({SizeFormat.FormatExact(1205)} bytes)"));
        Assert.Contains(Ui.All<TextBlock>(answer), t => t.Text.Contains("4 files, 3 directories"));
        answer.Close();

        // F3 and the quick view tell it as well.
        await panel.NavigateAsync(test.Temp[@"left\pack.zip"]);
        await test.Press("Ctrl+Q");
        panel.SelectName("in");
        await Ui.Until(() => Ui.All<TextBlock>(test.Main).Any(t => t.Text.Contains("4 files, 3 directories")), "the quick view");
        await test.Press("Ctrl+Q");
        await test.Main.RunCommandAsync("cm_View");
        await Ui.Until(() => Sizes().StartsWith("1"), "the size with F3");

        // An archive that is gone leaves no calculation without end behind.
        await panel.NavigateAsync(test.Temp[@"left\pack.zip\in"]);
        File.Delete(test.Temp[@"left\pack.zip"]);
        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_CountDirContent"));
        (await Ui.Window<MessageDialog>()).Close();
        Assert.Equal("<DIR> <DIR>", Sizes());
    });

    [Fact]
    public Task Another_directory_ends_the_calculation_of_sizes() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { temp.Dir(@"left\a"); temp.Dir(@"left\b"); });
        FilePanel panel = test.Main.Left_;
        var measured = new List<(string Name, CancellationToken Token)>();
        panel.MeasureDirectory = (path, ct) =>
        {
            lock (measured) measured.Add((Path.GetFileName(path), ct));
            ct.WaitHandle.WaitOne(10000);
            ct.ThrowIfCancellationRequested();
            return default;
        };
        string Sizes() => string.Join(' ', panel.Tab.View.Where(i => i.IsDirectory && !i.IsParent).Select(test.Main.Settings.Behavior.SizeText));

        panel.SelectName("a");
        Task space = panel.ToggleWithSizeAsync(moveDown: false), all = test.Main.RunCommandAsync("cm_CountDirContent");
        await Ui.Until(() => measured.Count == 2, "both to begin");
        await panel.RefreshAsync();
        await Ui.Post(() => _ = panel.NavigateAsync(test.Temp["missing"]));
        (await Ui.Window<MessageDialog>()).Close();
        Assert.Equal(test.Temp["left"], panel.Tab.Path);
        Assert.All(measured, m => Assert.False(m.Token.IsCancellationRequested)); // still shown
        await panel.NavigateAsync(test.Temp["right"]);
        Assert.All(measured, m => Assert.True(m.Token.IsCancellationRequested));
        await Task.WhenAll(space, all).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["a", "a"], measured.Select(m => m.Name)); // the next one does not begin
        await panel.GoBackAsync(forward: false);
        Assert.Equal("<DIR> <DIR>", Sizes());

        // Nobody is told half a size.
        panel.Mark(_ => true, true, includeDirectories: true);
        all = test.Main.RunCommandAsync("cm_CalculateSpace");
        await Ui.Until(() => measured.Count == 3, "the occupied space");
        await panel.NavigateAsync(test.Temp["right"]);
        await all.WaitAsync(TimeSpan.FromSeconds(5));

        // The same when the tab is closed, but not when another one is only in front.
        panel.NewTab(test.Temp["left"]);
        await Ui.Until(() => Sizes() == "<DIR> <DIR>", "the new tab");
        PanelTab tab = panel.Tab;
        all = test.Main.RunCommandAsync("cm_CountDirContent");
        await Ui.Until(() => measured.Count == 4, "the calculation in the new tab");
        panel.SwitchTo(panel.Tabs[0]);
        Assert.False(measured[3].Token.IsCancellationRequested);
        panel.CloseTab(tab);
        await all.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(measured[3].Token.IsCancellationRequested);
    });

    [Fact]
    public Task A_refresh_keeps_the_order_by_calculated_size() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { foreach (var (name, size) in new[] { ("a", 10), ("b", 3000), ("c", 200) }) temp.File($@"left\{name}\x.bin", new string('x', size)); });
        FilePanel panel = test.Main.Left_;
        await test.Main.RunCommandAsync("cm_CountDirContent");
        panel.SortBy(SortField.Size);
        Assert.Equal(["b", "c", "a"], test.LeftNames);
        await panel.RefreshAsync();
        Assert.Equal(["b", "c", "a"], test.LeftNames);
    });

    [Fact]
    public Task Marks_go_off_when_copying_starts() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { Files(temp); temp.File(@"right\alpha.txt", "in the way"); });
        FilePanel left = test.Main.Left_;
        string Marked() => string.Join(' ', left.Tab.View.Where(i => i.IsSelected).Select(i => i.Name));
        left.Mark(i => i.Name is "sub" or "alpha.txt" or "beta.jpg", true, includeDirectories: true);
        await test.Press("F5");
        await Ui.Click(await Ui.Window<CopyDialog>(), "Cancel");
        await Ui.Until(() => !Application.Current.Windows.OfType<CopyDialog>().Any(), "the closed dialog");
        Assert.Equal("sub alpha.txt beta.jpg", Marked()); // nothing was started

        await test.Press("F5");
        await Ui.Click(await Ui.Window<CopyDialog>(), "Copy");
        ConflictDialog conflict = await Ui.Window<ConflictDialog>();
        Assert.Equal("", Marked()); // already while it runs
        await Ui.Click(conflict, "Overwrite");
        await Ui.Until(() => test.Main.Operations.Active.Count == 0, "the end of copying");
        Assert.True(File.Exists(test.Temp[@"right\beta.jpg"]));
        await left.RefreshAsync();
        Assert.Equal("", Marked());

        // Dropped files lose their marks, others keep them.
        left.Mark(i => i.Extension == "txt", true);
        await test.Main.TransferAsync([test.Temp[@"left\gamma.txt"]], test.Temp["right"], move: false, askFirst: false);
        Assert.Equal("alpha.txt", Marked());
    });

    [Fact]
    public Task A_click_on_an_unmarked_file_unmarks_the_others() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        FilePanel panel = test.Main.Left_;
        FileListView list = panel.List;
        int Row(string name) => panel.Tab.View.ToList().FindIndex(i => i.Name == name);
        string Marked() => string.Join(' ', panel.Tab.View.Where(i => i.IsSelected).Select(i => i.Name));
        void MarkTwo() => panel.Mark(i => i.Name is "sub" or "alpha.txt", true, includeDirectories: true);

        // On a marked one all stay, for dragging them.
        MarkTwo();
        list.Press(Row("alpha.txt"), ModifierKeys.None);
        Assert.Equal(("sub alpha.txt", "alpha.txt"), (Marked(), panel.Current?.Name));

        // What is clicked only gets the cursor, so the next command or dragging takes that file alone.
        list.Press(Row("beta.jpg"), ModifierKeys.None);
        Assert.Equal(("", "beta.jpg"), (Marked(), panel.Current?.Name));
        Assert.Contains("files: 0 of", panel.Status.Text);
        Assert.Equal(["beta.jpg"], panel.SelectedOrCurrent().Select(i => i.Name));

        // Also when the cursor is there already, and on "..".
        MarkTwo();
        list.Press(Row("beta.jpg"), ModifierKeys.None);
        Assert.Equal("", Marked());
        MarkTwo();
        Assert.True(panel.Tab.View[0].IsParent);
        list.Press(0, ModifierKeys.None);
        Assert.Equal("", Marked());

        // Ctrl and Shift add to the marks.
        MarkTwo();
        list.Press(Row("beta.jpg"), ModifierKeys.Control);
        Assert.Equal("sub alpha.txt beta.jpg", Marked());
        list.Press(Row("alpha.txt"), ModifierKeys.Control);
        Assert.Equal("sub beta.jpg", Marked());
        list.Press(Row("gamma.txt"), ModifierKeys.Shift);
        Assert.Contains("alpha.txt", Marked());
        Assert.Contains("gamma.txt", Marked());
    });

    [Fact]
    public Task Copy_create_rename_and_delete() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        MainWindow main = test.Main;
        main.Active.SelectName("alpha.txt");
        await test.Press("F5");
        CopyDialog copy = await Ui.Window<CopyDialog>();
        Assert.Equal(test.Temp[@"right\*.*"], Ui.All<TextBox>(copy).First().Text);
        await Ui.Shot(copy, "copy");
        await Ui.Click(copy, "Copy");
        await Ui.Until(() => test.RightNames.Contains("alpha.txt"), "the copied file");

        // Same again, now with a conflict.
        File.WriteAllText(test.Temp[@"left\alpha.txt"], "newer alpha");
        await test.Press("F5");
        await Ui.Click(await Ui.Window<CopyDialog>(), "Copy");
        ConflictDialog conflict = await Ui.Window<ConflictDialog>();
        await Ui.Shot(conflict, "conflict");
        await Ui.Click(conflict, "Overwrite");
        await Ui.Until(() => Ui.Text(test.Temp[@"right\alpha.txt"]) == "newer alpha", "the overwritten file");

        await test.Press("F7");
        InputDialog input = await Ui.Window<InputDialog>();
        Ui.All<TextBox>(input).First().Text = @"new\deep";
        await Ui.Click(input, "OK");
        await Ui.Until(() => test.LeftNames.Contains("new") && main.Active.Current!.Name == "new", "the new directory under the cursor");
        Assert.True(Directory.Exists(test.Temp[@"left\new\deep"]));

        main.Active.SelectName("beta.jpg");
        await main.Active.RenameAsync(main.Active.Current!, "renamed.jpg");
        Assert.Equal("renamed.jpg", main.Active.Current!.Name);

        // F6 to a new name in the same directory moves the cursor along.
        await test.Press("F6");
        CopyDialog move = await Ui.Window<CopyDialog>();
        Ui.All<TextBox>(move).First().Text = test.Temp[@"left\moved.jpg"];
        await Ui.Click(move, "Move");
        await Ui.Until(() => main.Active.Current?.Name == "moved.jpg", "the moved file under the cursor");

        await test.Press("Shift+Del"); // permanent, so nothing ends up in the real recycle bin
        MessageDialog question = await Ui.Window<MessageDialog>();
        Assert.Contains("Permanently", Ui.All<TextBlock>(question).First(t => t.Text.Contains("moved.jpg")).Text);
        await Ui.Shot(question, "delete");
        await Ui.Click(question, "Delete");
        await Ui.Until(() => !test.LeftNames.Contains("moved.jpg"), "the deletion");
    });

    /// <summary>The watcher sees a new or renamed file as well, and its refresh cancels the one that was to put the cursor there.</summary>
    [Fact]
    public Task The_cursor_finds_a_new_name_also_when_another_refresh_comes_in_between() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        MainWindow main = test.Main;
        FilePanel panel = main.Active;
        panel.ListDirectory = (path, ct) => { ct.WaitHandle.WaitOne(50); ct.ThrowIfCancellationRequested(); return ListingService.List(path, ct); };

        await test.Press("F7");
        InputDialog input = await Ui.Window<InputDialog>();
        Ui.All<TextBox>(input).First().Text = "new";
        await Ui.Click(input, "OK");
        await Disturb(() => Directory.Exists(test.Temp[@"left\new"]));
        await Ui.Until(() => panel.Current?.Name == "new", "the new directory under the cursor");

        panel.SelectName("beta.jpg");
        Task rename = panel.RenameAsync(panel.Current!, "renamed.jpg");
        await Disturb(() => rename.IsCompleted);
        await Ui.Until(() => panel.Current?.Name == "renamed.jpg", "the renamed file under the cursor");

        await test.Press("F6");
        CopyDialog move = await Ui.Window<CopyDialog>();
        Ui.All<TextBox>(move).First().Text = test.Temp[@"left\a moved.jpg"];
        await Ui.Click(move, "Move");
        await Disturb(() => File.Exists(test.Temp[@"left\a moved.jpg"]));
        await Ui.Until(() => panel.Current?.Name == "a moved.jpg", "the moved file under the cursor");

        // Whoever moves the cursor before that wants it there.
        Task refresh = panel.RefreshAsync("new");
        panel.SelectName("alpha.txt");
        await refresh;
        Assert.Equal("alpha.txt", panel.Current?.Name);

        // Every refresh is cancelled by the next one, until some time after the change.
        async Task Disturb(Func<bool> done)
        {
            for (long end = long.MaxValue, limit = Environment.TickCount64 + 10000; Environment.TickCount64 < Math.Min(end, limit);)
            {
                if (end == long.MaxValue && done()) end = Environment.TickCount64 + 400;
                _ = panel.RefreshAsync();
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
        }
    });

    [Fact]
    public Task Outside_changes_appear_also_after_the_settings_changed() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        test.Temp.File(@"left\outside.txt");
        await Ui.Until(() => test.LeftNames.Contains("outside.txt"), "a file from outside");
        AppSettings settings = test.Main.Settings.Clone();
        settings.Colors.Foreground = "#123456";
        settings.HorizontalPanels = true;
        test.Main.ReplaceSettings(settings);
        await Ui.Shot(test.Main, "horizontal");
        test.Temp.File(@"left\outside2.txt");
        await Ui.Until(() => test.LeftNames.Contains("outside2.txt"), "a file after applying the settings");
        Assert.Contains("#123456", File.ReadAllText(test.Temp[@"config\settings.json"]));
    });

    [Fact]
    public Task Zip_files_work_like_directories() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Files(temp);
            using ZipArchive zip = ZipFile.Open(temp[@"left\pack.zip"], ZipArchiveMode.Create);
            using (var writer = new StreamWriter(zip.CreateEntry("docs/readme.txt").Open())) writer.Write("from zip");
            using (var writer = new StreamWriter(zip.CreateEntry("top.txt").Open())) writer.Write("top");
        });
        MainWindow main = test.Main;
        main.Active.SelectName("pack.zip");
        test.Key(Key.Enter);
        await Ui.Until(() => main.Active.IsArchive, "opening the archive");
        Assert.Equal(["docs", "top.txt"], test.LeftNames);
        main.Active.Mark(_ => true, true, includeDirectories: true);
        await test.Press("F5");
        await Ui.Click(await Ui.Window<ExtractDialog>(), "Extract");
        await Ui.Until(() => File.Exists(test.Temp[@"right\docs\readme.txt"]) && test.RightNames.Contains("top.txt"), "the extracted files");
        Assert.Equal("from zip", File.ReadAllText(test.Temp[@"right\docs\readme.txt"]));
        main.Active.Mark(_ => true, false, includeDirectories: true);

        // Copy into the archive from the other side.
        test.Key(Key.Tab);
        main.Active.SelectName("other.txt");
        await test.Press("F5");
        await Ui.Click(await Ui.Window<CopyDialog>(), "Copy");
        await Ui.Until(() => test.LeftNames.Contains("other.txt"), "the file added to the archive");

        test.Key(Key.Tab);
        main.Active.SelectName("top.txt");
        await test.Press("F8");
        await Ui.Click(await Ui.Window<MessageDialog>(), "Delete");
        await Ui.Until(() => !test.LeftNames.Contains("top.txt"), "the file deleted from the archive");
        test.Key(Key.Back);
        await Ui.Until(() => !main.Active.IsArchive, "leaving the archive");
        Assert.Equal("pack.zip", main.Active.Current!.Name);
    });

    [Fact]
    public Task Tabs_survive_a_restart() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        MainWindow main = test.Main;
        main.Active.SelectName("sub");
        await test.Press("Ctrl+Up");
        await Ui.Until(() => main.Active.Tab.Path.EndsWith("sub") && main.Active.Tab.Listing is not null, "the new tab");
        int count = main.Left_.Tabs.Count;
        await test.Press("Ctrl+T");
        await test.Press("Ctrl+W");
        Assert.Equal(count, main.Left_.Tabs.Count);
        await Ui.Until(() => main.Active.Tab.Listing is not null, "the tab to load");
        main.Left_.SortBy(SortField.Size);
        string expected = main.Left_.Tab.Path;
        main.Close();
        await test.ShowAsync(new SettingsStore(test.Temp["config"]), []);
        Assert.Equal(count, test.Main.Left_.Tabs.Count);
        Assert.Equal(expected, test.Main.Left_.Tab.Path);
        Assert.Equal(SortField.Size, test.Main.Left_.Tab.Sort.Field);
    });

    [Fact]
    public Task An_order_chosen_while_a_drive_still_loads_counts() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        FilePanel panel = test.Main.Left_;
        panel.SortBy(SortField.Date);
        using var answer = new ManualResetEventSlim();
        FileItem Entry(string name, int day) => new() { Name = name, FullPath = @"Q:\" + name, Attributes = FileAttributes.Directory, ModifiedUtcTicks = new DateTime(2026, 1, day).Ticks };
        panel.ListPlace = (path, _, _) => { answer.Wait(5000); return new Listing(path, LocationKind.Disk, [Entry("b", 3), Entry("a", 1), Entry("c", 2)]); };
        Task opened = panel.NavigateAsync(@"Q:\");
        panel.SortBy(SortField.Name);
        answer.Set();
        await opened;
        Assert.Equal(["a", "b", "c"], test.LeftNames);
    });

    [Fact]
    public Task Command_line_and_scripts() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Files(temp);
            temp.File(@"config\scripts\demo.ps1", """
                # name: Demo
                param($first)
                $panel = Get-AcPanel
                Select-AcItem 'beta.jpg','sub'
                Set-AcPath $panel.Path -Side Right
                Write-Output "arg=$first items=$($panel.Items.Count)"
                """);
        });
        MainWindow main = test.Main;
        main.CommandLine.Text = "echo hello from cmd & dir /b";
        test.Key(Key.Enter);
        await Ui.Until(() => main.ConsoleText.Text.Contains("hello from cmd") && main.ConsoleText.Text.Contains("alpha.txt"), "the output of the command");
        await Ui.Shot(main, "console");
        await Ui.Until(() => main.ConsoleStop.Visibility != Visibility.Visible, "the end of the command");
        main.CommandLine.Text = "cd sub";
        test.Key(Key.Enter);
        await Ui.Until(() => main.Active.Tab.Path.EndsWith("sub"), "cd");
        await main.Active.NavigateAsync(test.Temp["left"]);

        await main.RunCommandAsync("script:demo", "%Ds");
        await Ui.Until(() => main.ConsoleText.Text.Contains("items=4"), "the output of the script");
        Assert.Contains("arg=" + test.Temp["left"], main.ConsoleText.Text);
        Assert.Equal(["sub", "beta.jpg"], main.Left_.SelectedOrCurrent().Select(i => i.Name));
        Assert.Equal(test.Temp["left"], main.Right_.Tab.Path);
    });

    [Fact]
    public Task Earlier_commands_come_back_with_the_arrows_and_the_button() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        MainWindow main = test.Main;
        TextBox line = main.CommandLine;
        void Press(Key key) => Ui.Key(line, key);
        Assert.StartsWith("Command history  (Alt+F8", (string)main.CommandHistoryButton.ToolTip);

        line.Focus();
        Press(Key.Up); // there is nothing yet
        Assert.False(line.IsKeyboardFocused);
        foreach (string directory in new[] { "sub", ".." })
        {
            line.Focus();
            line.Text = "cd " + directory;
            Press(Key.Enter);
            await Ui.Until(() => main.Active.Tab.Path.EndsWith("sub") == (directory == "sub"), "cd " + directory);
        }
        line.Focus();
        line.Text = "typ";
        var seen = new List<string>();
        foreach (Key key in new[] { Key.Up, Key.Up, Key.Up, Key.Down, Key.Down }) { Press(key); seen.Add(line.Text); }
        Assert.Equal(["cd ..", "cd sub", "cd sub", "cd ..", "typ"], seen);
        Press(Key.Up);
        line.Text += "x"; // a changed command is a new one
        Press(Key.Up);
        Assert.Equal("cd ..", line.Text);
        Press(Key.Down);
        Assert.Equal(("cd ..x", true), (line.Text, line.IsKeyboardFocused));
        Press(Key.Down);
        Assert.Equal(("cd ..x", false), (line.Text, line.IsKeyboardFocused));

        await Ui.Post(() => main.CommandHistoryButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)));
        var picker = await Ui.Window<PickerDialog>();
        TextBox filter = Ui.All<TextBox>(picker).First();
        filter.Text = "sub";
        Ui.Key(filter, Key.Enter);
        await Ui.Until(() => line.Text == "cd sub", "the chosen command");
        Assert.Equal(["cd ..", "cd sub"], main.Session.CommandHistory);
    });

    [Fact]
    public Task Tabs_are_closed_with_their_button_and_their_menu() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        AlesteCommander.Panels.FilePanel panel = test.Main.Right_;
        Border Tab(int index) => (Border)panel.TabStrip.Children[index];
        Button? Close(int index) => ((Panel)Tab(index).Child).Children.OfType<Button>().SingleOrDefault();
        await test.Main.RunCommandAsync("cm_FocusSwap");
        await test.Main.RunCommandAsync("cm_CloseAllTabs"); // the one of the home directory
        Assert.Null(Close(0)); // the last one stays
        Assert.Null(Tab(0).ContextMenu);

        foreach (string name in new[] { "b", "c", "d" }) { test.Temp.Dir(name); panel.NewTab(test.Temp[name]); await Ui.Until(() => panel.Tab.Listing is not null, name); }
        await Ui.Shot(test.Main, "tabs");
        Close(1)!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(["right", "c", "d"], panel.Tabs.Select(t => PathUtil.FileName(t.Path)));
        Assert.Equal((test.Temp["d"], panel), (panel.Tab.Path, test.Main.Active));

        var others = (MenuItem)Tab(1).ContextMenu.Items[1];
        Assert.Equal("Close the other tabs", others.Header);
        others.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(["c"], panel.Tabs.Select(t => PathUtil.FileName(t.Path)));
        Assert.Same(panel.Tabs[0], panel.Tab);
        Assert.Single(panel.TabStrip.Children);
    });

    [Fact]
    public Task Matching_files_are_marked_in_the_other_panel() => ui.Run(async () =>
    {
        await using var test = new TestWindow();
        Files(test.Temp);
        foreach (string name in new[] { "alpha.txt", "alpha.jpg", "alpha_2.txt", "zeta.txt" }) test.Temp.File(@"right\" + name, name);
        var store = new SettingsStore(test.Temp["config"]);
        store.Save(AppSettings.CreateDefault());
        await test.ShowAsync(store, [test.Temp["left"], test.Temp["right"]]);
        MainWindow main = test.Main;
        main.Left_.SelectName("alpha.txt");
        string Marked(FilePanel panel) => string.Join(" ", panel.Tab.View.Where(i => i.IsSelected).Select(i => i.Name).Order(StringComparer.Ordinal));

        await Ui.Post(() => _ = main.RunCommandAsync("cm_CompareNames"));
        var window = await Ui.Window<CompareNamesWindow>();
        RadioButton Choice(string text) => Ui.All<RadioButton>(window).First(r => (string)r.Content == text);
        bool Says(string text) => Ui.All<TextBlock>(window).Any(t => t.Text == text);
        Assert.True(Choice("Exact").IsChecked);
        await Ui.Until(() => Says("1 of 5 in the other panel"), "the exact match");
        Choice("Exact except extension").IsChecked = true;
        await Ui.Until(() => Says("2 of 5 in the other panel"), "the match with another extension");
        await Ui.Shot(window, "compare-names");
        Choice("Loose").IsChecked = true;
        await Ui.Until(() => Says("3 of 5 in the other panel"), "the loose matches");
        await Ui.Click(window, "Mark");
        await Ui.Until(() => main.Active == main.Right_, "the other panel");
        Assert.Equal("alpha.jpg alpha.txt alpha_2.txt", Marked(main.Right_));
        Assert.Equal("", Marked(main.Left_));
    });

    /// <summary>A 40 x 20 picture that is red in its first 10 x 10 pixels and blue elsewhere.</summary>
    private static string Picture(TempDirectory temp, string name, ushort orientation = 1)
    {
        var pixels = new byte[40 * 20 * 4];
        for (int y = 0; y < 20; y++)
            for (int x = 0; x < 40; x++)
                (pixels[(y * 40 + x) * 4], pixels[(y * 40 + x) * 4 + 2]) = x < 10 && y < 10 ? ((byte)0, (byte)255) : ((byte)255, (byte)0);
        BitmapSource bitmap = BitmapSource.Create(40, 20, 96, 96, PixelFormats.Bgr32, null, pixels, 160);
        BitmapEncoder encoder = Path.GetExtension(name) switch
        {
            ".jpg" => new JpegBitmapEncoder { QualityLevel = 100 }, ".png" => new PngBitmapEncoder(), ".gif" => new GifBitmapEncoder(), ".tif" => new TiffBitmapEncoder(), _ => new BmpBitmapEncoder(),
        };
        BitmapMetadata? meta = null;
        if (orientation != 1) (meta = new BitmapMetadata("jpg")).SetQuery("/app1/ifd/{ushort=274}", orientation);
        encoder.Frames.Add(BitmapFrame.Create(bitmap, null, meta, null));
        string path = temp[name];
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }

    [Fact]
    public Task Photos_are_shown_upright() => ui.Run(() =>
    {
        using var temp = new TempDirectory();
        // Corner of the first stored pixel for the EXIF orientations 1 to 8: right, bottom.
        (bool, bool)[] corners = [(false, false), (true, false), (true, true), (false, true), (false, false), (true, false), (true, true), (false, true)];
        for (ushort orientation = 1; orientation <= 8; orientation++)
        {
            BitmapSource? bitmap = ViewerControl.LoadImage(Picture(temp, $"{orientation}.jpg", orientation)).Image;
            Assert.Equal(orientation >= 5 ? (20, 40) : (40, 20), (bitmap!.PixelWidth, bitmap.PixelHeight));
            var converted = new FormatConvertedBitmap(bitmap!, PixelFormats.Bgr32, null, 0);
            bool IsRed(int x, int y)
            {
                var pixel = new byte[4];
                converted.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
                return pixel[2] > 128;
            }
            int right = converted.PixelWidth - 4, bottom = converted.PixelHeight - 4;
            var red = new[] { (false, false), (true, false), (true, true), (false, true) }.Where(c => IsRed(c.Item1 ? right : 3, c.Item2 ? bottom : 3)).ToList();
            Assert.True(red.SequenceEqual([corners[orientation - 1]]), $"orientation {orientation}: {string.Join(", ", red)}");
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task Raw_files_show_the_picture_of_the_camera() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        byte[] jpeg = File.ReadAllBytes(Picture(test.Temp, "1.jpg"));
        // A TIFF header that says: turned by 90 degrees.
        byte[] head = [.. "II"u8, 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0];
        string path = test.Temp["photo.nef"];
        File.WriteAllBytes(path, [.. head, .. jpeg, .. new byte[5000]]);
        var (image, isPreview) = ViewerControl.LoadImage(path);
        Assert.Equal((20, 40, true), (image!.PixelWidth, image.PixelHeight, isPreview));
        var viewer = new ViewerWindow(test.Main, [path], 0) { Left = -20000, Top = -20000, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
        viewer.Show();
        ViewerControl control = Ui.All<ViewerControl>(viewer).Single();
        await Ui.Until(() => control.IsImage, "the picture");
        await Ui.Until(() => Ui.All<TextBlock>(control).Any(t => t.Text.Contains("20 × 40    picture of the camera")), "the size of the picture");
        control.HandleKey(Key.Multiply, 0); // asks Windows for more, which this file does not have
        await Ui.Until(() => Ui.All<TextBlock>(control).Any(t => t.Text.Contains("picture of the camera    100 %")), "the end of the search for details");
        viewer.Close();
    });

    [Fact]
    public Task Compare_window_shows_and_copies_differences() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            string code = string.Concat(Enumerable.Range(1, 200).Select(i => $"line {i}: value = {i * 7};\r\n"));
            temp.File(@"left\a.cs", code.Replace("line 12: value", "line 12: count").Replace("line 20:", "only left\r\nline 20:"));
            temp.File(@"right\a.cs", code.Replace("line 25:", "\tonly right\r\n\tand this\r\nline 25:").Replace("line 150: value = 1050", "line 150: value = 1051"));
        });
        test.Main.Right_.SelectName("a.cs"); // the other panel has a file with the same name
        test.Main.SetActive(test.Main.Right_); // the left file stays on the left
        await test.Main.RunCommandAsync("cm_CompareContents");
        CompareWindow window = await Ui.Window<CompareWindow>();
        await Ui.Until(() => window.Model.Content is not null && !window.Model.IsBusy, "the comparison");
        Assert.Equal((test.Temp[@"left\a.cs"], "Difference 1 of 4"), (window.Model.LeftPath, window.Model.Status));
        await Ui.Shot(window, "compare");
        CompareView view = Ui.All<CompareView>(window).Single();
        window.Model.LastCommand.Execute();
        Assert.True(view.Top > 100);
        window.Model.CopyLeftCommand.Execute();
        await Ui.Until(() => window.Model.Status == "Difference 3 of 3", "the next comparison");
        window.Model.SaveCommand.Execute();
        Assert.Contains("line 150: value = 1051", File.ReadAllText(test.Temp[@"left\a.cs"]));
        window.Close();
    });

    [Fact]
    public Task Viewer_shows_steps_through_and_zooms_images() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        string[] files = [Picture(test.Temp, "1.jpg"), test.Temp.File("2.txt", "text"), Picture(test.Temp, "3.png"), Picture(test.Temp, "4.gif"), Picture(test.Temp, "5.bmp"), Picture(test.Temp, "6.tif")];
        var window = new ViewerWindow(test.Main, files, 0) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false };
        window.Show();
        ViewerControl? viewer = null;
        Task Shown(string name) => Ui.Until(() => (viewer = Ui.All<ViewerControl>(window).FirstOrDefault()) is { IsImage: true } v && v.Path.EndsWith(name) && window.Title.StartsWith(name), name);
        await Shown("1.jpg");
        foreach (string next in new[] { "3.png", "4.gif", "5.bmp", "6.tif", "1.jpg" }) // not the text file
        {
            Ui.Key(window, Key.Space);
            await Shown(next);
        }
        Ui.Key(window, Key.Back);
        await Shown("6.tif");

        Assert.Equal(1, viewer!.ImageScale); // small images are not enlarged
        ScrollViewer scroll = Ui.All<ScrollViewer>(viewer).First(s => s.Content is Image);
        for (int i = 0; i < 3; i++) scroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
        Assert.Equal(Math.Pow(1.15, 3), viewer.ImageScale, 6);
        (window.Width, window.Height) = (300, 200);
        for (int i = 0; i < 20; i++) viewer.HandleKey(Key.Add, 0);
        await Ui.Until(() => scroll.ScrollableWidth > 0, "an image larger than the window");
        viewer.HandleKey(Key.F, 0);
        Assert.Equal(1, viewer.ImageScale);
        window.Close();
    });

    [Fact]
    public Task Home_and_End_go_to_the_first_and_the_last_image() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        string[] files = [test.Temp.File("0.txt", "text"), Picture(test.Temp, "1.jpg"), Picture(test.Temp, "2.png"), Picture(test.Temp, "3.gif"), test.Temp.File("4.txt", "text")];
        ViewerWindow window = Open(2);
        ViewerControl viewer = Ui.All<ViewerControl>(window).Single();
        Task Shown(string name) => Ui.Until(() => viewer.IsImage && viewer.Path.EndsWith(name) && window.Title.StartsWith(name) && viewer.Status.StartsWith(name), name);
        await Shown("2.png");
        Ui.Key(window, Key.End);
        await Shown("3.gif"); // not the text behind it
        viewer.HandleKey(Key.Add, 0);
        double scale = viewer.ImageScale;
        Ui.Key(window, Key.End);
        await Ui.Post(() => { });
        Assert.Equal((scale, "3.gif – Viewer  [4/5]"), (viewer.ImageScale, window.Title)); // it is there already
        Ui.Key(window, Key.Home);
        await Shown("1.jpg");
        Ui.Key(window, Key.Right);
        await Shown("2.png");
        window.Close();

        // In a text, the keys still go to its beginning and end.
        window = Open(0);
        viewer = Ui.All<ViewerControl>(window).Single();
        await Ui.Until(() => viewer.Status.StartsWith("0.txt"), "the text");
        Assert.False(window.HandleKey(Key.End, 0));
        Assert.StartsWith("0.txt", window.Title);
        window.Close();

        ViewerWindow Open(int index)
        {
            var opened = new ViewerWindow(test.Main, files, index) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false };
            opened.Show();
            return opened;
        }
    });

    /// <summary>Deletes for good here, so that the tests do not fill the real recycle bin.</summary>
    [Fact]
    public Task Del_in_the_viewer_deletes_the_image_and_shows_the_next() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            foreach (string name in new[] { @"left\1.jpg", @"left\3.png", @"left\5.gif", @"left\6.bmp" }) Picture(temp, name);
            temp.File(@"left\2.txt", "text");
            temp.File(@"left\4.jpg", "damaged");
        }, settings => settings.Behavior.UseRecycleBin = false);
        test.Main.Left_.SelectName("3.png");
        await test.Press("F3");
        ViewerWindow window = await Ui.Window<ViewerWindow>();
        ViewerControl viewer = Ui.All<ViewerControl>(window).Single();
        Task Shown(string title, bool isImage = true) => Ui.Until(() => window.Title == title && viewer.IsImage == isImage && viewer.Status.StartsWith(title[..5]), title);
        async Task<string> Delete(string button)
        {
            await Ui.Post(() => Ui.Key(window, Key.Delete));
            MessageDialog question = await Ui.Window<MessageDialog>();
            string text = Ui.All<TextBlock>(question).First().Text;
            Assert.Same(window, question.Owner);
            await Ui.Click(question, button);
            await Ui.Until(() => !Application.Current.Windows.OfType<MessageDialog>().Any(), "the answer");
            return text;
        }
        await Shown("3.png – Viewer  [3/6]");
        Ui.Key(window, Key.Delete, repeated: true); // held down since the last one
        Assert.Contains("\"3.png\"", await Delete("Cancel"));
        Assert.Equal((6, "3.png – Viewer  [3/6]"), (Directory.GetFiles(test.Temp["left"]).Length, window.Title));

        await Delete("Delete");
        await Shown("4.jpg – Viewer  [3/5]", isImage: false); // damaged, and deleted all the same
        await Ui.Until(() => !test.LeftNames.Contains("3.png"), "the panel to follow");
        await Delete("Delete");
        await Shown("5.gif – Viewer  [3/4]");
        Ui.Key(window, Key.Right);
        await Shown("6.bmp – Viewer  [4/4]");
        await Delete("Delete");
        await Shown("1.jpg – Viewer  [1/3]"); // from the end to the beginning, as when stepping

        // Shift+Del does the opposite of the setting.
        Task<bool> bin = null!;
        await Ui.Post(() => bin = window.Delete!(window, test.Temp[@"left\1.jpg"], true));
        MessageDialog other = await Ui.Window<MessageDialog>();
        Assert.Contains("recycle bin", Ui.All<TextBlock>(other).First().Text);
        await Ui.Click(other, "Cancel");
        Assert.False(await bin);

        // A text is not deleted.
        Ui.Key(window, Key.N);
        await Shown("5.gif – Viewer  [3/3]");
        await Delete("Delete");
        await Shown("1.jpg – Viewer  [1/2]");
        await Delete("Delete");
        await Ui.Until(() => !Application.Current.Windows.OfType<ViewerWindow>().Any(), "the viewer to close behind the last image");
        Assert.Equal([test.Temp[@"left\2.txt"]], Directory.GetFiles(test.Temp["left"]));
        test.Main.Left_.SelectName("2.txt");
        await test.Press("F3");
        window = await Ui.Window<ViewerWindow>();
        await Ui.Until(() => Ui.All<ViewerControl>(window).Single().Status.StartsWith("2.txt"), "the text");
        await Ui.Post(() => Ui.Key(window, Key.Delete));
        await Task.Delay(100);
        Assert.Empty(Application.Current.Windows.OfType<MessageDialog>());
        window.Close();
    });

    [Fact]
    public Task F1_lists_the_keys_for_what_the_viewer_shows() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        string[] files = [Picture(test.Temp, "1.jpg"), Picture(test.Temp, "2.png"), test.Temp.File("3.txt", "text"), test.Temp.File("4.md", "# Title")];
        var window = new ViewerWindow(test.Main, files, 0) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false };
        window.Show();
        ViewerControl viewer = Ui.All<ViewerControl>(window).Single();
        Task Shown(string name, ViewerPart part) => Ui.Until(() => window.Title.StartsWith(name) && viewer.Part == part && viewer.Status.StartsWith(name), name);
        string[] Keys() => [.. window.Keys.Select(k => k.Action)];
        void Choose(string action)
        {
            ViewerKey key = window.Keys.Single(k => k.Action == action);
            Assert.True(window.HandleKey(key.Key, key.Modifiers));
        }
        await Shown("1.jpg", ViewerPart.Image);
        // Not by a key press, which counts the keys that somebody really holds down. The list closes when another program comes to the front.
        PickerDialog? list = null;
        for (int i = 0; i < 10 && list is null; i++)
        {
            await Ui.Post(() => window.HandleKey(Key.F1, 0));
            await Task.Delay(100);
            list = Application.Current.Windows.OfType<PickerDialog>().FirstOrDefault();
        }
        Assert.Equal(Keys(), Ui.All<ListBox>(list!).Single().Items.Cast<FrameworkElement>().Select(row => ((PickerItem)row.Tag).Title));
        TextBox filter = Ui.All<TextBox>(list!).First();
        filter.Text = "next image";
        await Ui.Post(() => Ui.Key(filter, Key.Enter));
        string[] keys = Keys();
        Assert.Contains("Fit the image into the window", keys);
        // Neither what belongs to texts, nor what cannot be done with this file.
        Assert.Empty(keys.Intersect(["Wrap lines", "Find", "Delete the image", "Back to the file with the link"]));
        await Shown("2.png", ViewerPart.Image);
        double scale = viewer.ImageScale;
        Choose("Zoom in");
        await Ui.Until(() => viewer.ImageScale > scale, "the larger image");

        Choose("Previous image");
        await Shown("1.jpg", ViewerPart.Image);
        Choose("Last image");
        await Shown("2.png", ViewerPart.Image);
        Choose("First image");
        await Shown("1.jpg", ViewerPart.Image);
        window.Close();
        window = new ViewerWindow(test.Main, files, 2) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false };
        window.Show();
        viewer = Ui.All<ViewerControl>(window).Single();
        await Shown("3.txt", ViewerPart.Text);
        Assert.DoesNotContain("wrap", viewer.Status);
        keys = Keys();
        Choose("Wrap lines");
        Assert.Contains("Read the text as OEM", keys);
        Assert.DoesNotContain("Next image", keys);
        await Ui.Until(() => viewer.Status.Contains("wrap"), "wrapped lines");
        Choose("Find next");
        await Ui.Until(() => Ui.All<TextBox>(viewer).Any(t => t.IsVisible), "the search field");
        Choose("Next file");
        await Shown("4.md", ViewerPart.Markdown);
        Assert.Contains("Zoom in", Keys());

        // Whatever the list names is a key. Left out: what asks, closes, changes the clipboard, or was pressed above.
        foreach (var (index, part) in new[] { (0, ViewerPart.Image), (2, ViewerPart.Text), (3, ViewerPart.Markdown) })
        {
            window.Close();
            window = new ViewerWindow(test.Main, files, index) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false };
            window.Show();
            viewer = Ui.All<ViewerControl>(window).Single();
            await Shown(Path.GetFileName(files[index]), part);
            foreach (ViewerKey key in ViewerKey.All.Where(k => (k.For & part) != 0 && k.Key is not (Key.N or Key.P or Key.Right or Key.Left or Key.Home or Key.End or Key.G or Key.C or Key.Escape or Key.F11 or Key.Delete or Key.Back)))
            {
                Assert.True(window.HandleKey(key.Key, key.Modifiers), $"{part}: {key.Keys}");
                await viewer.OpenAsync(files[index]); // some keys change what is shown
                Assert.Equal(part, viewer.Part);
            }
        }
        window.Close();
    });

    [Fact]
    public Task Copies_from_an_archive_cannot_be_deleted_in_the_viewer() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Run.Ok(new PackOperation([Picture(temp, "1.jpg")], temp["photos.zip"], "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        });
        await test.Main.Left_.NavigateAsync(test.Temp["photos.zip"]);
        test.Main.Left_.SelectName("1.jpg");
        await test.Press("F3");
        ViewerWindow window = await Ui.Window<ViewerWindow>();
        await Ui.Until(() => Ui.All<ViewerControl>(window).Single().IsImage, "the image");
        Assert.Null(window.Delete);
        await Ui.Post(() => Ui.Key(window, Key.Delete));
        await Task.Delay(100);
        Assert.Empty(Application.Current.Windows.OfType<MessageDialog>());
        window.Close();
    });

    [Fact]
    public Task Marking_by_mask_offers_the_search_templates() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files, settings =>
        {
            settings.SearchTemplates.Add(new() { Name = "Letters", Masks = "gamma" });
            settings.SearchTemplates.Add(new() { Name = "letters", Masks = "alpha" });
        });
        FilePanel panel = test.Main.Left_;
        string[] Marked() => [.. panel.SelectedOrCurrent().Select(i => i.Name)];
        async Task<(MaskDialog Dialog, TextBox Mask, ListBox Templates)> Open(string key)
        {
            await test.Press(key);
            MaskDialog dialog = await Ui.Window<MaskDialog>();
            return (dialog, Ui.All<TextBox>(dialog).First(), Ui.All<ListBox>(dialog).Single());
        }
        async Task Accept(MaskDialog dialog)
        {
            await Ui.Click(dialog, "OK");
            await Ui.Until(() => !Application.Current.Windows.OfType<MaskDialog>().Any(), "the dialog to close");
        }
        panel.SelectName("sub");
        var (dialog, mask, templates) = await Open("Num+");
        await Ui.Shot(dialog, "mark");
        Assert.Equal(("*.*", -1), (mask.Text, templates.SelectedIndex));
        Assert.Equal(["Not older than 1 hour", "Not older than 1 day", "Letters", "letters"], templates.Items.Cast<string>());
        templates.SelectedIndex = 3;
        Assert.Equal((">letters", 3), (mask.Text, templates.SelectedIndex));
        await Ui.Shot(dialog, "mark-template");
        await Accept(dialog);
        await Ui.Until(() => Marked() is ["alpha.txt"], "the file of the template");

        // Whoever goes on typing leaves the template.
        (dialog, mask, templates) = await Open("Num+");
        Assert.Equal("*.*", mask.Text); // templates are not among the earlier masks
        templates.SelectedIndex = 0;
        mask.Text = "*.jpg";
        Assert.Equal(-1, templates.SelectedIndex);
        await Accept(dialog);
        await Ui.Until(() => Marked() is ["alpha.txt", "beta.jpg"], "the file of the mask");

        // A double click needs no OK.
        (dialog, mask, templates) = await Open("Num-");
        templates.SelectedIndex = 3;
        templates.UpdateLayout();
        var row = (ListBoxItem)templates.ItemContainerGenerator.ContainerFromIndex(3);
        row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        templates.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent, Source = row });
        await Ui.Until(() => !Application.Current.Windows.OfType<MaskDialog>().Any(), "the dialog to close");
        await Ui.Until(() => Marked() is ["beta.jpg"], "the mark that is left");

        test.Main.Settings.SearchTemplates.Clear();
        (dialog, _, templates) = await Open("Num+");
        Assert.False(templates.IsVisible);
        dialog.Close();
    });

    /// <summary>The repetitions of a held key come faster than large images can be loaded. Each image must be seen nevertheless.</summary>
    [Fact]
    public Task Viewer_shows_every_image_while_a_key_is_held() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        const int count = 6;
        string[] files = Enumerable.Range(0, count).Select(i => LargePicture(test.Temp, $"{i}.jpg", 3000 + i)).ToArray();
        var window = new ViewerWindow(test.Main, files, 0) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false };
        window.Show();
        ViewerControl viewer = Ui.All<ViewerControl>(window).Single();
        Image image = Ui.All<Image>(viewer).FirstOrDefault() ?? (Image)Ui.All<ScrollViewer>(viewer).First(s => s.Content is Image).Content;
        int Shown() => image.Source is BitmapSource bitmap ? bitmap.PixelWidth - 3000 : -1;
        await Ui.Until(() => Shown() == 0, "the first image");

        foreach (var (key, step) in new[] { (Key.Right, 1), (Key.Left, count - 1) })
        {
            int start = Shown();
            var seen = new List<int> { start };
            long end = Environment.TickCount64 + 10000;
            Ui.Key(window, key);
            while (seen.Count < count && Environment.TickCount64 < end)
            {
                await Task.Delay(5);
                if (Shown() != seen[^1]) seen.Add(Shown());
                for (int i = 0; i < 4 && seen.Count < count; i++) Ui.Key(window, key, repeated: true); // no image is loaded that quickly
            }
            Assert.Equal(Enumerable.Range(0, count).Select(i => (start + i * step) % count), seen);
            await Task.Delay(300);
            Assert.Equal(seen[^1], Shown()); // stops when the key is released
        }

        // An image that was loaded ahead is read again when it has been changed.
        int changed = (Shown() + 1) % count;
        Ui.Key(window, Key.Right);
        await Ui.Until(() => Shown() == changed, "the next image");
        await Task.Delay(200);
        File.Delete(files[(changed + 1) % count]);
        LargePicture(test.Temp, $"{(changed + 1) % count}.jpg", 3100);
        Ui.Key(window, Key.Right);
        await Ui.Until(() => Shown() == 100, "the changed image");
        window.Close();
    });

    private static string LargePicture(TempDirectory temp, string name, int width)
    {
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, 2000, 96, 96, PixelFormats.Bgr32, null, new byte[width * 4 * 2000], width * 4)));
        using FileStream stream = File.Create(temp[name]);
        encoder.Save(stream);
        return temp[name];
    }

    [Fact]
    public Task Viewer_handles_text_hex_wrapping_and_search() => ui.Run(async () =>
    {
        using var temp = new TempDirectory();
        var text = new StringBuilder();
        for (int i = 0; i < 60000; i++) text.Append($"line {i} with some text äöü\r\n");
        text.Append("the needle is here");
        string path = temp.File("big.log", text.ToString());
        var view = new ByteView();
        var window = new Window { Content = view, Width = 600, Height = 400, Left = -20000, Top = 0, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            view.Open(path);
            Assert.Equal(ByteMode.Text, view.Mode);
            await Ui.Until(() => view.RowCount == 60001, "the line index");
            Assert.True(await view.FindAsync("line 41234 with", false, false, default));
            Assert.Equal("line 41234 with", view.SelectedText());
            Assert.InRange(view.Top, 41234 - view.VisibleRows, 41234);
            Assert.True(await view.FindAsync("NEEDLE", false, false, default));
            Assert.False(await view.FindAsync("NEEDLE", true, false, default));
            Assert.True(await view.FindAsync("line 41234 with", false, true, default));
            Assert.Equal("line 41234 with", view.SelectedText());
            long top = view.Top;
            view.Wrap = true;
            await Ui.Until(() => view.Top > 0, "the position after wrapping");
            Assert.InRange(view.Top, top - 5, top + 5);
            view.Mode = ByteMode.Hex;
            Assert.Equal((view.Length + 15) / 16, view.RowCount);
            view.SelectAll();
            Assert.StartsWith("6C 69 6E 65", view.SelectedText());
            view.UpdateLayout();
            string empty = temp.File("empty.txt", "");
            view.Open(empty);
            Assert.Equal(1, view.RowCount);
            view.SelectAll();
            Assert.Equal("", view.SelectedText());
            File.Delete(path); // viewing must not lock files
        }
        finally { window.Close(); view.Dispose(); }
    });

    [Theory]
    [InlineData("utf-8", false, "\n")]
    [InlineData("utf-8", true, "\r\n")]
    [InlineData("utf-16", true, "\r\n")]
    [InlineData("windows-1252", false, "\r\n")]
    public Task Editor_keeps_encoding_and_line_ends(string name, bool mark, string lineEnd) => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        Encoding encoding = name == "utf-8" ? new UTF8Encoding(mark) : CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);
        if (name == "windows-1252" && Core.Search.TextEncoding.Ansi.CodePage != 1252) return;
        string path = test.Temp[@"left\text.txt"];
        File.WriteAllText(path, $"grün{lineEnd}zwei{lineEnd}", encoding);
        await EditorWindow.OpenAsync(test.Main, path);
        EditorWindow editor = await Ui.Window<EditorWindow>();
        TextBox box = Ui.All<TextBox>(editor).Single(t => t.AcceptsReturn);
        Assert.Equal("grün\r\nzwei\r\n", box.Text);
        box.Text += "drei";
        Ui.Key(box, Key.F2);
        byte[] expected = [.. encoding.GetPreamble(), .. encoding.GetBytes($"grün{lineEnd}zwei{lineEnd}drei")];
        Assert.Equal(expected, File.ReadAllBytes(path));
        editor.Close();
    });

    [Theory]
    [InlineData("one\r\ntwo\nthree\r\n", 4)]
    [InlineData("one\ntwo\nthree\r\nfour", 4)]
    [InlineData("one\r\ntwo\rthree\r\n", 4)]
    [InlineData("one\rtwo\rthree", 3)]
    public Task Editor_changes_no_line_ends_of_other_lines(string text, int lines) => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        string path = test.Temp[@"left\text.txt"];
        File.WriteAllText(path, text);
        await EditorWindow.OpenAsync(test.Main, path);
        EditorWindow editor = await Ui.Window<EditorWindow>();
        TextBox box = Ui.All<TextBox>(editor).Single(t => t.AcceptsReturn);
        Assert.Equal(lines, box.LineCount);
        box.Select(0, 3);
        box.SelectedText = "ONE!";
        Ui.Key(box, Key.F2);
        Assert.Equal("ONE!" + text[3..], File.ReadAllText(path));
        editor.Close();
    });

    [Fact]
    public Task Tool_windows() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        MainWindow main = test.Main;
        await test.Press("Alt+F7");
        SearchWindow search = await Ui.Window<SearchWindow>();
        await search.Model.SearchAsync();
        Assert.Equal(5, search.Model.Hits.Count); // sub and four files
        await Ui.Shot(search, "search");
        await Ui.Click(search, "Show in panel");
        await Ui.Until(() => main.Active.Tab.Listing?.Kind == LocationKind.Results, "the results in the panel");
        Assert.Equal(5, test.LeftNames.Length);
        await test.Press("Ctrl+W");

        await main.Active.NavigateAsync(test.Temp["left"]);
        main.Active.Mark(i => i.Extension == "txt", true);
        await test.Press("Ctrl+M");
        MultiRenameWindow rename = await Ui.Window<MultiRenameWindow>();
        Ui.All<TextBox>(rename).First().Text = "file[C]";
        await Ui.Shot(rename, "rename");
        await Ui.Click(rename, "Rename");
        await Ui.Until(() => File.Exists(test.Temp[@"left\file2.txt"]), "the renamed files");
        await Ui.Until(() => Ui.All<Button>(rename).Any(b => b is { Content: "Undo", IsEnabled: true }), "undo");
        await Ui.Click(rename, "Undo");
        await Ui.Until(() => File.Exists(test.Temp[@"left\alpha.txt"]) && File.Exists(test.Temp[@"left\gamma.txt"]), "the old names");
        rename.Close();

        await main.RunCommandAsync("cm_SyncDirs");
        SyncWindow sync = await Ui.Window<SyncWindow>();
        await sync.Model.CompareAsync();
        await Ui.Shot(sync, "sync");
        await Ui.Click(sync, "Synchronize");
        await Ui.Click(await Ui.Window<MessageDialog>(), "Synchronize");
        await Ui.Until(() => File.Exists(test.Temp[@"right\sub\inner.txt"]) && File.Exists(test.Temp[@"left\other.txt"]), "synchronized directories");
        sync.Close();

        await test.Press("F1");
        await Ui.Shot(await Ui.Window<HelpWindow>(), "help");
    });

    [Fact]
    public Task Settings_pages_render_and_apply() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        var window = new SettingsWindow(test.Main, "") { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false };
        window.Show();
        ListBox pages = Ui.All<ListBox>(window).First(l => l.Items.Contains("Keyboard"));
        foreach (string page in pages.Items.Cast<string>().ToList())
        {
            pages.SelectedItem = page;
            await Ui.Shot(window, "settings-" + page.ToLowerInvariant());
        }
        pages.SelectedItem = "Appearance";
        window.UpdateLayout();
        CheckBox box = Ui.All<CheckBox>(window).Single(c => c.Content is "Function key buttons");
        box.IsChecked = true;
        box.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.False(test.Main.Settings.ShowFunctionKeys); // only a draft so far
        await Ui.Click(window, "OK");
        Assert.True(test.Main.Settings.ShowFunctionKeys);
        Assert.Equal(Visibility.Visible, test.Main.FunctionKeys.Visibility);
    });

    /// <summary>Takes over the settings of a Double Commander on this computer if there is one, and must start without it as well.</summary>
    [Fact]
    public Task First_start() => ui.Run(async () =>
    {
        await using var test = new TestWindow();
        Files(test.Temp);
        var store = new SettingsStore(test.Temp["config"]);
        Assert.True(store.IsFirstRun);
        await test.ShowAsync(store, [test.Temp["left"], test.Temp["right"]]);
        await Ui.Until(() => !store.IsFirstRun, "the saved settings");
        Assert.NotEmpty(test.Main.Toolbar.Children);
        Assert.Equal(AppContext.BaseDirectory.TrimEnd('\\'), Environment.GetEnvironmentVariable("COMMANDER_PATH"));
        Assert.Contains(test.Main.Settings.Toolbar, t => t.Target == "cm_Options" || t.Items.Any(i => i.Target == "cm_Options")); // the only way without a menu
        Assert.Contains(test.Main.Settings.Hotkeys, h => h.Command == "cm_DoAnyCmCommand");
        foreach (HotkeyBinding binding in test.Main.Settings.Hotkeys) Assert.True(test.Main.Commands.Find(binding.Command) is not null, binding.Command);
        await Ui.Shot(test.Main, "first-start");
    });

    /// <summary>Toolbar icons are loaded on the UI thread, file icons on their own. Both use the same image list of the shell.</summary>
    [Fact]
    public Task Icons_load_on_both_threads() => ui.Run(async () =>
    {
        string program = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        FileItem item = NativeFind.Get(program)!;
        Assert.NotNull(Native.IconCache.LoadFile(program));
        System.Windows.Media.ImageSource? generic = Native.IconCache.Get(new FileItem { Name = "x", FullPath = @"c:\x" });
        await Ui.Until(() => Native.IconCache.Get(item) is { } icon && icon != generic && icon != Native.IconCache.Get(new FileItem { Name = "x", FullPath = @"c:\x" }), "the icon of the program");
        Assert.NotNull(Native.IconCache.LoadFile(program));
    });

    [Fact]
    public Task Quick_view_shows_the_file_under_the_cursor() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        MainWindow main = test.Main;
        main.Active.SelectName("alpha.txt");
        await test.Press("Ctrl+Q");
        await Ui.Until(() => main.Right_.PreviewHost.Child is ViewerControl { Path: var p } && p.EndsWith("alpha.txt"), "the preview");
        test.Key(Key.End);
        await Ui.Until(() => ((ViewerControl)main.Right_.PreviewHost.Child).Path.EndsWith("gamma.txt"), "the next preview");
        await Ui.Shot(main, "quickview");
        File.Delete(test.Temp[@"left\gamma.txt"]);
        await test.Press("Ctrl+Q");
        Assert.Null(main.Right_.PreviewHost.Child);
    });

    [Fact]
    public Task Quick_view_stops_measuring_what_nobody_looks_at() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { temp.Dir(@"left\a"); temp.Dir(@"left\b"); });
        MainWindow main = test.Main;
        var measured = new List<(string Name, CancellationToken Token)>();
        main.Left_.MeasureDirectory = (path, ct) =>
        {
            lock (measured) measured.Add((Path.GetFileName(path), ct));
            ct.WaitHandle.WaitOne(10000);
            ct.ThrowIfCancellationRequested();
            return default;
        };
        main.Active.SelectName("a");
        await test.Press("Ctrl+Q");
        await Ui.Until(() => measured.Count == 1, "the first directory");
        Assert.False(measured[0].Token.IsCancellationRequested);
        main.Active.SelectName("b");
        await Ui.Until(() => measured.Count == 2 && measured[0].Token.IsCancellationRequested, "the second directory instead of the first");
        Assert.Equal(["a", "b"], measured.Select(m => m.Name));
        await test.Press("Ctrl+Q");
        Assert.True(measured[1].Token.IsCancellationRequested);
    });

    [Fact]
    public Task Main_window_picture() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Files(temp);
            string[] names = ["Report.pdf", "archive.zip", "song.mp3", "movie.mkv", "Program.cs", "setup.exe", "library.dll", "page.html", "notes.md", "a very long file name that does not fit into the column at all and goes on and on.docx"];
            for (int i = 0; i < names.Length; i++)
            {
                string path = temp.File(@"left\" + names[i], new string('x', 1 << (i * 2)));
                File.SetLastWriteTime(path, DateTime.Now.AddHours(-i * i * 5));
            }
            for (int i = 0; i < 60; i++) temp.File($@"right\file{i:00}.txt");
            File.SetAttributes(temp[@"left\notes.md"], FileAttributes.Hidden);
            File.SetAttributes(temp[@"left\page.html"], FileAttributes.ReadOnly);
            File.SetAttributes(temp[@"left\song.mp3"], FileAttributes.ReadOnly | FileAttributes.Hidden);
        });
        test.Main.Active.SelectName("library.dll");
        test.Main.Active.Mark(i => i.Name.StartsWith("Pro"), true);
        await Ui.Shot(test.Main, "main");
        Assert.Equal("rh", test.Main.Active.Tab.View.Single(i => i.Name == "song.mp3").AttributeText);
    });
}
