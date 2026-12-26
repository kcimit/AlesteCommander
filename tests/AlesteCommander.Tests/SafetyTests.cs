using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AlesteCommander.Controls;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Rename;
using AlesteCommander.Core.Search;
using AlesteCommander.Core.Settings;
using AlesteCommander.Dialogs;
using AlesteCommander.Native;
using AlesteCommander.Panels;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Tests;

/// <summary>Windows must not lose what the user has written, nor do anything that was not asked for.</summary>
[Collection("ui")]
public sealed class SafetyTests(UiThread ui)
{
    [DllImport("kernel32.dll", EntryPoint = "DefineDosDeviceW", CharSet = CharSet.Unicode)]
    private static extern bool DefineDosDevice(int flags, string device, string target);

    private static void Files(TempDirectory temp)
    {
        temp.File(@"left\alpha.txt", "alpha");
        temp.File(@"left\gamma.txt", "gamma");
        temp.File(@"left\sub\inner.txt", "inner");
        temp.File(@"right\other.txt", "other");
    }

    private static void KeyDown(Window window, Key key, bool repeated = false)
    {
        foreach (RoutedEvent kind in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent })
        {
            if (PresentationSource.FromVisual(window) is not { } source) return;
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = kind };
            if (repeated) typeof(KeyEventArgs).GetMethod("SetRepeat", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(args, [true]);
            window.RaiseEvent(args);
            if (args.Handled) return;
        }
    }

    private static TextBox Text(Window editor) => Ui.All<TextBox>(editor).Single(t => t.AcceptsReturn);

    private static async Task<EditorWindow> Edit(TestWindow test, string path)
    {
        await EditorWindow.OpenAsync(test.Main, path);
        return await Ui.Window<EditorWindow>();
    }

    private static Task Closed<T>() where T : Window => Ui.Until(() => !Application.Current.Windows.OfType<T>().Any(), typeof(T).Name + " to close");

    [Fact]
    public Task Enter_after_a_new_name_uses_that_name() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        var conflict = new Conflict(NativeFind.Get(test.Temp[@"left\alpha.txt"])!, NativeFind.Get(test.Temp[@"right\other.txt"])!, HasSize: false);
        (ConflictChoice, string?) result = default;
        await Ui.Post(() => result = ConflictDialog.Show(test.Main, conflict));
        ConflictDialog dialog = await Ui.Window<ConflictDialog>();
        Assert.DoesNotContain(Ui.All<Button>(dialog), b => b.IsVisible && b.Content is "Overwrite if the size is different");
        TextBox name = Ui.All<TextBox>(dialog).Single();
        name.Text = "my new name.txt";
        Ui.Key(name, Key.Enter);
        await Ui.Until(() => result.Item2 is not null, "the answer");
        Assert.Equal((ConflictChoice.Rename, "my new name.txt"), result);
    });

    [Fact]
    public Task Questions_are_answered_by_letters_but_not_by_a_key_that_is_still_down() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        int? result = null;
        await Ui.Post(() => result = MessageDialog.Show(test.Main, "Delete", "Delete it?", ["Delete", "Cancel"]));
        MessageDialog dialog = await Ui.Window<MessageDialog>();
        KeyDown(dialog, Key.Delete);
        KeyDown(dialog, Key.D, repeated: true);
        KeyDown(dialog, Key.Enter, repeated: true);
        Assert.Null(result);
        Assert.True(dialog.IsVisible);
        KeyDown(dialog, Key.D);
        await Ui.Until(() => result is not null, "the answer");
        Assert.Equal(0, result);

        // Whoever presses C to cancel must not be connected to another computer.
        result = null;
        await Ui.Post(() => result = MessageDialog.Show(test.Main, "Check checksums", "Connect?", ["Connect", "Cancel"]));
        KeyDown(await Ui.Window<MessageDialog>(), Key.C);
        await Ui.Until(() => result is not null, "the second answer");
        Assert.Equal(1, result);
    });

    private sealed class Several(int files) : FileOperation
    {
        public override string Title => "Move";
        protected override void Execute() => SetTotals(files, 0);
    }

    [Fact]
    public Task Administrator_rights_are_offered_but_not_taken_by_Enter() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        async Task<ErrorChoice> Answer(int files, Func<MessageDialog, Task> answer)
        {
            var prompts = new UiPrompts(test.Main);
            var operation = new Several(files) { Prompts = prompts };
            operation.Run();
            Task<ErrorChoice> choice = Task.Run(() => prompts.OnDenied(operation, "You need administrator rights to remove this:\n\nC:\\old.rar", @"C:\old.rar"));
            MessageDialog dialog = await Ui.Window<MessageDialog>();
            await Ui.Shot(dialog, $"administrator-{files}");
            await answer(dialog);
            return await choice;
        }
        Assert.Equal(ErrorChoice.AsAdministrator, await Answer(1, d => Ui.Click(d, "As administrator")));
        Assert.Equal(ErrorChoice.AllAsAdministrator, await Answer(2, d => Ui.Click(d, "All as administrator")));
        Assert.Equal(ErrorChoice.Skip, await Answer(2, d => { Assert.True(Ui.All<Button>(d).Single(b => b.IsFocused).IsDefault); return Ui.Click(d, "Skip"); }));
        Assert.Equal(ErrorChoice.Cancel, await Answer(1, d => { d.Close(); return Task.CompletedTask; }));
    });

    [Fact]
    public Task The_newer_file_is_named_and_none_when_both_are_as_old() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        async Task<string> Ages(int source, int target)
        {
            FileItem Item(string path, int minute) => new() { Name = "a.txt", FullPath = path, ModifiedUtcTicks = new DateTime(2026, 1, 1, 0, minute, 0, DateTimeKind.Utc).Ticks };
            await Ui.Post(() => ConflictDialog.Show(test.Main, new Conflict(Item(test.Temp[@"left\a.txt"], source), Item(test.Temp[@"right\a.txt"], target))));
            ConflictDialog dialog = await Ui.Window<ConflictDialog>();
            var texts = Ui.All<TextBlock>(dialog).Select(t => t.Text).Where(t => t.Contains(" bytes,")).ToList();
            await Ui.Click(dialog, "Skip");
            await Closed<ConflictDialog>();
            return string.Join(' ', texts.Select(t => t.Contains('(') ? t[t.IndexOf('(')..] : "-")); // the existing file comes first
        }
        Assert.Equal("- (newer)", await Ages(source: 5, target: 1));
        Assert.Equal("(newer) -", await Ages(source: 1, target: 5));
        Assert.Equal("(same date) (same date)", await Ages(source: 1, target: 1));
    });

    [Fact]
    public Task A_file_that_cannot_be_opened_gives_a_message() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        FilePanel panel = test.Main.Left_;
        panel.SelectName("alpha.txt");
        File.Delete(test.Temp[@"left\alpha.txt"]); // the panel does not know yet
        await Ui.Post(() => test.Key(Key.Enter));
        MessageDialog message = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(message), t => t.Text.Contains("alpha.txt"));
        await Ui.Click(message, "OK");
        await Closed<MessageDialog>();
    });

    [Fact]
    public Task A_cancelled_flat_view_leaves_the_directory_as_it_was() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Files(temp);
            temp.File(@"left\more\last.txt");
            Run.Ok(new PackOperation([temp[@"left\sub"]], temp["papers.zip"], "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        });
        FilePanel panel = test.Main.Left_;
        string[] plain = test.LeftNames;
        Task flat = panel.ShowFlatAsync(null);
        Assert.True(panel.CancelLoading());
        await flat;
        await panel.RefreshAsync();
        Assert.False(panel.Tab.IsFlat);
        Assert.Equal(plain, test.LeftNames);

        // Limited to the marked directories, also after a refresh.
        panel.Mark(i => i.Name == "sub", true, includeDirectories: true);
        await test.Main.RunCommandAsync("cm_FlatViewSel");
        await panel.RefreshAsync();
        Assert.True(panel.Tab.IsFlat);
        Assert.Equal([@"sub\inner.txt"], test.LeftNames);
        await test.Main.RunCommandAsync("cm_FlatView");
        Assert.False(panel.Tab.IsFlat);
        Assert.Equal(plain, test.LeftNames);

        await panel.NavigateAsync(test.Temp["papers.zip"]);
        await test.Main.RunCommandAsync("cm_FlatViewSel");
        Assert.False(panel.Tab.IsFlat);
        Assert.Equal(["sub"], test.LeftNames);
    });

    [Fact]
    public Task Another_viewer_gets_a_copy_of_the_file_in_an_archive() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Files(temp);
            Run.Ok(new PackOperation([temp[@"left\alpha.txt"]], temp["papers.zip"], "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        });
        ToolSettings tools = test.Main.Settings.Tools;
        // The console of cmd.exe would open on the visible desktop.
        (tools.Viewer, tools.ViewerParameters) = ("conhost.exe", $"--headless cmd.exe /c copy %p \"{test.Temp["seen.txt"]}\"");
        await test.Main.Left_.NavigateAsync(test.Temp["papers.zip"]);
        test.Main.Left_.SelectName("alpha.txt");
        await test.Press("F3");
        await Ui.Until(() => File.Exists(test.Temp["seen.txt"]) && File.ReadAllText(test.Temp["seen.txt"]) == "alpha", "the viewer");
    });

    [Fact]
    public Task Names_with_dots_are_kept_whole() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => temp.Dir(@"left\Project 1.5"));
        test.Main.Left_.SelectName("Project 1.5");
        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_PackFiles"));
        PackDialog pack = await Ui.Window<PackDialog>();
        Assert.Contains(Ui.All<TextBox>(pack), t => t.Text == test.Temp[@"right\Project 1.5.zip"]);
        await Ui.Click(pack, "Cancel");
        await Closed<PackDialog>();
        // From the command line, or after "Restart as administrator".
        test.Main.Left_.NewTabFor(@"C:\Music\R.E.M.\.");
        Assert.Equal(@"C:\Music\R.E.M.", test.Main.Left_.Tab.Path);
    });

    [Fact]
    public Task A_transfer_tells_whether_it_was_finished() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { Files(temp); temp.File(@"right\alpha.txt", "in the way"); });
        // Cut files stay on the clipboard unless this is true.
        async Task<bool> Move(string button)
        {
            Task<bool>? move = null;
            await Ui.Post(() => move = test.Main.TransferAsync([test.Temp[@"left\alpha.txt"]], test.Temp["right"], move: true, askFirst: false));
            await Ui.Click(await Ui.Window<ConflictDialog>(), button);
            return await move!;
        }
        Assert.False(await Move("Cancel"));
        Assert.True(File.Exists(test.Temp[@"left\alpha.txt"]));
        Assert.True(await Move("Overwrite"));
        Assert.False(File.Exists(test.Temp[@"left\alpha.txt"]));
        Assert.False(await test.Main.TransferAsync([], test.Temp["right"], move: true, askFirst: false));
    });

    [Fact]
    public Task The_editor_asks_before_it_overwrites_changes_of_others() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        string path = test.Temp[@"left\alpha.txt"];
        EditorWindow editor = await Edit(test, path);
        TextBox text = Text(editor);
        text.Text = "mine";
        File.WriteAllText(path, "from somebody else");
        await Ui.Post(() => Ui.Key(text, Key.F2));
        await Ui.Click(await Ui.Window<MessageDialog>(), "Cancel");
        await Closed<MessageDialog>();
        Assert.Equal("from somebody else", File.ReadAllText(path));
        await Ui.Post(() => Ui.Key(text, Key.F2));
        await Ui.Click(await Ui.Window<MessageDialog>(), "Overwrite");
        await Ui.Until(() => Ui.Text(path) == "mine", "the saved text");
        // The own change is none of others.
        text.Text = "mine again";
        await Ui.Post(() => Ui.Key(text, Key.F2)); // a question would block the test for good otherwise
        await Ui.Until(() => Ui.Text(path) == "mine again", "the text that was saved again");
        editor.Close();
        await Closed<EditorWindow>();

        // .NET itself cannot read this time.
        FileTimes.Set(path, FileTimes.Year19860);
        editor = await Edit(test, path);
        Assert.Equal("mine again", Text(editor).Text);
        Text(editor).Text = "late";
        await Ui.Post(() => Ui.Key(Text(editor), Key.F2));
        await Ui.Until(() => Ui.Text(path) == "late", "the text with an impossible date");
        editor.Close();
    });

    [Fact]
    public Task Files_in_an_archive_are_not_mixed_up_when_only_the_case_differs() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            using ZipArchive zip = ZipFile.Open(temp["linux.zip"], ZipArchiveMode.Create);
            foreach (string name in new[] { "Makefile", "makefile", "a:b.txt" })
                using (var writer = new StreamWriter(zip.CreateEntry(name).Open())) writer.Write(name);
            zip.CreateEntry("LOG");
            using var log = new StreamWriter(zip.CreateEntry("log").Open());
            log.Write(new string('x', 100));
        });
        FilePanel panel = test.Main.Left_;
        Assert.True(await panel.NavigateAsync(test.Temp["linux.zip"]));
        foreach (string name in new[] { "makefile", "Makefile" })
        {
            Assert.True(panel.SelectName(name));
            panel.Mark(i => true, false);
            panel.Mark(i => i.Name == name, true);
            await panel.RefreshAsync();
            Assert.Equal((name, name), (panel.Current!.Name, Assert.Single(panel.SelectedOrCurrent()).Name));
            Assert.Equal(name, File.ReadAllText((await test.Main.ExtractToOpenAsync(panel.Current))!));
        }
        // A template that fits only one of two such files.
        test.Main.Settings.SearchTemplates.Add(new() { Name = "large", SizeFrom = 50 });
        panel.Mark(i => true, false);
        await test.Main.RunCommandAsync("cm_MarkPlus", ">large");
        Assert.Equal(["log"], panel.Tab.View.Where(i => i.IsSelected).Select(i => i.Name));
        // This one gets another name on the disk, and so cannot go back into the archive.
        string copy = (await test.Main.ExtractToOpenAsync(panel.Tab.View.Single(i => i.Name == "a:b.txt")))!;
        Assert.Equal(("a_b.txt", "a:b.txt"), (Path.GetFileName(copy), File.ReadAllText(copy)));
        Assert.True(File.GetAttributes(copy).HasFlag(FileAttributes.ReadOnly));
    });

    [Theory]
    [InlineData("EFBBBF 4772 FC 6E", "EFBBBF 4772 EFBFBD 6E 21")]
    [InlineData("FFFE 6100 00D8 6200", "FFFE 6100 FDFF 6200 2100")]
    [InlineData("FFFE 6100 62", "FFFE 6100 FDFF 2100")]
    public Task The_editor_asks_before_it_replaces_bytes_that_are_no_text(string content, string saved) => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        string path = test.Temp[@"left\alpha.txt"];
        byte[] bytes = Convert.FromHexString(content.Replace(" ", ""));
        File.WriteAllBytes(path, bytes);
        EditorWindow editor = await Edit(test, path);
        TextBox text = Text(editor);
        text.Text += "!";
        await Ui.Post(() => Ui.Key(text, Key.F2));
        await Ui.Click(await Ui.Window<MessageDialog>(), "Cancel");
        await Closed<MessageDialog>();
        Assert.Equal(bytes, File.ReadAllBytes(path));
        await Ui.Post(() => Ui.Key(text, Key.F2));
        await Ui.Click(await Ui.Window<MessageDialog>(), "Save");
        await Ui.Until(() => Convert.ToHexString(Ui.Bytes(path)) == saved.Replace(" ", ""), "the saved text");
        text.Text += "!";
        Ui.Key(text, Key.F2); // nothing is lost any more
        Assert.Empty(Application.Current.Windows.OfType<MessageDialog>());
        Assert.False(editor.Title.StartsWith('*'));
        editor.Close();
    });

    [Fact]
    public Task The_editor_replaces_only_what_was_searched() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        string path = test.Temp[@"left\alpha.txt"];
        const string content = "a\u00ADb a\u200Bb AB ab";
        File.WriteAllText(path, content);
        EditorWindow editor = await Edit(test, path);
        TextBox text = Text(editor);
        Ui.Key(text, Key.F7);
        TextBox[] fields = Ui.All<TextBox>(editor).Where(t => t != text).ToArray();
        (fields[0].Text, fields[1].Text) = ("ab", "X");
        await Ui.Click(editor, "Next");
        Assert.Equal("AB", text.SelectedText);
        await Ui.Click(editor, "All");
        Assert.Equal("a\u00ADb a\u200Bb X X", text.Text);
        text.Undo();
        Assert.Equal(content, text.Text);
        File.WriteAllText(path, ""); // closing would ask otherwise
        text.Text = content;
        editor.Close();
    });

    [Fact]
    public Task The_history_of_a_search_field_can_be_opened_again() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        test.Main.Session.MaskHistory.AddRange(["*.jpg", "*.png"]);
        var search = new SearchWindow(test.Main, test.Temp["left"]) { Left = -20000, Top = 0, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
        search.Show();
        TextBox mask = Ui.All<TextBox>(search).Single(t => t.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path == "Mask");
        Popup popup = ((Grid)mask.Parent).Children.OfType<Popup>().Single();
        var list = (ListBox)popup.Child;
        Ui.Key(mask, Key.Down);
        Assert.True(popup.IsOpen);
        Assert.Equal(["*.jpg", "*.png"], list.Items.Cast<string>());
        popup.IsOpen = false;
        search.Model.Mask = "*.txt";
        await search.Model.SearchAsync();
        Assert.Equal(3, search.Model.Hits.Count);
        Ui.Key(mask, Key.Down);
        list.UpdateLayout();
        Assert.Equal(["*.txt", "*.jpg", "*.png"], list.Items.Cast<string>());
        list.SelectedIndex = 2;
        Ui.Key(list, Key.Enter);
        Assert.Equal(("*.png", false), (search.Model.Mask, popup.IsOpen));

        // The other field had no history when the window was opened.
        TextBox text = Ui.All<TextBox>(search).Single(t => t.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path == "Text");
        popup = ((Grid)text.Parent).Children.OfType<Popup>().Single();
        Ui.Key(text, Key.Down);
        Assert.False(popup.IsOpen);
        search.Model.Text = "a";
        await search.Model.SearchAsync();
        Ui.Key(text, Key.Down);
        Assert.True(popup.IsOpen);
        popup.IsOpen = false;
        search.Close();
    });

    [Fact]
    public Task An_error_that_cannot_be_shown_does_not_end_the_program() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        var plain = new List<string>();
        // No window can be opened in here.
        using (System.Windows.Threading.Dispatcher.CurrentDispatcher.DisableProcessing()) App.Report(new InvalidOperationException("broken"), test.Main, plain.Add);
        Assert.Equal(["broken"], plain);
        Assert.Contains("broken", File.ReadAllText(test.Temp[@"config\errors.log"]));
        Assert.Empty(Application.Current.Windows.OfType<MessageDialog>());

        await Ui.Post(() => App.Report(new InvalidOperationException("first"), test.Main, plain.Add));
        MessageDialog shown = await Ui.Window<MessageDialog>();
        App.Report(new InvalidOperationException("second"), test.Main, plain.Add); // only written down
        Assert.Equal([shown], Application.Current.Windows.OfType<MessageDialog>());
        Assert.Contains("second", File.ReadAllText(test.Temp[@"config\errors.log"]));
        await Ui.Click(shown, "OK");
        await Closed<MessageDialog>();
        Assert.Single(plain);
    });

    [Fact]
    public Task The_program_ends_after_its_window_even_when_that_thread_hangs() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        using var ended = new ManualResetEventSlim();
        bool inBackground = false;
        App.EndWith(test.Main, test.Temp["config"], TimeSpan.FromMilliseconds(200), () => { inBackground = Thread.CurrentThread.IsBackground; ended.Set(); });
        await Task.Delay(400);
        Assert.False(ended.IsSet); // not while the window is open
        test.Main.Close();
        Assert.False(ended.IsSet); // it gets the time to end by itself
        Assert.True(ended.Wait(10_000)); // this thread stands still meanwhile
        Assert.True(inBackground);
        Assert.Contains("seconds after its window was closed", File.ReadAllText(test.Temp[@"config\errors.log"]));
        Assert.True(File.Exists(test.Temp[@"config\session.json"]));
    });

    [Fact]
    public Task Renaming_to_a_name_that_exists_offers_to_overwrite() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        FilePanel panel = test.Main.Left_;
        string alpha = test.Temp[@"left\alpha.txt"], gamma = test.Temp[@"left\gamma.txt"], left = test.Temp["left"];
        async Task<ConflictDialog> Rename(string from, string to)
        {
            panel.SelectName(from);
            await test.Press("F2");
            panel.RenameEdit.Text = to;
            await Ui.Post(() => Ui.Key(panel.RenameEdit, Key.Enter));
            return await Ui.Window<ConflictDialog>();
        }

        ConflictDialog question = await Rename("alpha.txt", "gamma.txt");
        await Ui.Shot(question, "rename-exists");
        Assert.Equal(["Use this name", "Overwrite", "Cancel"], Ui.All<Button>(question).Select(b => b.Content).OfType<string>());
        KeyDown(question, Key.Enter, repeated: true); // still down from the new name
        Assert.True(question.IsVisible);
        await Ui.Click(question, "Cancel");
        await Closed<ConflictDialog>();
        Assert.Equal(("alpha", "gamma"), (File.ReadAllText(alpha), File.ReadAllText(gamma)));

        // Another program writes into it while the question is open.
        question = await Rename("alpha.txt", "gamma.txt");
        File.WriteAllText(gamma, "gamma, changed");
        await Ui.Click(question, "Overwrite");
        await Ui.Click(await Ui.Window<MessageDialog>(), "OK");
        await Closed<MessageDialog>();
        Assert.Equal(("alpha", "gamma, changed"), (File.ReadAllText(alpha), File.ReadAllText(gamma)));

        File.SetAttributes(gamma, FileAttributes.ReadOnly);
        await Ui.Click(await Rename("alpha.txt", "gamma.txt"), "Overwrite");
        await Ui.Until(() => !File.Exists(alpha) && panel.Current?.Name == "gamma.txt" && panel.Tab.View.All(i => i.Name != "alpha.txt"), "the renamed file under the cursor");
        Assert.Equal("alpha", File.ReadAllText(gamma));

        // The other name can exist as well.
        File.WriteAllText(alpha, "new");
        await panel.RefreshAsync();
        question = await Rename("gamma.txt", "alpha.txt");
        Ui.All<TextBox>(question).Single().Text = "beta.txt";
        await Ui.Click(question, "Use this name");
        await Ui.Until(() => panel.Current?.Name == "beta.txt", "the other name");
        Assert.Equal(("new", "alpha"), (File.ReadAllText(alpha), File.ReadAllText(test.Temp[@"left\beta.txt"])));

        // Search results must not show the replaced file any more, nor the new one twice.
        await panel.ShowResultsAsync([.. new[] { alpha, test.Temp[@"left\beta.txt"] }.Select(p => NativeFind.Get(p)!)], left);
        await Ui.Post(() => _ = panel.RenameAsync(panel.Tab.View.Single(i => i.Name.EndsWith("beta.txt")), "ALPHA.txt"));
        await Ui.Click(await Ui.Window<ConflictDialog>(), "Overwrite");
        await Ui.Until(() => panel.Tab.View.Count(i => !i.IsParent) == 1, "one result");
        Assert.Equal((test.Temp[@"left\ALPHA.txt"], "alpha"), (panel.Tab.View.Single(i => !i.IsParent).FullPath, File.ReadAllText(alpha)));

        // Directories are not merged by a new name.
        await panel.NavigateAsync(left);
        await Ui.Post(() => _ = panel.RenameAsync(panel.Tab.View.Single(i => i.Name == "ALPHA.txt"), "sub"));
        MessageDialog message = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(message), t => t.Text.Contains("\"sub\" already exists"));
        await Ui.Click(message, "OK");
        await Closed<MessageDialog>();
    });

    [Fact]
    public void A_file_that_cannot_be_replaced_by_a_new_name_stays_as_it_was()
    {
        using var temp = new TempDirectory();
        FileItem file = NativeFind.Get(temp.File("a long name.txt", "new"))!, old = NativeFind.Get(temp.File("old.txt", "old"))!;
        File.SetAttributes(old.FullPath, FileAttributes.Hidden | FileAttributes.ReadOnly);
        using (File.Open(old.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Contains("old.txt could not be replaced", Assert.Throws<IOException>(() => RenameEngine.Rename(file, old.FullPath, old)).Message);
        Assert.Equal(("new", "old", FileAttributes.Hidden | FileAttributes.ReadOnly), (File.ReadAllText(file.FullPath), File.ReadAllText(old.FullPath), File.GetAttributes(old.FullPath)));
        File.SetAttributes(old.FullPath, FileAttributes.Normal);

        // Its own short name is no other file. Not every drive has these names.
        if (NativeFind.Get(temp["ALONGN~1.TXT"]) is { } itself) Assert.Throws<IOException>(() => RenameEngine.MayReplace(file, itself));
    }

    [Fact]
    public Task Renamed_files_stay_in_search_results_and_under_the_cursor() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            temp.File(@"left\b.txt");
            temp.File(@"left\sub\c.txt");
            temp.File(@"left\sub\d.txt");
        });
        FilePanel panel = test.Main.Left_;
        string left = test.Temp["left"];
        string[] Shown() => [.. panel.Tab.View.Where(i => !i.IsParent).Select(i => i.Name.Replace(left + "\\", "")).Order(StringComparer.Ordinal)];

        await panel.ShowFlatAsync(null);
        await panel.RenameAsync(panel.Tab.View.Single(i => i.Name == @"sub\d.txt"), "aa.txt");
        Assert.Equal(@"sub\aa.txt", panel.Current!.Name);

        await panel.NavigateAsync(left);
        FileItem[] found = [.. new[] { "b.txt", "sub", @"sub\c.txt", @"sub\aa.txt" }.Select(n => NativeFind.Get(Path.Combine(left, n))!)];
        await panel.ShowResultsAsync(found, left);
        await test.Main.Right_.ShowResultsAsync(found, left);
        panel.Tab.View.Single(i => i.Name.EndsWith("c.txt")).IsSelected = true;
        await panel.RenameAsync(panel.Tab.View.Single(i => i.Name.EndsWith("aa.txt")), "e.txt");
        Assert.Equal(["b.txt", "sub", @"sub\c.txt", @"sub\e.txt"], Shown());
        Assert.Equal(Path.Combine(left, @"sub\e.txt"), panel.Current!.FullPath);

        // What lies in a renamed directory moves along.
        await panel.RenameAsync(panel.Tab.View.Single(i => i.Name.EndsWith("sub")), "SUB2");
        Assert.Equal([@"SUB2", @"SUB2\c.txt", @"SUB2\e.txt", "b.txt"], Shown());
        Assert.Equal(Path.Combine(left, "SUB2"), panel.Current!.FullPath);
        Assert.Equal([Path.Combine(left, @"SUB2\c.txt")], panel.Tab.View.Where(i => i.IsSelected).Select(i => i.FullPath));
        Assert.Contains(test.Main.Right_.Tab.View, i => i.FullPath == Path.Combine(left, @"SUB2\e.txt"));

        // As multi-rename does it, with two names that change places.
        FileItem[] files = [.. panel.Tab.View.Where(i => i.Name.EndsWith(".txt")).OrderBy(i => i.Name, StringComparer.Ordinal)];
        var (done, errors) = RenameEngine.Execute(RenameEngine.Validate(files, ["e.txt", "c.txt", "b2.txt"]));
        Assert.Empty(errors);
        ((IAppHost)test.Main).RefreshPanels(done);
        await Ui.Until(() => Shown().Contains("b2.txt"), "the new names");
        Assert.Equal([@"SUB2", @"SUB2\c.txt", @"SUB2\e.txt", "b2.txt"], Shown());
        Assert.Equal([Path.Combine(left, @"SUB2\e.txt")], panel.Tab.View.Where(i => i.IsSelected).Select(i => i.FullPath));
    });

    [Fact]
    public Task Exit_asks_for_unsaved_text() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        MainWindow main = test.Main;
        string path = test.Temp[@"left\alpha.txt"];
        EditorWindow editor = await Edit(test, path);
        Text(editor).Text = "unsaved";
        await Ui.Post(main.Close);
        await Ui.Click(await Ui.Window<MessageDialog>(), "Cancel");
        await Closed<MessageDialog>();
        Assert.True(main.IsVisible && editor.IsVisible);
        await Ui.Post(main.Close);
        await Ui.Click(await Ui.Window<MessageDialog>(), "Save");
        await Ui.Until(() => !main.IsVisible, "the end of the program");
        Assert.Equal("unsaved", File.ReadAllText(path));
        editor.Close();
    });

    [Fact]
    public Task Exit_asks_for_unsaved_differences() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        MainWindow main = test.Main;
        var window = new CompareWindow(main, test.Temp[@"left\alpha.txt"], test.Temp[@"right\other.txt"]);
        window.Show();
        await Ui.Until(() => window.Model.Content is not null && !window.Model.IsBusy, "the comparison");
        window.Model.CopyLeftCommand.Execute();
        await Ui.Until(() => window.Model.IsModified && !window.Model.IsBusy, "the change");
        await Ui.Post(main.Close);
        await Ui.Click(await Ui.Window<MessageDialog>(), "Cancel");
        await Closed<MessageDialog>();
        Assert.True(main.IsVisible && window.IsVisible);
        await Ui.Post(main.Close);
        await Ui.Click(await Ui.Window<MessageDialog>(), "Save");
        await Ui.Until(() => !main.IsVisible, "the end of the program");
        Assert.Equal("other", File.ReadAllText(test.Temp[@"left\alpha.txt"]));
    });

    [Fact]
    public Task Changes_in_the_old_directory_do_not_stop_the_way_to_the_next() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        FilePanel panel = test.Main.Left_;
        Task<FilePanel.LoadResult> way = panel.LoadAsync(panel.Tab, _ => { Thread.Sleep(1500); return ListingService.List(test.Temp["right"]); }, null, keepState: false);
        for (int i = 0; i < 4; i++) { test.Temp.File($@"left\new{i}.txt"); await Task.Delay(150); }
        Assert.Equal(FilePanel.LoadResult.Done, await way);
        Assert.Equal(test.Temp["right"], panel.Tab.Path);

        // When the way is given up, the files that came in the meantime appear.
        way = panel.LoadAsync(panel.Tab, _ => { Thread.Sleep(800); return ListingService.List(test.Temp["left"]); }, null, keepState: false);
        test.Temp.File(@"right\late.txt");
        await Task.Delay(400);
        Assert.DoesNotContain("late.txt", test.LeftNames);
        Assert.True(panel.CancelLoading());
        Assert.Equal(FilePanel.LoadResult.Cancelled, await way);
        await Ui.Until(() => test.LeftNames.Contains("late.txt"), "the file that came in the meantime");
    });

    [Fact]
    public Task Windows_asks_for_the_password_of_a_locked_drive() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        FilePanel panel = test.Main.Left_;
        string left = test.Temp["left"], right = test.Temp["right"];
        bool locked = true;
        var asked = new List<string>();
        TaskCompletionSource<bool> answer = new();
        panel.ListPlace = (path, _, ct) => locked && !PathUtil.IsInside(path, left) ? throw NativeFind.IoError(unchecked((int)0x80310000), path) : ListingService.List(path, ct);
        panel.UnlockDrive = root => { asked.Add(root); return (answer = new()).Task; };
        string drive = Path.GetPathRoot(right)!;
        Task<bool> Go() { asked.Clear(); return panel.NavigateAsync(right); }

        // Cancelled: everything stays as it was, without an error.
        Task<bool> way = Go();
        await Ui.Until(() => asked.Count == 1, "the question");
        Assert.Contains("BitLocker", panel.Status.Text);
        answer.SetResult(false);
        Assert.False(await way);
        Assert.Equal((drive, left), (asked.Single(), panel.Tab.Path));
        Assert.DoesNotContain("BitLocker", panel.Status.Text);

        // The user went somewhere else in the meantime.
        way = Go();
        await Ui.Until(() => asked.Count == 1, "the question");
        Assert.True(await panel.NavigateAsync(test.Temp[@"left\sub"]));
        locked = false;
        answer.SetResult(true);
        Assert.False(await way);
        Assert.Equal(test.Temp[@"left\sub"], panel.Tab.Path);

        // Unlocked: goes on to the directory.
        locked = true;
        way = Go();
        await Ui.Until(() => asked.Count == 1, "the question");
        locked = false;
        answer.SetResult(true);
        Assert.True(await way);
        Assert.Equal(right, panel.Tab.Path);
        Assert.Empty(Application.Current.Windows.OfType<MessageDialog>());

        // Still locked although Windows was content: that is an error and no endless question.
        Assert.True(await panel.NavigateAsync(left));
        locked = true;
        way = Go();
        await Ui.Until(() => asked.Count == 1, "the question");
        answer.SetResult(true);
        await Ui.Click(await Ui.Window<MessageDialog>(), "OK");
        Assert.False(await way);
        Assert.Single(asked);
    });

    [Fact]
    public Task Tabs_that_are_only_passed_keep_their_directory() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        test.Main.Close();
        var store = new SettingsStore(test.Temp["config"]);
        SessionState session = store.LoadSession();
        string[] paths = [test.Temp["left"], test.Temp[@"left\sub"], test.Temp["right"]];
        session.Left = new PanelSession { Tabs = [.. paths.Select(p => new TabSession { Path = p })] };
        store.Save(session);
        await test.ShowAsync(new SettingsStore(test.Temp["config"]), []);
        FilePanel panel = test.Main.Left_;
        panel.StepTab(1);
        panel.StepTab(1); // before the second one has loaded
        await Ui.Until(() => panel.Tab.Listing is not null, "the third tab");
        await Task.Delay(200);
        Assert.Equal(paths, panel.Tabs.Select(t => t.Path));
        panel.StepTab(-1);
        await Ui.Until(() => test.LeftNames.SequenceEqual(["inner.txt"]), "the second tab after all");
    });

    [Fact]
    public Task Esc_on_the_way_back_stays_where_it_is() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        FilePanel panel = test.Main.Left_;
        await panel.NavigateAsync(test.Temp[@"left\sub"]);
        await panel.NavigateAsync(test.Temp["right"]);
        // Such a small directory can be there before Esc is pressed.
        panel.ListPlace = (_, _, ct) => { ct.WaitHandle.WaitOne(10000); throw new OperationCanceledException(ct); };
        Task back = panel.GoBackAsync(false);
        Assert.True(panel.CancelLoading());
        await back;
        panel.ListPlace = NetworkPlaces.List;
        Assert.Equal((test.Temp["right"], 2), (panel.Tab.Path, panel.Tab.Back.Count));
        await panel.GoBackAsync(false);
        Assert.Equal((test.Temp[@"left\sub"], 1, 1), (panel.Tab.Path, panel.Tab.Back.Count, panel.Tab.Forward.Count));
    });

    [Fact]
    public Task The_command_line_is_free_again_while_a_started_program_runs() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        MainWindow main = test.Main;
        main.CommandLine.Text = $"start /b cmd /c \"waitfor /t 5 {TempDirectory.Nobody} >nul 2>nul & echo late\"";
        test.Key(Key.Enter);
        await Ui.Until(() => main.ConsoleStop.Visibility == Visibility.Visible, "the start of the command");
        await Ui.Until(() => main.ConsoleStop.Visibility != Visibility.Visible, "the end of the command", 3500);
        main.CommandLine.Text = "echo next";
        test.Key(Key.Enter);
        await Ui.Until(() => main.ConsoleText.Text.Contains("\nnext"), "the next command");
        Assert.DoesNotContain("\nlate", main.ConsoleText.Text);
        await Ui.Until(() => main.ConsoleText.Text.Contains("\nlate"), "what the program writes later");
    });

    [Fact]
    public Task Commands_run_in_the_network_directory_that_is_shown() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        if (test.Temp.Network("left") is not { } unc) return;
        MainWindow main = test.Main;
        string[] drives = Environment.GetLogicalDrives();
        string[] New() => [.. Environment.GetLogicalDrives().Except(drives)];
        Assert.True(await main.Active.NavigateAsync(unc));
        main.CommandLine.Text = "dir /b & del alpha.txt";
        test.Key(Key.Enter);
        await Ui.Until(() => main.ConsoleText.Text.Contains("gamma.txt"), "the contents of the directory");
        await Ui.Until(() => main.ConsoleStop.Visibility != Visibility.Visible, "the end of the command");
        Assert.False(File.Exists(test.Temp[@"left\alpha.txt"]));
        // A program that the command has started may still work there.
        string letter = Assert.Single(New());
        Assert.True(File.Exists(letter + unc[Path.GetPathRoot(unc)!.Length..].TrimStart('\\') + @"\gamma.txt"));
        Assert.DoesNotContain(Drives.All(), d => d.Name == letter); // but it is no drive of the user
        main.CommandLine.Text = "echo again";
        test.Key(Key.Enter);
        await Ui.Until(() => main.ConsoleText.Text.Contains("\nagain") && main.ConsoleStop.Visibility != Visibility.Visible, "the next command");
        Assert.Equal([letter], New());
        await main.Active.NavigateAsync(test.Temp["left"]);
        await Ui.Post(main.Close);
        await Ui.Until(() => !main.IsVisible, "the end of the program");
        Assert.Empty(New());
    });

    [Fact]
    public Task The_context_menu_belongs_to_the_marked_files() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { foreach (string file in new[] { @"a\x.txt", @"a\y.txt", @"b\x.txt", @"b\y.txt" }) temp.File(@"left\" + file); });
        // Deleting by a network path bypasses the recycle bin.
        if (test.Temp.Network("left") is not { } unc) return;
        ShellMenu.Invoke([unc + @"\a\x.txt", unc + @"\b\y.txt"], "delete");
        await Ui.Until(() => Directory.GetFiles(test.Temp["left"], "*", SearchOption.AllDirectories).Length <= 2, "the deletion");
        Assert.True(File.Exists(test.Temp[@"left\a\y.txt"]) && File.Exists(test.Temp[@"left\b\x.txt"]));
        ShellMenu.Invoke([unc + @"\a\y.txt"], "delete");
        await Ui.Until(() => Directory.GetFiles(test.Temp["left"], "*", SearchOption.AllDirectories).Length <= 1, "the second deletion");
        Assert.True(File.Exists(test.Temp[@"left\b\x.txt"]));
    });

    private static string Read(string archive, string entry)
    {
        using ZipArchive zip = ZipFile.OpenRead(archive);
        using var reader = new StreamReader(zip.GetEntry(entry)!.Open());
        return reader.ReadToEnd();
    }

    [Fact]
    public Task Changed_files_go_back_into_their_archive() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            temp.File(@"docs\letter.txt", "old");
            Run.Ok(new PackOperation([temp["docs"]], temp["papers.zip"], "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
            Run.Ok(new PackOperation([temp["docs"]], temp["papers.7z"], "7z", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        });
        MainWindow main = test.Main;
        string archive = test.Temp["papers.zip"];
        async Task<string> Open(string from)
        {
            Assert.True(await main.Active.NavigateAsync(from + @"\docs"));
            return (await main.ExtractToOpenAsync(main.Active.Tab.View.Single(i => i.Name == "letter.txt")))!;
        }
        Assert.True(File.GetAttributes(await Open(test.Temp["papers.7z"])).HasFlag(FileAttributes.ReadOnly));
        string copy = await Open(archive);
        await main.OfferChangedCopiesAsync(); // nothing to ask

        File.WriteAllText(copy, "edited");
        await Ui.Post(() => _ = main.OfferChangedCopiesAsync());
        await Ui.Click(await Ui.Window<MessageDialog>(), "Put back");
        await Ui.Until(() => Read(archive, "docs/letter.txt") == "edited", "the new version in the archive");
        await Closed<MessageDialog>();

        File.WriteAllText(copy, "edited once more");
        await Ui.Post(() => _ = main.OfferChangedCopiesAsync());
        await Ui.Click(await Ui.Window<MessageDialog>(), "Cancel");
        await Closed<MessageDialog>();
        await main.OfferChangedCopiesAsync(); // asked only once
        await Ui.Post(main.Close);
        await Ui.Click(await Ui.Window<MessageDialog>(), "Put back");
        await Ui.Until(() => !main.IsVisible, "the end of the program");
        Assert.Equal("edited once more", Read(archive, "docs/letter.txt"));
        Assert.False(File.Exists(copy));
    });

    [Fact]
    public Task Files_can_be_pasted_into_the_top_of_a_zip_file() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Files(temp);
            foreach (string kind in new[] { "zip", "7z" })
                Run.Ok(new PackOperation([temp[@"left\sub"]], temp["papers." + kind], kind, CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        });
        MainWindow main = test.Main;
        string zip = test.Temp["papers.zip"], alpha = test.Temp[@"left\alpha.txt"], gamma = test.Temp[@"left\gamma.txt"];
        // The same as Ctrl+V, without touching the clipboard.
        Task Paste(string file, bool cut) => main.TransferAsync([file], main.Active.Tab.Path, cut, askFirst: false);
        await main.Active.NavigateAsync(zip);
        await Paste(alpha, cut: false);
        await Paste(gamma, cut: true);
        Assert.Equal(("alpha", "gamma"), (Read(zip, "alpha.txt"), Read(zip, "gamma.txt")));
        Assert.True(File.Exists(alpha));
        Assert.False(File.Exists(gamma));
        await Ui.Until(() => test.LeftNames.SequenceEqual(["sub", "alpha.txt", "gamma.txt"]), "the new files in the panel");

        await main.Active.NavigateAsync(test.Temp["papers.7z"]);
        await Ui.Post(() => _ = Paste(alpha, cut: false));
        MessageDialog message = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(message), t => t.Text == "Files can only be added to zip archives.");
        await Ui.Click(message, "OK");
        await Closed<MessageDialog>();

        // Where no panel shows the zip file, its path is the name for the copy.
        await main.Active.NavigateAsync(test.Temp["left"]);
        await Ui.Post(() => _ = main.TransferAsync([alpha], test.Temp["left"], false, askFirst: false, suggestion: zip));
        await Ui.Click(await Ui.Window<ConflictDialog>(), "Overwrite");
        await Ui.Until(() => new FileInfo(zip).Length == 5 && Ui.Text(zip) == "alpha", "the copy");
    });

    [Fact]
    public Task Files_in_a_zip_file_are_only_replaced_as_the_dialog_says() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Files(temp);
            Run.Ok(new PackOperation([temp[@"left\alpha.txt"]], temp["papers.zip"], "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
            File.WriteAllText(temp[@"left\alpha.txt"], "changed");
        });
        string zip = test.Temp["papers.zip"];
        await test.Main.Right_.NavigateAsync(zip);
        async Task<CopyDialog> Copy()
        {
            Assert.True(test.Main.Active.SelectName("alpha.txt"));
            await test.Press("F5");
            return await Ui.Window<CopyDialog>();
        }
        CopyDialog dialog = await Copy();
        Ui.All<ComboBox>(dialog).First().SelectedItem = "Skip all";
        await Ui.Click(dialog, "Copy");
        await Closed<CopyDialog>();
        await Ui.Until(() => test.Main.Operations.Active.Count == 0, "the end of the operation");
        Assert.Equal("alpha", Read(zip, "alpha.txt"));

        dialog = await Copy();
        Ui.All<ComboBox>(dialog).First().SelectedItem = "Overwrite if the size is different";
        await Ui.Shot(dialog, "copy");
        await Ui.Click(dialog, "Copy");
        await Ui.Until(() => Read(zip, "alpha.txt") == "changed", "the longer version in the archive");
        File.WriteAllText(test.Temp[@"left\alpha.txt"], "CHANGED");

        await Ui.Click(await Copy(), "Copy");
        ConflictDialog question = await Ui.Window<ConflictDialog>();
        Assert.Contains(Ui.All<TextBox>(question), t => t.Text == "alpha (2).txt");
        await Ui.Shot(question, "exists");
        await Ui.Click(question, "Overwrite if the size is different");
        await Closed<ConflictDialog>();
        await Ui.Until(() => test.Main.Operations.Active.Count == 0, "the end of the operation");
        Assert.Equal("changed", Read(zip, "alpha.txt"));
        await Ui.Click(await Copy(), "Copy");
        await Ui.Click(await Ui.Window<ConflictDialog>(), "Overwrite");
        await Ui.Until(() => Read(zip, "alpha.txt") == "CHANGED", "the new version in the archive");
    });

    /// <summary>"Save as" of another program begins in the directory of the opened copy, which is deleted on exit.</summary>
    [Fact]
    public Task Files_saved_beside_an_opened_copy_are_not_deleted_without_a_question() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => Run.Ok(new PackOperation([temp.File("letter.txt", "old")], temp["papers.7z"], "7z", CompressionLevel.Fastest) { Prompts = new FakePrompts() }));
        MainWindow main = test.Main;
        await main.Active.NavigateAsync(test.Temp["papers.7z"]);
        string directory = Path.GetDirectoryName(await main.ExtractToOpenAsync(main.Active.Tab.View.Single(i => i.Name == "letter.txt")))!, mine = Path.Combine(directory, "my letter.txt");
        File.WriteAllText(Path.Combine(directory, "~$letter.txt"), "of Office");
        File.WriteAllText(mine, "new work");

        await Ui.Post(main.Close);
        MessageDialog question = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(question), t => t.Text.Contains("my letter.txt") && !t.Text.Contains("~$"));
        await Ui.Click(question, "Show");
        await Ui.Until(() => PathUtil.Same(main.Active.Tab.Path, directory) && main.Active.Current?.Name == "my letter.txt", "the file in the panel");
        Assert.True(main.IsVisible);

        await Ui.Post(main.Close);
        await Ui.Click(await Ui.Window<MessageDialog>(), "Cancel");
        await Closed<MessageDialog>();
        Assert.True(main.IsVisible && File.Exists(mine));

        File.Move(mine, test.Temp["my letter.txt"]);
        await Ui.Post(main.Close); // nothing to ask any more
        await Ui.Until(() => !main.IsVisible, "the end of the program");
        Assert.False(Directory.Exists(directory));
    });

    /// <summary>Raises the event as WPF does when Windows wants to shut down. Returns true when the program does not agree.</summary>
    private static bool EndSession()
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var args = (SessionEndingCancelEventArgs)Activator.CreateInstance(typeof(SessionEndingCancelEventArgs), hidden, null, [ReasonSessionEnding.Shutdown], null)!;
        typeof(Application).GetMethod("OnSessionEnding", hidden)!.Invoke(Application.Current, [args]);
        return args.Cancel;
    }

    [Fact]
    public Task Windows_does_not_shut_down_over_unsaved_texts() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        string path = test.Temp[@"left\alpha.txt"];
        Assert.False(EndSession()); // nothing to lose
        EditorWindow editor = await Edit(test, path);
        Assert.False(EndSession());
        Text(editor).Text = "unsaved";
        Assert.True(EndSession());
        await Ui.Click(await Ui.Window<MessageDialog>(), "Cancel");
        await Closed<MessageDialog>();
        Assert.True(test.Main.IsVisible && editor.IsVisible && editor.IsModified);

        Assert.True(EndSession());
        await Ui.Click(await Ui.Window<MessageDialog>(), "Save");
        await Ui.Until(() => !test.Main.IsVisible, "the end of the program");
        Assert.Equal("unsaved", File.ReadAllText(path));
        Assert.False(EndSession()); // the window is gone, and nobody listens any more
    });

    /// <summary>A program that hears "moved" may delete its files, although they are only copied after a dialog.</summary>
    [Theory]
    [InlineData(DragDropKeyStates.None)]
    [InlineData(DragDropKeyStates.ShiftKey)]
    public Task Dropped_files_are_never_reported_as_moved(DragDropKeyStates keys) => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        FileListView list = test.Main.Right_.List;
        var data = new DataObject(DataFormats.FileDrop, new[] { test.Temp[@"left\alpha.txt"] });
        const DragDropEffects all = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link;
        var args = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), BindingFlags.Instance | BindingFlags.NonPublic, null, [data, keys, all, list, new Point(50, 200)], null)!;
        args.RoutedEvent = DragDrop.DropEvent;
        list.RaiseEvent(args);
        Assert.Equal(DragDropEffects.Copy, args.Effects);
        CopyDialog dialog = await Ui.Window<CopyDialog>();
        await Ui.Click(dialog, keys == DragDropKeyStates.ShiftKey ? "Move" : "Copy");
        await Ui.Until(() => test.RightNames.Contains("alpha.txt") && test.Main.Operations.Active.Count == 0, "the dropped file");
        Assert.Equal(keys == DragDropKeyStates.None, File.Exists(test.Temp[@"left\alpha.txt"]));
    });

    /// <summary>An address reserved for examples. No computer answers there, and Windows needs about 40 seconds to say so.</summary>
    private const string Silent = @"\\192.0.2.1\share";

    [Fact]
    public Task The_window_does_not_wait_for_a_computer_that_is_switched_off() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        test.Main.Close();
        var store = new SettingsStore(test.Temp["config"]);
        SessionState session = store.LoadSession();
        session.Left = new PanelSession { Tabs = [new TabSession { Path = Silent + @"\dir" }] };
        store.Save(session);
        AppSettings settings = store.LoadSettings();
        settings.Toolbar.Insert(0, new ToolbarItem { Kind = ToolbarKind.Program, Target = Silent + @"\tool.exe" });
        store.Save(settings);

        long start = Environment.TickCount64;
        test.Show(new SettingsStore(test.Temp["config"]), []);
        await Ui.Until(() => test.Main.Right_.Tab.Listing is not null, "the other panel");
        Assert.InRange(Environment.TickCount64 - start, 0, 10000);
        test.Main.Close(); // the tab is kept although it was never shown
        Assert.Equal(Silent + @"\dir", new SettingsStore(test.Temp["config"]).LoadSession().Left.Tabs.Single().Path);

        test.Show(new SettingsStore(test.Temp["config"]), []);
        FilePanel panel = test.Main.Left_;
        await Ui.Until(() =>
        {
            foreach (MessageDialog error in Application.Current.Windows.OfType<MessageDialog>().ToList()) error.Close(); // comes at once on a computer without a network
            if (panel.Status.Text.StartsWith("Loading")) panel.CancelLoading(); // Esc
            return panel.Tab.Listing is not null;
        }, "a directory that exists");
        Assert.Equal(Path.GetPathRoot(Environment.SystemDirectory), panel.Tab.Path);
    });

    [Fact]
    public Task Drive_buttons_lead_back_to_the_last_directory() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        if (test.Temp.Network("right") is not { } unc) return;
        FilePanel panel = test.Main.Left_;
        string root = Path.GetPathRoot(test.Temp.Path)!, sub = test.Temp[@"left\sub"];
        panel.CloseTab(panel.Tabs[0]); // the home directory, which lies on the same drive
        await panel.NavigateAsync(sub);
        await panel.NavigateAsync(unc);
        panel.OpenDrive(root);
        await Ui.Until(() => panel.Tab.Path == sub, "the last directory");
        await panel.NavigateAsync(unc);
        Directory.Delete(sub, true);
        panel.OpenDrive(root);
        await Ui.Until(() => panel.Tab.Path == root, "the top of the drive");
        string there = NetworkDrive.LocalPath(unc), letter = there[..2];
        Assert.True(PathUtil.IsRemote(there));
        Assert.Equal(there, NetworkDrive.LocalPath(unc));
        // When something else has got the letter, no command may run there.
        const int remove = 2, noBroadcast = 8;
        Assert.True(DefineDosDevice(noBroadcast, letter, test.Temp.Path));
        try { Assert.NotEqual(letter, NetworkDrive.LocalPath(unc)[..2]); }
        finally { DefineDosDevice(remove | noBroadcast, letter, test.Temp.Path); }
        NetworkDrive.ReleaseAll();
        Assert.DoesNotContain(letter + "\\", Environment.GetLogicalDrives());
    });

    private const int RawTarget = 1, RemoveExactly = 6, NoBroadcast = 8;

    private static char[] FreeLetters() => [.. Enumerable.Range(0, 23).Select(i => (char)('Z' - i)).Where(c => Drives.Target(c) is null)];

    [Fact]
    public void Letters_of_drives_that_are_away_are_taken_last()
    {
        char[] free = FreeLetters();
        if (free.Length < 3) return;
        string share = $@"\\localhost\aleste-test-{Environment.ProcessId}";
        var before = NetworkDrive.Remembered;
        try
        {
            NetworkDrive.Remembered = () => [free[0], free[1]];
            Assert.Equal($@"{free[2]}:\d\e", NetworkDrive.LocalPath(share + @"1\d\e"));
            NetworkDrive.Remembered = () => free;
            Assert.Equal($@"{free[0]}:\", NetworkDrive.LocalPath(share + "2")); // better than none
        }
        finally
        {
            NetworkDrive.Remembered = before;
            NetworkDrive.ReleaseAll();
        }
        Assert.All(free, c => Assert.Null(Drives.Target(c)));
        // Every letter of a drive that is connected again at the next logon.
        using var network = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Network");
        Assert.Subset(before().ToHashSet(), (network?.GetSubKeyNames() ?? []).Select(n => char.ToUpperInvariant(n[0])).ToHashSet());
    }

    [Fact]
    public void Letters_of_another_window_are_hidden_and_shared()
    {
        char[] free = FreeLetters();
        if (free.Length < 2) return;
        string share = $@"localhost\aleste-test-{Environment.ProcessId}", own = Drives.OwnTarget + share, users = @"\??\UNC\" + share;
        string theirs = $"{free[0]}:", left = $"{free[1]}:";
        bool Shown(string letter) => Drives.All().Any(d => d.Name == letter + "\\");
        try
        {
            Assert.True(DefineDosDevice(RawTarget | NoBroadcast, theirs, users)); // as with "subst"
            Assert.True(DefineDosDevice(RawTarget | NoBroadcast, left, own));
            Assert.Equal((true, false), (Shown(theirs), Shown(left)));
            Assert.Equal(left + @"\d", NetworkDrive.LocalPath(@"\\" + share.ToUpperInvariant() + @"\d"));
            NetworkDrive.ReleaseAll();
            Assert.Equal((users, own), (Drives.Target(theirs[0]), Drives.Target(left[0]))); // the other window still has it
        }
        finally
        {
            NetworkDrive.ReleaseAll();
            DefineDosDevice(RawTarget | RemoveExactly | NoBroadcast, theirs, users);
            DefineDosDevice(RawTarget | RemoveExactly | NoBroadcast, left, own);
        }
        Assert.Equal((null, null), (Drives.Target(theirs[0]), Drives.Target(left[0])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Nothing_is_lost_when_two_letters_lead_to_one_directory(bool move)
    {
        using var temp = new TempDirectory();
        string file = temp.File(@"photos\a.jpg", "only copy");
        if (FreeLetters() is not [.., var free]) return;
        string letter = $"{free}:";
        Assert.True(DefineDosDevice(NoBroadcast, letter, temp["photos"]));
        try
        {
            foreach (var (source, target, error) in new[] { (file, letter + @"\a.jpg", "Source and target are the same"), (letter + @"\a.jpg", file, "Source and target are the same"), (temp["photos"], letter + @"\photos", "A directory cannot be") })
            {
                var operation = new TransferOperation([new TransferItem(source, target)], move) { Prompts = new FakePrompts(), Policy = ConflictChoice.OverwriteAll };
                operation.Run();
                Assert.StartsWith(error, operation.Error?.Message);
            }
            Assert.Equal([file], Directory.GetFileSystemEntries(temp["photos"]));
            Assert.Equal("only copy", File.ReadAllText(file));
        }
        finally { DefineDosDevice(2 | NoBroadcast, letter, temp["photos"]); }
    }

    /// <summary>As on a server where the user has rights for a directory, but not for the top of the share.</summary>
    [Fact]
    public void Renaming_works_below_a_root_that_is_closed()
    {
        using var temp = new TempDirectory();
        foreach (string name in new[] { "a.txt", "taken.txt" }) temp.File($@"outer\root\dept\{name}");
        if (FreeLetters() is not [.., var free]) return;
        string letter = $"{free}:", there = letter + @"\dept\";
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes, AccessControlType.Deny);
        DirectoryInfo[] closed = [new(temp[@"outer\root"]), new(temp["outer"])];
        void Change(Action<DirectorySecurity> change)
        {
            foreach (DirectoryInfo directory in closed) { DirectorySecurity rights = directory.GetAccessControl(AccessControlSections.Access); change(rights); directory.SetAccessControl(rights); }
        }
        Assert.True(DefineDosDevice(NoBroadcast, letter, closed[0].FullName));
        try
        {
            Change(r => r.AddAccessRule(rule));
            Assert.False(Directory.Exists(letter + "\\"));
            var items = new List<FileItem> { NativeFind.Get(there + "a.txt")! };
            Assert.True(TakenNames.Read(items).Contains(there + "taken.txt"));
            var (done, errors) = RenameEngine.Execute([new RenameRow(items[0], "b.txt", null)]);
            Assert.Empty(errors);
            Assert.Equal("b.txt", Assert.Single(RenameEngine.ReadAgain(items, done)).Name);
            Assert.Empty(RenameEngine.Undo(done).Errors);
            Assert.NotNull(NativeFind.Get(there + "a.txt"));
        }
        finally
        {
            Change(r => r.RemoveAccessRuleAll(rule));
            DefineDosDevice(2 | NoBroadcast, letter, closed[0].FullName);
        }
    }

    [Fact]
    public Task Marking_says_when_a_pattern_is_too_slow() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => temp.File(@"left\" + new string('a', 60) + "!"), s => s.SearchTemplates.Add(new SearchQuery { Name = "slow", NameIsRegex = true, Masks = "^(?!x)(a+)+$" }));
        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_MarkPlus", ">slow"));
        MessageDialog message = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(message), t => t.Text.Contains("takes too long"));
        await Ui.Click(message, "OK");
        await Closed<MessageDialog>();
    });

    [Fact]
    public Task Marking_by_template_looks_into_the_files() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files, s => s.SearchTemplates.Add(new SearchQuery { Name = "with text", Masks = "*.txt", Text = "amma" }));
        await test.Main.RunCommandAsync("cm_MarkPlus", ">with text");
        Assert.Equal(["gamma.txt"], test.Main.Left_.Tab.View.Where(i => i.IsSelected).Select(i => i.Name));
    });

    [Fact]
    public Task The_viewer_selects_and_finds_whole_characters() => ui.Run(async () =>
    {
        using var temp = new TempDirectory();
        var view = new ByteView();
        var window = new Window { Content = view, Width = 600, Height = 400, Left = -20000, Top = 0, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            long[] Offsets(string content, Encoding encoding, int count)
            {
                File.WriteAllText(temp["t.txt"], content, encoding);
                view.Open(temp["t.txt"]);
                view.UpdateLayout();
                double width = Theme.Current.MonoText.CharWidth;
                return [.. Enumerable.Range(0, count).Select(i => view.OffsetAt(new Point(4 + i * width, 2)))];
            }
            Assert.Equal([0, 1, 3, 4], Offsets("aÖffnung", new UTF8Encoding(false), 4));
            Assert.Equal([0, 0, 4, 5], Offsets("😀xy", new UTF8Encoding(false), 4));
            Assert.Equal([2, 4, 6, 8], Offsets("aÖffnung", Encoding.Unicode, 4));

            File.WriteAllText(temp["reg.txt"], "xx word, word, word", Encoding.Unicode);
            view.Open(temp["reg.txt"]);
            for (int i = 0; i < 3; i++) Assert.True(await view.FindAsync("word", false, false, default));
            Assert.Equal("word", view.SelectedText());
            Assert.False(await view.FindAsync("word", false, false, default));

            // More letters: the place that is selected may still be the right one. In a long file, the block that is read ends there.
            foreach (Encoding encoding in new[] { new UTF8Encoding(false), Encoding.Unicode })
            {
                File.WriteAllText(temp["long.txt"], "word1 " + new string('ü', 1_500_000) + " word word1 word", encoding);
                view.Open(temp["long.txt"]);
                Assert.True(await view.FindAsync("word", false, true, default, fromEdge: true));
                Assert.True(await view.FindAsync("word", false, true, default));
                Assert.True(await view.FindAsync("word1", false, true, default));
                Assert.Equal("word1", view.SelectedText());
                Assert.True(await view.FindAsync("word", false, false, default));
                Assert.Equal("word", view.SelectedText());
                Assert.True(await view.FindAsync("WORD1", false, false, default));
                Assert.Equal("word1", view.SelectedText());
                Assert.False(await view.FindAsync("word1", false, false, default));
                Assert.True(await view.FindAsync("word1", false, true, default));
                Assert.Equal(0, view.Top);
            }

            // Bytes that are no UTF-8, whole characters and cut ones.
            File.WriteAllBytes(temp["odd.txt"], [.. Enumerable.Repeat((byte)0xFC, 50), .. "ü€😀"u8, 0xE2, 0x82, 0x41, 0xF0, 0x9F, 0xC3, 0xED, 0xA0, 0x80, .. "needle"u8, 0xFC, 0xFC, .. "needle"u8]);
            view.Open(temp["odd.txt"]);
            view.Encoding = TextEncoding.Utf8;
            Assert.True(await view.FindAsync("needle", false, false, default));
            Assert.Equal("needle", view.SelectedText());
            Assert.True(await view.FindAsync("needle", false, false, default));
            Assert.Equal("needle", view.SelectedText());
            Assert.True(await view.FindAsync("needle", false, true, default));
            Assert.Equal("needle", view.SelectedText());

            if (TextEncoding.Ansi.GetString(TextEncoding.Ansi.GetBytes("Müller")) != "Müller") return;
            File.WriteAllText(temp["ansi.log"], string.Concat(Enumerable.Repeat("plain text\r\n", 2000)) + "Müller", TextEncoding.Ansi);
            view.Open(temp["ansi.log"]);
            await Ui.Until(() => view.Encoding == TextEncoding.Ansi, "the encoding");
            Assert.True(await view.FindAsync("müller", false, false, default));
            File.Delete(temp["ansi.log"]); // viewing must not lock files
        }
        finally { window.Close(); view.Dispose(); }
    });
}
