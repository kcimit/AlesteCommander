using System.ComponentModel;
using System.IO;
using AlesteCommander.Commands;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Rename;
using AlesteCommander.Core.Search;
using AlesteCommander.Core.Settings;
using AlesteCommander.Dialogs;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Tests;

/// <summary>Stands in for the main window and remembers what the view models asked of it.</summary>
public sealed class FakeHost : IAppHost
{
    public FakeHost(string config)
    {
        Store = new SettingsStore(config);
        Commands.Add("cm_Copy", "Copy", "Files", (string _) => { });
        Commands.Add("cm_Refresh", "Refresh", "View", (string _) => { });
        Commands.Add("cm_Options", "Settings", "Tools", (string _) => { });
    }

    public List<string> Log { get; } = [];
    public AppSettings Settings { get; private set; } = AppSettings.CreateDefault();
    public SessionState Session { get; } = new();
    public SettingsStore Store { get; }
    public CommandRegistry Commands { get; } = new();
    public OperationManager Operations { get; } = new();
    public (string Title, string Path) ActiveDirectory => ("here", @"C:\here");

    public void SaveSettings() => Log.Add("save");
    public void ReplaceSettings(AppSettings settings) { Settings = settings; Log.Add("replace"); }
    public void RegisterScripts() => Log.Add("scripts");
    public void RefreshPanels(IReadOnlyList<(string From, string To)>? renamed = null) => Log.Add(renamed is null ? "refresh" : $"refresh {renamed.Count} renamed");
    public void OpenExternally(string path) => Log.Add("open " + path);
    public Task EditFileAsync(string path) { Log.Add("edit " + path); return Task.CompletedTask; }
    public Task GoToAsync(string directory, string name) { Log.Add($"go to {directory} {name}"); return Task.CompletedTask; }
    public Task ShowResultsAsync(IReadOnlyList<FileItem> items, string origin) { Log.Add($"show {items.Count} from {origin}"); return Task.CompletedTask; }
    public Task<string?> FetchAsync(FileItem file) { Log.Add("fetch " + file.FullPath); return Task.FromResult<string?>(@"C:\copy\" + file.Name); }
}

public sealed class FakeDialogs : IDialogs
{
    public List<string> Messages { get; } = [];
    public List<string> Questions { get; } = [];
    public bool Agree { get; set; } = true;
    public string? Answer { get; set; }
    public object? Picked { get; set; }
    public (IReadOnlyList<string> Files, int Index)? Viewed { get; private set; }

    public IOperationPrompts Prompts { get; } = new FakePrompts();
    public void Message(string title, string text) => Messages.Add(text);
    public bool Confirm(string title, string text, string action) { Questions.Add(text); return Agree; }
    public int Chosen { get; set; }
    public int Choose(string title, string text, params string[] buttons) { Questions.Add(text); return Chosen; }
    public string? Ask(string title, string prompt, string text = "", bool multiline = false) { Questions.Add(text); return Answer; }
    public object? Pick(string title, IReadOnlyList<PickerItem> items) => Picked;
    public void View(IReadOnlyList<string> files, int index) => Viewed = (files, index);
}

/// <summary>The logic of search, multi-rename, synchronize and settings, without any window.</summary>
public sealed class ViewModelTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeHost _host;
    private readonly FakeDialogs _dialogs = new();

    public ViewModelTests() => _host = new FakeHost(_temp["config"]);

    public void Dispose() => _temp.Dispose();

    private static List<string> Changes(INotifyPropertyChanged source)
    {
        var names = new List<string>();
        source.PropertyChanged += (_, e) => names.Add(e.PropertyName!);
        return names;
    }

    // ---------------------------------------------------------------- search

    private SearchViewModel Search() => new(_host, _dialogs, _temp["data"]);

    [Fact]
    public async Task Search_finds_files_and_offers_them()
    {
        _temp.File(@"data\one.txt", "needle here");
        _temp.File(@"data\sub\two.txt", "nothing");
        _temp.File(@"data\three.log", "needle");
        SearchViewModel search = Search();
        bool found = false, closed = false;
        search.Found += () => found = true;
        search.CloseRequested += () => closed = true;
        search.Mask = "*.txt";
        Assert.Equal("Start (F9)", search.StartText);

        await search.SearchAsync();
        Assert.Equal(["one.txt", "two.txt"], search.Hits.Select(h => h.Name).Order());
        Assert.StartsWith("2 found, ", search.Status);
        Assert.True(found);
        Assert.False(search.IsRunning);
        Assert.Equal(["*.txt"], _host.Session.MaskHistory);

        search.Text = "needle";
        await search.SearchAsync();
        SearchHit hit = Assert.Single(search.Hits);
        Assert.Equal(_temp["data"], hit.Directory);
        search.ViewCommand.Execute();
        Assert.Equal([_temp[@"data\one.txt"]], _dialogs.Viewed!.Value.Files);
        search.EditCommand.Execute();
        Assert.Contains("edit " + _temp[@"data\one.txt"], _host.Log);
        Assert.False(closed);
        search.ShowInPanelCommand.Execute();
        Assert.True(closed);
        Assert.Contains("show 1 from " + _temp["data"], _host.Log);
        search.GoToCommand.Execute();
        Assert.Contains($"go to {_temp["data"]} one.txt", _host.Log);
    }

    [Fact]
    public async Task Results_belong_to_the_directory_that_was_searched()
    {
        _temp.File(@"data\one;two\a.txt");
        SearchViewModel search = Search();
        search.Path = _temp[@"data\one;two"];
        await search.SearchAsync();
        search.Path = "something else"; // typed after the search
        search.ShowInPanelCommand.Execute();
        search.Path = $"\"{_temp["data"]}\\.\\one;two\";";
        await search.SearchAsync();
        search.ShowInPanelCommand.Execute();
        Assert.Equal(2, _host.Log.Count(l => l == "show 1 from " + _temp[@"data\one;two"]));
    }

    [Fact]
    public async Task Search_rejects_text_that_is_no_number()
    {
        _temp.Dir("data");
        SearchViewModel search = Search();
        search.SizeFrom = "big";
        await search.SearchAsync();
        Assert.Equal("Not a number: big", Assert.Single(_dialogs.Messages));
        Assert.Empty(_host.Session.MaskHistory);
        (search.SizeFrom, search.Age) = ("", "1.5");
        await search.SearchAsync();
        Assert.Equal("Not a whole number: 1.5", _dialogs.Messages[1]);
        (search.Age, search.NameIsRegex, search.Mask) = ("", true, "(");
        await search.SearchAsync();
        Assert.Equal(3, _dialogs.Messages.Count);
    }

    [Fact]
    public async Task Search_says_when_it_cannot_read_the_directory()
    {
        SearchViewModel search = Search();
        search.Path = _temp["none"];
        await search.SearchAsync();
        Assert.Contains(_temp["none"], Assert.Single(_dialogs.Messages));
        Assert.StartsWith("0 found, ", search.Status);
        search.Path = " ";
        await search.SearchAsync();
        Assert.Equal("Enter the directory to search in.", _dialogs.Messages[1]);
    }

    [Fact]
    public async Task Search_says_when_a_pattern_is_too_slow()
    {
        _temp.File(@"data\" + new string('a', 60) + "!");
        SearchViewModel search = Search();
        (search.NameIsRegex, search.Mask) = (true, "^(?!x)(a+)+$");
        await search.SearchAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains("takes too long", Assert.Single(_dialogs.Messages));
        Assert.StartsWith("Stopped. 0 found", search.Status);
        Assert.False(search.IsRunning);
    }

    [Fact]
    public void Search_units_and_empty_mask()
    {
        SearchViewModel search = Search();
        (search.Mask, search.SizeFrom, search.SizeTo, search.Age, search.AgeUnit, search.Depth) = ("  ", "2", "", "3", AgeUnit.Weeks, 1);
        SearchQuery query = search.Build();
        Assert.Equal(("*", 2L << 20, (long?)null, 3, AgeUnit.Weeks, 0), (query.Masks, query.SizeFrom, query.SizeTo, query.NotOlderThan, query.NotOlderThanUnit, query.Depth));
        search.SizeUnit = 0;
        Assert.Equal(2, search.Build().SizeFrom);
        search.Depth = 0;
        Assert.Equal(-1, search.Build().Depth);
    }

    [Fact]
    public void Search_templates_are_saved_loaded_and_deleted()
    {
        _host.Settings.SearchTemplates.Clear();
        SearchViewModel search = Search();
        Assert.Equal(["(none)"], search.Templates);
        (search.Mask, search.SizeTo, search.TextIsRegex, search.Text) = ("*.cs", "1", true, "a.b");
        SearchQuery saved = search.Build();
        _dialogs.Answer = "code";
        search.SaveTemplateCommand.Execute();
        Assert.Equal(["(none)", "code"], search.Templates);
        Assert.Equal(1, search.SelectedTemplate);
        Assert.Equal("", _host.Settings.SearchTemplates[0].StartPath); // a template is not tied to a directory
        Assert.Contains("save", _host.Log);

        SearchViewModel other = Search();
        other.SelectedTemplate = 1;
        Assert.Equal(saved, other.Build());
        other.DeleteTemplateCommand.Execute();
        Assert.Equal(["(none)"], other.Templates);
        Assert.Equal((0, "*.cs"), (other.SelectedTemplate, other.Mask));
        other.DeleteTemplateCommand.Execute(); // nothing left, nothing happens
        Assert.Empty(_host.Settings.SearchTemplates);
    }

    [Fact]
    public async Task Search_can_be_stopped()
    {
        for (int i = 0; i < 300; i++) _temp.File($@"data\{i}\f.bin", new string('x', 20000));
        SearchViewModel search = Search();
        search.Text = "not there";
        Task run = search.SearchAsync();
        Assert.True(search.IsRunning);
        Assert.Equal("Stop (Esc)", search.StartText);
        search.StartCommand.Execute(); // the same button stops it
        await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.StartsWith("Stopped. ", search.Status);
        Assert.False(search.IsRunning);
    }

    // ---------------------------------------------------------------- multi-rename

    /// <summary>Waits until the names in the directories are known. Without a window there is no thread to which the model could return, and it would change during the test.</summary>
    private MultiRenameViewModel Rename(params string[] names) => Renaming(names.Select(n => NativeFind.Get(_temp.File(@"data\" + n, n))!).ToList());

    private MultiRenameViewModel Renaming(List<FileItem> items) => Task.Run(async () =>
    {
        var model = new MultiRenameViewModel(_host, _dialogs, items);
        await model.Checked;
        return model;
    }).GetAwaiter().GetResult();

    [Fact]
    public void Rename_preview_follows_every_change()
    {
        MultiRenameViewModel rename = Rename("a.TXT", "b.txt");
        Assert.Equal("0 of 2 will be renamed", rename.Status);
        Assert.False(rename.RenameCommand.CanExecute());
        rename.NameMask = "file[C]";
        Assert.Equal(["file1.TXT", "file2.txt"], rename.Lines.Select(l => l.New));
        Assert.True(rename.RenameCommand.CanExecute());
        (rename.CounterStart, rename.CounterStep, rename.CounterWidth, rename.ExtensionCase) = ("5", "10", "3", CaseStyle.Lower);
        Assert.Equal(["file005.txt", "file015.txt"], rename.Lines.Select(l => l.New));
        rename.CounterWidth = "x"; // not a number: the default
        Assert.Equal("file5.txt", rename.Lines[0].New);
        rename.NameMask = "same";
        Assert.Equal("0 of 2 will be renamed, 2 cannot be", rename.Status);
        Assert.Equal("Duplicate name", rename.Lines[0].Note);
        rename.ResetCommand.Execute();
        Assert.Equal(("[N]", "1", "unchanged"), (rename.NameMask, rename.CounterStart, rename.Lines[0].Note));
    }

    [Fact]
    public void A_pattern_that_takes_too_long_renames_nothing()
    {
        MultiRenameViewModel rename = Rename(new string('a', 60) + "!.txt", "b.txt");
        (rename.Regex, rename.Find, rename.Replace) = (true, "a+", "x");
        Assert.Equal("1 of 2 will be renamed", rename.Status);
        rename.Find = "(a+)+$";
        Assert.Equal("0 of 2 will be renamed, 2 cannot be", rename.Status);
        Assert.Equal("The pattern takes too long", rename.Lines[0].Note);
        Assert.False(rename.RenameCommand.CanExecute());
    }

    [Fact]
    public void Loading_a_preset_makes_one_preview()
    {
        _host.Settings.RenamePresets.Add(new RenamePreset { Name = "p", NameMask = "x[N]", Find = "a", Replace = "b", CounterWidth = 4, CaseSensitive = true });
        MultiRenameViewModel rename = Rename("a.txt");
        var changes = Changes(rename);
        rename.SelectedPreset = 1;
        Assert.Equal("xb.txt", rename.Lines[0].New);
        Assert.Single(changes, nameof(rename.Lines));
        _dialogs.Answer = "q";
        rename.SavePresetCommand.Execute();
        Assert.Equal(["(none)", "p", "q"], rename.Presets);
        Assert.Equal(_host.Settings.RenamePresets[0] with { Name = "q" }, _host.Settings.RenamePresets[1]);
        rename.DeletePresetCommand.Execute();
        Assert.Equal(["(none)", "p"], rename.Presets);
    }

    [Fact]
    public async Task Rename_and_undo()
    {
        MultiRenameViewModel rename = Rename("a.txt", "b.txt");
        rename.NameMask = "n[C]";
        Assert.False(rename.UndoCommand.CanExecute());
        await rename.RenameAsync();
        Assert.True(File.Exists(_temp[@"data\n1.txt"]) && File.Exists(_temp[@"data\n2.txt"]));
        Assert.Equal(("2 renamed", "[N]"), (rename.Status, rename.NameMask));
        Assert.Equal(["n1.txt", "n2.txt"], rename.Lines.Select(l => l.Old));
        Assert.True(rename.UndoCommand.CanExecute());
        Assert.Contains("refresh 2 renamed", _host.Log);
        await rename.UndoAsync();
        Assert.True(File.Exists(_temp[@"data\a.txt"]) && File.Exists(_temp[@"data\b.txt"]));
        Assert.Equal(["a.txt", "b.txt"], rename.Lines.Select(l => l.Old));
        Assert.False(rename.UndoCommand.CanExecute());
    }

    [Fact]
    public async Task Names_that_exist_are_known_without_asking_for_each()
    {
        _temp.File(@"data\taken.txt");
        MultiRenameViewModel rename = Rename("a.txt", "b.txt");
        rename.NameMask = "Taken";
        Assert.Equal("Duplicate name", rename.Lines[0].Note);
        rename = Rename("a.txt");
        rename.NameMask = "Taken";
        Assert.Equal(("Already exists", false), (rename.Lines[0].Note, rename.RenameCommand.CanExecute()));
        rename.NameMask = "late";
        Assert.True(rename.RenameCommand.CanExecute());
        _temp.File(@"data\late.txt", "of another program"); // the preview cannot know it
        _dialogs.Agree = false;
        await rename.RenameAsync();
        Assert.Contains("1 file(s) cannot be renamed", Assert.Single(_dialogs.Questions));
        Assert.Equal(("Already exists", "a.txt"), (rename.Lines[0].Note, File.ReadAllText(_temp[@"data\a.txt"])));
        rename.NameMask = "free";
        await rename.RenameAsync();
        rename.NameMask = "late";
        Assert.Equal("Already exists", rename.Lines[0].Note); // read again after renaming
        rename.NameMask = "a";
        Assert.Equal("", rename.Lines[0].Note);
    }

    [Fact]
    public async Task What_could_not_be_undone_can_be_tried_again()
    {
        MultiRenameViewModel rename = Rename("a.txt", "b.txt", "c.txt");
        rename.NameMask = "n[C]";
        await rename.RenameAsync();
        File.Move(_temp[@"data\n1.txt"], _temp["away.txt"]);
        _temp.File(@"data\b.txt", "in the way");
        await rename.UndoAsync();
        Assert.Equal("1 renamed, 2 failed", rename.Status);
        string message = Assert.Single(_dialogs.Messages);
        Assert.Contains("n1.txt → a.txt: The file was not found.", message);
        Assert.Contains("n2.txt → b.txt: ", message);
        Assert.True(File.Exists(_temp[@"data\c.txt"]) && rename.UndoCommand.CanExecute());

        // A renaming in which nothing succeeds does not make it forget that.
        using (File.Open(_temp[@"data\c.txt"], FileMode.Open, FileAccess.Read, FileShare.None))
        {
            rename.NameMask = "x[N]";
            await using (File.Open(_temp[@"data\n2.txt"], FileMode.Open, FileAccess.Read, FileShare.None)) await rename.RenameAsync();
        }
        Assert.Equal("0 renamed, 2 failed", rename.Status);

        File.Move(_temp["away.txt"], _temp[@"data\n1.txt"]);
        File.Delete(_temp[@"data\b.txt"]);
        await rename.UndoAsync();
        Assert.Equal(("2 renamed", false), (rename.Status, rename.UndoCommand.CanExecute()));
        Assert.Equal(["a.txt", "b.txt", "c.txt"], Directory.GetFiles(_temp["data"]).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void Files_of_a_share_that_does_not_answer_stay_in_the_list()
    {
        FileItem here = NativeFind.Get(_temp.File("here.txt"))!, gone = new() { Name = "gone.txt", FullPath = _temp["gone.txt"] }, away = new() { Name = "away.txt", FullPath = @"\\localhost\no such share\d\away.txt", Length = 5 };
        var items = RenameEngine.ReadAgain([here, gone, away], [(away.FullPath, @"\\localhost\no such share\d\new.txt")]);
        Assert.Equal([("here.txt", 4), ("new.txt", 5)], items.Select(i => (i.Name, (int)i.Length)));
        var (done, errors, left) = RenameEngine.Undo([(away.FullPath, @"\\localhost\no such share\d\new.txt")]);
        Assert.Empty(done);
        Assert.Equal((1, 1), (errors.Count, left.Count));
    }

    [Fact]
    public async Task Names_that_differ_only_in_case_are_two_files()
    {
        if (_temp.CaseSensitive("linux") is not { } directory) return;
        foreach (string name in new[] { "README", "readme", "Other" }) File.WriteAllText(Path.Combine(directory, name), name);
        MultiRenameViewModel rename = Renaming([NativeFind.Get(Path.Combine(directory, "README"))!, NativeFind.Get(Path.Combine(directory, "readme"))!]);
        rename.NameMask = "[C]";
        await rename.RenameAsync();
        Assert.Equal("2 renamed", rename.Status);
        Assert.Equal(["1", "2"], rename.Lines.Select(l => l.Old));
        Assert.Equal(("README", "readme"), (File.ReadAllText(Path.Combine(directory, "1")), File.ReadAllText(Path.Combine(directory, "2"))));
        await rename.UndoAsync();
        Assert.Equal(["Other", "README", "readme"], Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        MultiRenameViewModel one = Renaming([NativeFind.Get(Path.Combine(directory, "README"))!]);
        one.NameMask = "other"; // there is only "Other"
        Assert.Equal("", one.Lines[0].Note);
        one.NameMask = "Other";
        Assert.Equal("Already exists", one.Lines[0].Note);
    }

    [Fact]
    public void Followed_paths_ignore_case_as_long_as_it_tells_nothing_apart()
    {
        Assert.Equal(@"c:\d\new", RenameEngine.Paths([(@"C:\D\old", @"c:\d\new")], [@"c:\d\old"])[@"c:\d\old"]);
        var paths = RenameEngine.Paths([(@"c:\d\README", @"c:\d\1"), (@"c:\d\readme", @"c:\d\2")], []);
        Assert.Equal((@"c:\d\1", @"c:\d\2"), (paths[@"c:\d\README"], paths[@"c:\d\readme"]));
        Assert.False(RenameEngine.Paths([(@"c:\d\README", @"c:\d\1")], [@"c:\d\README", @"c:\d\readme"]).ContainsKey(@"c:\d\readme"));
    }

    [Fact]
    public void Presets_and_templates_are_found_by_name_when_another_window_changed_them()
    {
        _host.Settings.RenamePresets.AddRange(new[] { "A", "B", "C" }.Select(n => new RenamePreset { Name = n, NameMask = n }));
        MultiRenameViewModel first = Rename("a.txt"), second = Rename("a.txt");
        first.SelectedPreset = 1;
        first.DeletePresetCommand.Execute();
        second.SelectedPreset = 2;
        Assert.Equal("B", second.NameMask);
        second.NameMask = "mine";
        second.RenewPresets();
        Assert.Equal(("B", "mine", 3), (second.Presets[second.SelectedPreset], second.NameMask, second.Presets.Count));
        first.RenewPresets(); // nothing new
        first.SelectedPreset = 2;
        first.DeletePresetCommand.Execute();
        Assert.Equal(["B"], _host.Settings.RenamePresets.Select(p => p.Name));
        first.SelectedPreset = 1;
        second.DeletePresetCommand.Execute();
        first.DeletePresetCommand.Execute(); // is gone already
        Assert.Empty(_host.Settings.RenamePresets);
        Assert.Equal((0, "(none)"), (first.SelectedPreset, Assert.Single(first.Presets)));

        _host.Settings.SearchTemplates = [.. new[] { "A", "B", "C" }.Select(n => new SearchQuery { Name = n, Masks = n })];
        SearchViewModel one = Search(), two = Search();
        one.SelectedTemplate = 1;
        one.DeleteTemplateCommand.Execute();
        two.SelectedTemplate = 2;
        Assert.Equal("B", two.Mask);
        two.RenewTemplates();
        Assert.Equal("B", two.Templates[two.SelectedTemplate]);
        two.DeleteTemplateCommand.Execute();
        Assert.Equal(["C"], _host.Settings.SearchTemplates.Select(t => t.Name));
    }

    [Fact]
    public async Task Edited_names_are_checked_and_errors_are_confirmed()
    {
        MultiRenameViewModel rename = Rename("a.txt", "b.txt", "c.txt");
        _dialogs.Answer = "only one";
        rename.EditNamesCommand.Execute();
        Assert.Equal("3 names are needed, but there are 1.", Assert.Single(_dialogs.Messages));
        _dialogs.Answer = "x.txt\r\ny?.txt\r\nc.txt\r\n";
        rename.EditNamesCommand.Execute();
        Assert.Equal("1 of 3 will be renamed, 1 cannot be  (edited names)", rename.Status);
        _dialogs.Agree = false;
        await rename.RenameAsync();
        Assert.True(File.Exists(_temp[@"data\a.txt"])); // not confirmed
        _dialogs.Agree = true;
        await rename.RenameAsync();
        Assert.True(File.Exists(_temp[@"data\x.txt"]) && File.Exists(_temp[@"data\b.txt"]));
    }

    // ---------------------------------------------------------------- synchronize

    private SyncViewModel Sync()
    {
        _temp.File(@"left\same.txt", "same");
        _temp.File(@"right\same.txt", "same");
        File.SetLastWriteTimeUtc(_temp[@"left\same.txt"], new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(_temp[@"right\same.txt"], new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _temp.File(@"left\new.txt", "newer");
        _temp.File(@"right\new.txt", "old");
        File.SetLastWriteTimeUtc(_temp[@"right\new.txt"], new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _temp.File(@"left\deep\left.txt", "left");
        _temp.File(@"right\right.txt", "right");
        return new SyncViewModel(_host, _dialogs, _temp["left"], _temp["right"]);
    }

    private static string Show(SyncViewModel sync) => string.Join(" ", sync.Lines.Select(l => $"{l.Name}{l.Arrow}"));

    [Fact]
    public async Task Other_options_need_a_new_comparison()
    {
        SyncViewModel sync = Sync();
        sync.Mirror = true;
        await sync.CompareAsync();
        Assert.Contains("DELETE on the right: 1", sync.Status);
        foreach (Action change in new Action[] { () => sync.Mirror = false, () => sync.Mask = "*.txt", () => sync.Subdirectories = false, () => sync.ByContent = true, () => sync.IgnoreDate = true })
        {
            Assert.True(sync.SynchronizeCommand.CanExecute());
            change();
            Assert.Equal(("Press Compare.", 0, false), (sync.Status, sync.Lines.Count, sync.SynchronizeCommand.CanExecute()));
            await sync.SynchronizeAsync();
            Assert.Empty(_dialogs.Questions);
            await sync.CompareAsync();
        }
        Assert.True(File.Exists(_temp[@"right\right.txt"]));
    }

    [Fact]
    public async Task Compared_files_can_be_filtered_and_redirected()
    {
        SyncViewModel sync = Sync();
        Assert.Equal("Press Compare.", sync.Status);
        Assert.False(sync.SynchronizeCommand.CanExecute());
        await sync.CompareAsync();
        Assert.Equal(@"deep\left.txt→ new.txt→ right.txt←", Show(sync));
        Assert.StartsWith("4 files compared.  copy to the right: 2 (", sync.Status);
        sync.ShowEqual = true;
        Assert.Equal(@"deep\left.txt→ new.txt→ right.txt← same.txt=", Show(sync));
        (sync.ShowEqual, sync.ShowSingles) = (false, false);
        Assert.Equal("new.txt→", Show(sync));

        SyncLine line = sync.Lines[0];
        var changes = Changes(line);
        sync.Choose(SyncChoice.Reverse, [line]);
        Assert.Equal(("←", "Arrow"), (line.Arrow, Assert.Single(changes)));
        sync.Choose(SyncChoice.None, [line]);
        Assert.Equal("≠", line.Arrow);
        Assert.Equal("4 files compared, nothing to do.", sync.Status);
        Assert.False(sync.SynchronizeCommand.CanExecute());

        sync.ShowSingles = true;
        sync.Choose(SyncChoice.Reverse, sync.Lines);
        Assert.Equal(@"deep\left.txt✕ left new.txt≠ right.txt✕ right", Show(sync));
        Assert.Contains("DELETE on the left: 1", sync.Status);
        sync.Choose(SyncChoice.Reverse, sync.Lines);
        Assert.Equal(@"deep\left.txt→ new.txt≠ right.txt←", Show(sync));
        sync.Choose(SyncChoice.ToTheRight, sync.Lines);
        Assert.Equal(@"deep\left.txt→ new.txt→ right.txt≠", Show(sync));
        sync.Choose(SyncChoice.Default, sync.Lines);
        Assert.Equal(@"deep\left.txt→ new.txt→ right.txt←", Show(sync));
    }

    [Fact]
    public async Task Files_that_cannot_be_compared_are_pointed_out()
    {
        SyncViewModel sync = Sync();
        sync.ByContent = true;
        using (new FileStream(_temp[@"left\same.txt"], FileMode.Open, FileAccess.ReadWrite, FileShare.None)) await sync.CompareAsync();
        Assert.Contains("same.txt?", Show(sync));
        Assert.StartsWith("4 files compared.  1 could not be compared (?).  copy to the right: 2 (", sync.Status);
        Assert.Empty(_dialogs.Messages);
        sync.Choose(SyncChoice.None, sync.Lines);
        Assert.Equal("4 files compared, nothing to do.  1 could not be compared (?).", sync.Status);
    }

    [Fact]
    public async Task Only_visible_files_are_synchronized_after_a_question()
    {
        SyncViewModel sync = Sync();
        sync.ShowSingles = false;
        await sync.CompareAsync();
        _dialogs.Agree = false;
        await sync.SynchronizeAsync();
        Assert.Equal("old", File.ReadAllText(_temp[@"right\new.txt"]));
        Assert.StartsWith($"Left: {_temp["left"]}\nRight: {_temp["right"]}\n\ncopy to the right: 1 (", Assert.Single(_dialogs.Questions));
        _dialogs.Agree = true;
        await sync.SynchronizeAsync();
        Assert.Equal("newer", File.ReadAllText(_temp[@"right\new.txt"]));
        Assert.False(File.Exists(_temp[@"right\deep\left.txt"]));
        Assert.Empty(sync.Lines); // compared again
        Assert.False(sync.IsComparing);
    }

    [Fact]
    public async Task Files_that_changed_after_the_comparison_are_not_overwritten_or_deleted()
    {
        SyncViewModel sync = Sync();
        _temp.File(@"right\old.txt", "superfluous");
        sync.Mirror = true;
        await sync.CompareAsync();
        Assert.Contains("DELETE on the right: 2", sync.Status);
        File.WriteAllText(_temp[@"right\new.txt"], "edited after comparing");
        File.WriteAllText(_temp[@"right\right.txt"], "edited as well");
        _temp.File(@"right\deep\left.txt", "made meanwhile");

        var prompts = (FakePrompts)_dialogs.Prompts;
        prompts.ConflictAnswer = ConflictChoice.SkipAll;
        await sync.SynchronizeAsync();
        Assert.StartsWith("It is new, or was changed", Assert.Single(prompts.Notes));
        Assert.Equal(("edited after comparing", "made meanwhile", "edited as well"), (File.ReadAllText(_temp[@"right\new.txt"]), File.ReadAllText(_temp[@"right\deep\left.txt"]), File.ReadAllText(_temp[@"right\right.txt"])));
        Assert.EndsWith("not deleted:\n\n" + _temp[@"right\right.txt"], Assert.Single(_dialogs.Messages));
        Assert.False(File.Exists(_temp[@"right\old.txt"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Files_behind_a_link_do_not_count_as_missing(bool mirror)
    {
        SyncViewModel sync = Sync();
        string mine = _temp.File(@"real\report.txt", "new work"), backup = _temp.File(@"right\docs\report.txt", "old backup");
        _temp.Junction(@"left\docs", _temp["real"]);
        sync.Mirror = mirror;
        await sync.CompareAsync();
        Assert.Contains(@"docs\report.txt?", Show(sync));
        Assert.Contains("1 could not be compared (?).", sync.Status);
        await sync.SynchronizeAsync();
        Assert.Equal(("new work", "old backup"), (File.ReadAllText(mine), File.ReadAllText(backup)));

        // Who chooses all lines gets a question as well.
        ((FakePrompts)_dialogs.Prompts).ConflictAnswer = ConflictChoice.Skip;
        sync.Choose(SyncChoice.ToTheLeft, sync.Lines);
        await sync.SynchronizeAsync();
        Assert.Equal(("new work", "old backup"), (File.ReadAllText(mine), File.ReadAllText(backup)));
    }

    [Fact]
    public async Task Compared_files_are_forgotten_with_their_directories()
    {
        SyncViewModel sync = Sync();
        sync.Mirror = true;
        _temp.Dir("new");
        await sync.CompareAsync();
        Assert.True(sync.SynchronizeCommand.CanExecute());
        sync.Right = _temp["new"];
        Assert.Empty(sync.Lines);
        Assert.False(sync.SynchronizeCommand.CanExecute());
        await sync.SynchronizeAsync();
        Assert.True(File.Exists(_temp[@"right\right.txt"]));

        await sync.CompareAsync();
        Assert.NotEmpty(sync.Lines);
        Directory.Move(_temp["left"], _temp["elsewhere"]);
        await sync.CompareAsync();
        Assert.Single(_dialogs.Messages);
        Assert.Empty(sync.Lines);
        Assert.Empty(_dialogs.Questions);
    }

    [Fact]
    public async Task Missing_directory_is_reported()
    {
        var sync = new SyncViewModel(_host, _dialogs, _temp["none"], _temp["right"]);
        await sync.CompareAsync();
        Assert.Single(_dialogs.Messages);
        Assert.Equal(("", "Compare"), (sync.Status, sync.CompareText));
    }

    // ---------------------------------------------------------------- settings

    private static T Field<T>(IReadOnlyList<SettingField> fields, string label) where T : SettingField => fields.OfType<T>().First(f => f.Label == label);
    private static FlagField Flag(SettingsViewModel settings, string text) => ((FormPage)settings.Page).Fields.OfType<FlagField>().Single(f => f.Text == text);

    private SettingsViewModel Settings(string page)
    {
        var settings = new SettingsViewModel(_host, _dialogs, page);
        Assert.Equal(page, settings.SelectedPage);
        return settings;
    }

    [Fact]
    public void Settings_are_a_draft_until_they_are_applied()
    {
        Assert.Equal("Appearance", new SettingsViewModel(_host, _dialogs, "no such page").SelectedPage);
        SettingsViewModel settings = Settings("Appearance");
        bool closed = false;
        settings.CloseRequested += () => closed = true;
        Flag(settings, "Function key buttons").Value = true;
        Assert.True(settings.Draft.ShowFunctionKeys);
        Assert.False(_host.Settings.ShowFunctionKeys);
        settings.ApplyCommand.Execute();
        Assert.True(_host.Settings.ShowFunctionKeys);
        Flag(settings, "Function key buttons").Value = false;
        Assert.True(_host.Settings.ShowFunctionKeys); // what was applied is no part of the draft any more
        Assert.False(closed);
        settings.AcceptCommand.Execute();
        Assert.True(closed);
        Assert.False(_host.Settings.ShowFunctionKeys);
    }

    [Fact]
    public void Numbers_out_of_range_change_nothing()
    {
        SettingsViewModel settings = Settings("Appearance");
        TextField size = Field<TextField>(((FormPage)settings.Page).Fields, "Size");
        size.Text = "24";
        Assert.Equal(24, settings.Draft.FontSize);
        foreach (string text in new[] { "", "big", "5", "61" }) size.Text = text;
        Assert.Equal(24, settings.Draft.FontSize);
        ChoiceField weight = Field<ChoiceField>(((FormPage)settings.Page).Fields, "Weight");
        weight.Index = 4;
        weight.Index = -1;
        Assert.Equal("Bold", settings.Draft.FontWeight);
    }

    [Fact]
    public void Colors_are_taken_when_they_are_valid()
    {
        SettingsViewModel settings = Settings("Colors");
        ColorField cursor = Field<ColorField>(((FormPage)settings.Page).Fields, "Cursor");
        cursor.Text = "#12";
        Assert.Equal((false, "#808080", "#808080"), (cursor.IsValid, cursor.Color, settings.Draft.Colors.Cursor));
        cursor.Text = "";
        Assert.False(cursor.IsValid);
        cursor.Text = "#123456";
        Assert.Equal((true, "#123456", "#123456"), (cursor.IsValid, cursor.Color, settings.Draft.Colors.Cursor));
        var changes = Changes(settings);
        ((FormPage)settings.Page).Fields.OfType<ActionField>().Single().Actions[0].Command.Execute();
        Assert.Contains(nameof(settings.Page), changes);
        Assert.Equal("#808080", Field<ColorField>(((FormPage)settings.Page).Fields, "Cursor").Text);
    }

    [Fact]
    public void Lists_can_be_changed()
    {
        _host.Settings.HotDirectories.AddRange([new HotDirectory { Name = "a", Path = @"C:\a" }, new HotDirectory { Name = "", Path = @"C:\b" }]);
        SettingsViewModel settings = Settings("Favorites");
        var page = (ListPage)settings.Page;
        string Titles() => string.Join(" ", page.Entries.Select(e => e.Title));
        string Draft() => string.Join(" ", settings.Draft.HotDirectories.Select(d => d.Path));
        Assert.Equal((@"a C:\b", 0), (Titles(), page.SelectedIndex));

        page.AddCommand.Execute();
        Assert.Equal((@"a here C:\b", 1), (Titles(), page.SelectedIndex));
        var changes = Changes(page.Entries[1]);
        Field<TextField>(page.Editor, "Name").Text = "new";
        Assert.Contains("Title", changes);
        page.MoveDownCommand.Execute();
        Assert.Equal((@"a C:\b new", @"C:\a C:\b C:\here", 2), (Titles(), Draft(), page.SelectedIndex));
        page.MoveDownCommand.Execute();
        Assert.Equal(2, page.SelectedIndex);
        Assert.Equal("new", Field<TextField>(page.Editor, "Name").Text);
        page.RemoveCommand.Execute();
        Assert.Equal((@"a C:\b", @"C:\a C:\b", 1), (Titles(), Draft(), page.SelectedIndex));
        page.SelectedIndex = 0;
        page.RemoveCommand.Execute();
        Assert.Equal(@"C:\b", Field<TextField>(page.Editor, "Directory").Text); // the same index, but another entry
        page.RemoveCommand.Execute();
        page.RemoveCommand.Execute();
        Assert.Equal((-1, 0), (page.SelectedIndex, page.Editor.Count));
        page.AddCommand.Execute();
        Assert.Equal(("here", 0), (Titles(), page.SelectedIndex));
    }

    [Fact]
    public void Keys_used_twice_are_pointed_out()
    {
        _host.Settings.Hotkeys = [new HotkeyBinding { Keys = "F5", Command = "cm_Copy" }, new HotkeyBinding { Keys = "Ctrl+R", Command = "cm_Refresh" }];
        SettingsViewModel settings = Settings("Keyboard");
        var page = (ListPage)settings.Page;
        page.SelectedIndex = 1;
        Assert.Equal(("Ctrl+R", "Refresh  "), (page.Entries[1].Lead, page.Entries[1].Title));
        NoteField warning = page.Editor.OfType<NoteField>().Single(n => n.Style == NoteStyle.Warning);
        Assert.Equal("", warning.Text);
        Field<KeysField>(page.Editor, "Keys").Text = "F5";
        Assert.Equal("Also used for: Copy. Only the first one works.", warning.Text);
        Assert.Equal("F5", page.Entries[1].Lead);
        _dialogs.Picked = "cm_Options";
        CommandField command = Field<CommandField>(page.Editor, "Command");
        command.ChooseCommand.Execute();
        Assert.Equal(("Settings   (cm_Options)", "cm_Options"), (command.Text, settings.Draft.Hotkeys[1].Command));
        page.Editor.OfType<ActionField>().Single().Actions[0].Command.Execute();
        Assert.Equal(DefaultSettings.Hotkeys().Count, ((ListPage)settings.Page).Entries.Count);
    }

    [Fact]
    public void Showing_the_keys_does_not_change_which_command_wins()
    {
        // By category and title, "Copy" comes before "Refresh" and "Settings".
        HotkeyBinding[] keys = [new() { Keys = "F9", Command = "cm_Options" }, new() { Keys = "F5", Command = "cm_Refresh" }, new() { Keys = "F5", Command = "cm_Copy" }, new() { Keys = "F9", Command = "cm_Copy" }];
        _host.Settings.Hotkeys = [.. keys];
        SettingsViewModel settings = Settings("Keyboard");
        string Winner(string chord) => settings.Draft.Hotkeys.First(h => h.Keys == chord).Command;
        Assert.Equal(("cm_Refresh", "cm_Options"), (Winner("F5"), Winner("F9")));
        Assert.Equal(4, settings.Draft.Hotkeys.Distinct().Count());
        Assert.Equal(settings.Draft.Hotkeys.Select(h => h.Keys), ((ListPage)settings.Page).Entries.Select(e => e.Lead));
    }

    [Fact]
    public void Toolbar_fields_depend_on_the_type()
    {
        _host.Settings.Toolbar = [new ToolbarItem { Kind = ToolbarKind.Menu, Hint = "menu", Items = [new ToolbarItem { Kind = ToolbarKind.Command, Target = "cm_Copy" }] }];
        SettingsViewModel settings = Settings("Toolbar");
        var page = (ListPage)settings.Page;
        DependentFields details = page.Editor.OfType<DependentFields>().Single();
        string Labels() => string.Join(", ", details.Fields.Where(f => f.Label.Length > 0).Select(f => f.Label));
        Assert.Equal("Hint, Icon file", Labels());
        settings.ShowList = (title, list) => { Assert.Equal(("menu", 1), (title, list.Entries.Count)); list.AddCommand.Execute(); };
        details.Fields.OfType<ActionField>().Single().Actions[0].Command.Execute();
        Assert.Equal("Edit the 2 entries …", details.Fields.OfType<ActionField>().Single().Actions[0].Text);
        Assert.Equal(2, settings.Draft.Toolbar[0].Items.Count);

        ChoiceField type = Field<ChoiceField>(page.Editor, "Type");
        type.Index = (int)ToolbarKind.Program;
        Assert.Equal("Hint, Program, Start in, Parameters, Icon file", Labels());
        type.Index = (int)ToolbarKind.Command;
        Assert.Equal("Hint, Command, Parameters, Icon file", Labels());
        type.Index = (int)ToolbarKind.Separator;
        Assert.Equal(("", "────────"), (Labels(), page.Entries[0].Title));
    }

    [Fact]
    public void Scripts_can_be_created()
    {
        SettingsViewModel settings = Settings("Scripts");
        var page = (ScriptsPage)settings.Page;
        Assert.Empty(page.Scripts);
        _dialogs.Answer = "bad?name";
        page.NewCommand.Execute();
        Assert.Empty(page.Scripts);
        _dialogs.Answer = "mine";
        page.NewCommand.Execute();
        Assert.Equal(("mine", "mine.ps1"), (Assert.Single(page.Scripts).Name, page.Scripts[0].Detail));
        Assert.Equal("edit " + Path.Combine(_host.Store.ScriptsPath, "mine.ps1"), _host.Log[^1]);
    }

    [Fact]
    public void An_import_that_fails_halfway_changes_nothing()
    {
        _temp.File(@"dc\doublecmd.xml", "<doublecmd><Fonts><Main><Name>Comic Sans MS</Name><Size>31</Size></Main></Fonts></doublecmd>");
        _temp.File(@"dc\colors.json", "{ damaged");
        SettingsViewModel settings = Settings("Import");
        string before = System.Text.Json.JsonSerializer.Serialize(settings.Draft);
        var fields = ((FormPage)settings.Page).Fields;
        Field<TextField>(fields, "Directory of doublecmd.xml").Text = _temp["dc"];
        RelayCommand import = fields.OfType<ActionField>().First().Actions[0].Command;
        import.Execute();
        string Result() => fields.OfType<NoteField>().Single(n => n.Style == NoteStyle.Result).Text;
        Assert.StartsWith("Import failed: ", Result());
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(settings.Draft));
        File.Delete(_temp[@"dc\colors.json"]);
        import.Execute();
        Assert.StartsWith("Imported: ", Result());
        Assert.NotEqual(before, System.Text.Json.JsonSerializer.Serialize(settings.Draft));
    }

    [Fact]
    public void Import_reports_errors_and_reset_asks_first()
    {
        _host.Settings.FontSize = 33;
        _host.Settings.RenamePresets.Add(new RenamePreset { Name = "mine" });
        _host.Settings.SearchTemplates = [new SearchQuery { Name = "also mine" }];
        SettingsViewModel settings = Settings("Import");
        var fields = ((FormPage)settings.Page).Fields;
        Field<TextField>(fields, "Directory of doublecmd.xml").Text = _temp["none"];
        fields.OfType<ActionField>().First().Actions[0].Command.Execute();
        Assert.StartsWith("Import failed: ", fields.OfType<NoteField>().Single(n => n.Style == NoteStyle.Result).Text);
        RelayCommand reset = fields.OfType<ActionField>().Last().Actions[1].Command;
        _dialogs.Agree = false;
        reset.Execute();
        Assert.Equal(33, settings.Draft.FontSize);
        _dialogs.Agree = true;
        reset.Execute();
        Assert.Equal((20, 33), (settings.Draft.FontSize, _host.Settings.FontSize));
        // Made in other windows, so the question does not mean them.
        Assert.Equal(("mine", "also mine"), (Assert.Single(settings.Draft.RenamePresets).Name, Assert.Single(settings.Draft.SearchTemplates).Name));
    }

    [Fact]
    public void Every_page_can_be_created()
    {
        SettingsViewModel settings = Settings("Appearance");
        foreach (string page in SettingsViewModel.PageNames)
        {
            settings.SelectedPage = page;
            Assert.True(settings.Page is FormPage { Fields.Count: > 5 } or ListPage or ScriptsPage, page);
        }
    }
}
