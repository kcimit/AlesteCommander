using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Rename;
using AlesteCommander.Core.Scripting;
using AlesteCommander.Core.Search;
using AlesteCommander.Core.Settings;
using AlesteCommander.Core.Sync;
using AlesteCommander.Native;

namespace AlesteCommander.Tests;

public class ToolTests
{
    /// <summary>The two programs that are known by a checksum have other names here.</summary>
    [ModuleInitializer]
    internal static void MakeUpNames()
    {
        Func<string, string> real = AppSettings.KeyOf;
        AppSettings.KeyOf = name => name switch { "mysetrenamer" => "97FCA65646390D8C", "my4khelper" => "C1AC6A02A9035C59", _ => real(name) };
    }

    private static async Task<string[]> Find(SearchQuery query)
    {
        var engine = new SearchEngine(query);
        await engine.RunAsync(default);
        return engine.Results.Select(r => r.Name).Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public void Helpers_of_a_portable_copy_use_its_own_NET()
    {
        using var temp = new TempDirectory();
        string helper = temp.File(@"Programs\Tool\Tool.exe"), plain = temp.File(@"Programs\Plain\Plain.exe"), elsewhere = temp.File(@"Other\Other.exe"), old = temp.File(@"Programs\Old\Old.exe"), broken = temp.File(@"Programs\Broken\Broken.exe");
        byte[] real = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "AlesteCommander.exe"));
        foreach (string program in new[] { helper, plain, elsewhere }) File.WriteAllBytes(program, real);
        int machine = BitConverter.ToInt32(real, 0x3C) + 4;
        (real[machine], real[machine + 1]) = (0x4C, 0x01); // now it says that it has 32 bits
        File.WriteAllBytes(old, real);
        foreach (string program in new[] { helper, elsewhere, old, broken }) File.WriteAllText(Path.ChangeExtension(program, ".runtimeconfig.json"), "{}");
        string? Root(string program, string verb = "")
        {
            ProcessStartInfo start = OwnDotNet.Prepare(new ProcessStartInfo(program) { UseShellExecute = true, Verb = verb }, temp.Path);
            Assert.Equal(start.UseShellExecute, !start.Environment.TryGetValue("DOTNET_ROOT", out string? root) || root != temp["dotnet"]);
            return start.UseShellExecute ? null : root;
        }
        Assert.Null(Root(helper)); // this copy has none
        Directory.CreateDirectory(temp["dotnet"]);
        Assert.Equal(temp["dotnet"], Root(helper));
        Assert.Equal(temp["dotnet"], Root(temp[@"Other\..\programs\tool\TOOL.EXE"]));
        Assert.Null(Root(helper, "runas")); // Windows gives such a program nothing
        Assert.Null(Root(plain));
        Assert.Null(Root(elsewhere));
        Assert.Null(Root("notepad.exe"));
        Assert.Null(Root(old)); // only the .NET for 64 bits came along
        Assert.Null(Root(broken));

        // Without the shell, Windows starts no program that needs an administrator, and does not ask either.
        var starts = new List<ProcessStartInfo>();
        Process? Refuse(ProcessStartInfo start) { starts.Add(start); return start.UseShellExecute ? null : throw new System.ComponentModel.Win32Exception(740); }
        var wanted = new ProcessStartInfo(helper, "-x") { UseShellExecute = true, WorkingDirectory = temp.Path };
        OwnDotNet.Start(wanted, temp.Path, Refuse);
        Assert.Equal([false, true], starts.Select(s => s.UseShellExecute));
        Assert.All(starts, s => Assert.Equal((helper, "-x", temp.Path), (s.FileName, s.Arguments, s.WorkingDirectory)));
        Assert.Throws<System.ComponentModel.Win32Exception>(() => OwnDotNet.Start(wanted, temp.Path, _ => throw new System.ComponentModel.Win32Exception(2)));
    }

    [Fact]
    public async Task Search_finds_names_and_contents()
    {
        using var temp = new TempDirectory();
        temp.File("one.txt", "The Quick brown fox");
        temp.File(@"sub\two.txt", "nothing here");
        temp.File(@"sub\deep\three.log", "quick again");
        File.WriteAllText(temp["utf16.txt"], "Über QUICK", Encoding.Unicode);
        temp.Junction("loop", temp.Path);

        var query = new SearchQuery { StartPath = temp.Path, FindDirectories = false };
        Assert.Equal(["one.txt", "three.log", "two.txt", "utf16.txt"], await Find(query));
        Assert.Equal(["one.txt", "three.log", "two.txt", "utf16.txt"], await Find(query with { FollowLinks = true }));
        Assert.Equal(["one.txt", "two.txt", "utf16.txt"], await Find(query with { Masks = "*.txt" }));
        Assert.Equal(["one.txt", "three.log", "utf16.txt"], await Find(query with { Text = "quick" }));
        Assert.Equal(["three.log"], await Find(query with { Text = "quick", CaseSensitive = true }));
        Assert.Equal(["two.txt"], await Find(query with { Text = "quick", NotContaining = true }));
        Assert.Equal(["one.txt"], await Find(query with { Text = @"q\w+\s+brown", TextIsRegex = true }));
        Assert.Equal(["one.txt", "utf16.txt"], await Find(query with { Depth = 0 }));
        Assert.Equal(["one.txt", "utf16.txt"], await Find(query with { ExcludeDirectories = "sub" }));
        Assert.Equal(["three.log"], await Find(query with { Masks = "hree" }));
        Assert.Empty(await Find(query with { Masks = "hree", PartialNames = false }));
    }

    [Fact]
    public async Task Following_links_finds_their_places_once_and_never_goes_in_circles()
    {
        using var temp = new TempDirectory();
        temp.File(@"a\one.txt");
        temp.File(@"b\two.txt");
        temp.Junction(@"a\to b", temp["b"]);
        temp.Junction(@"b\to a", temp["a"]);
        Assert.Equal(temp["b"], NativeFind.FinalPath(temp[@"a\to b"]), ignoreCase: true);
        Assert.Null(NativeFind.FinalPath(temp["missing"]));

        var query = new SearchQuery { StartPath = temp["a"], FindDirectories = false, FollowLinks = true };
        Assert.Equal(["one.txt", "two.txt"], await Find(query));
    }

    [Fact]
    public async Task Links_are_followed_where_the_search_does_not_get_to_otherwise()
    {
        using var temp = new TempDirectory();
        temp.File(@"s\a\b\c\deep.txt");
        temp.File(@"s\a\near.txt");
        temp.File(@"s\skip\pkg\inside.txt");
        temp.Junction(@"s\to c", temp[@"s\a\b\c"]);
        temp.Junction(@"s\to a", temp[@"s\a"]);
        temp.Junction(@"s\to pkg", temp[@"s\skip\pkg"]);
        temp.Junction(@"s\a\b\c\up", temp["s"]);

        var query = new SearchQuery { StartPath = temp["s"], FindDirectories = false, FollowLinks = true };
        Assert.Equal(["deep.txt", "inside.txt", "near.txt"], await Find(query));
        // "a" lies within the depth itself, so its link brings nothing new.
        Assert.Equal(["deep.txt", "inside.txt", "near.txt"], await Find(query with { Depth = 1 }));
        Assert.Equal(["deep.txt", "inside.txt", "near.txt"], await Find(query with { ExcludeDirectories = "skip" }));
        Assert.Equal(["deep.txt", "inside.txt", "near.txt"], await Find(query with { ExcludeDirectories = "skip", Depth = 1 }));
        Assert.Equal(["inside.txt"], await Find(query with { ExcludeDirectories = "a;b;to a;to c" }));
    }

    /// <summary>The flat view names its files by their path below the directory.</summary>
    [Fact]
    public void Templates_and_colors_look_at_the_name_in_the_flat_view()
    {
        using var temp = new TempDirectory();
        temp.File(@"fotos\readme.txt");
        temp.File(@"sub\IMG_1.jpg");
        temp.File("IMG_2.jpg");
        temp.File("my foto.txt");
        List<FileItem> flat = [.. ListingService.ListFlat(temp.Path, null, null, default).Items.Where(i => !i.IsParent).OrderBy(i => i.Name)];
        string[] Marked(SearchQuery query) => [.. flat.Where(i => new ItemFilter(query).Matches(i, DateTime.UtcNow.Ticks)).Select(i => i.Name)];
        Assert.Equal(["my foto.txt"], Marked(new SearchQuery { Masks = "foto" }));
        Assert.Equal(["IMG_2.jpg", @"sub\IMG_1.jpg"], Marked(new SearchQuery { Masks = "IMG*" }));
        Assert.Equal(["IMG_2.jpg", @"sub\IMG_1.jpg"], Marked(new SearchQuery { Masks = "^IMG", NameIsRegex = true }));
        Assert.Equal([@"fotos\readme.txt", "my foto.txt"], Marked(new SearchQuery { Masks = "*", ExcludeFiles = "IMG*" }));
        var colors = new Highlighter([new HighlightRule { Name = "pictures", Masks = "IMG*" }]);
        Assert.Equal(["IMG_2.jpg", @"sub\IMG_1.jpg"], flat.Where(i => colors.Match(i, DateTime.UtcNow.Ticks) == 0).Select(i => i.Name));
    }

    [Fact]
    public async Task Search_starts_where_the_text_says()
    {
        using var temp = new TempDirectory();
        temp.File(@"A; B\one.txt");
        temp.File(@"C\two.txt");
        async Task<(string Names, int Problems)> Start(string text)
        {
            var engine = new SearchEngine(new SearchQuery { StartPath = text, Masks = "*.txt" }, temp.Path);
            await engine.RunAsync(default);
            return (string.Join(' ', engine.Results.Select(r => r.Name).Order()), engine.Problems.Count);
        }
        string both = temp["A; B"], other = temp["C"];
        Assert.Equal(("one.txt", 0), await Start(both));
        Assert.Equal(("one.txt two.txt", 0), await Start($"\"{both}\";{other}"));
        Assert.Equal(("two.txt", 0), await Start($"{other};"));
        Assert.Equal(("two.txt", 0), await Start(@"C\."));
        Assert.Equal(("", 0), await Start(" "));
        Assert.Equal(("two.txt", 1), await Start($@"{other};{temp["none"]}"));

        System.Environment.SetEnvironmentVariable("ALESTE_TEST_START", temp.Path);
        Assert.Equal(("two.txt", 0), await Start(@"%ALESTE_TEST_START%\C"));
        System.Environment.SetEnvironmentVariable("ALESTE_TEST_START", null);
    }

    [Fact]
    public void Text_is_found_across_buffer_borders()
    {
        using var temp = new TempDirectory();
        string path = temp.File("big.txt", new string('a', 65530) + "needle in here" + new string('b', 100));
        Assert.True(new SearchEngine(new SearchQuery { Text = "NEEDLE IN" }).Contains(path, default));
    }

    [Fact]
    public void Encodings_are_detected()
    {
        Assert.Equal("utf-8", TextEncoding.Detect("grüße"u8).WebName);
        Assert.Equal("utf-16", TextEncoding.Detect(Encoding.Unicode.GetBytes("hello world")).WebName);
        Assert.Equal(TextEncoding.Ansi.CodePage, TextEncoding.Detect([0x67, 0x72, 0xFC, 0xDF, 0x65]).CodePage);
        Assert.True(TextEncoding.LooksBinary([0x4D, 0x5A, 0x90, 0, 3, 0, 0, 0]));
    }

    private static FileItem Item(string path) => NativeFind.Get(path)!;

    [Theory]
    [InlineData("[N]_[C]", "[E]", "", "", "holiday_007.jpg")]
    [InlineData("[N1]-[N2:4]-[N-2:]", "[E]", "", "", "h-oli-ay.jpg")]
    [InlineData("[N]", "[E]", "day", "$night", "holi$night.jpg")]
    [InlineData("[YYYY]-[MM]-[DD] [hh][nn][ss]", "txt", "", "", "2021-02-03 040506.txt")]
    [InlineData("[N] [unknown]", "[E]", "", "", "holiday [unknown].jpg")]
    public void Rename_masks(string name, string extension, string find, string replace, string expected)
    {
        using var temp = new TempDirectory();
        string path = temp.File("holiday.jpg");
        File.SetLastWriteTime(path, new DateTime(2021, 2, 3, 4, 5, 6));
        var preset = new RenamePreset { NameMask = name, ExtensionMask = extension, Find = find, Replace = replace, CounterStart = 7, CounterWidth = 3 };
        RenameRow row = RenameEngine.Preview([Item(path)], preset).Single();
        Assert.Null(row.Error);
        Assert.Equal(expected, row.NewName);
    }

    [Fact]
    public void Rename_can_swap_names_and_reports_collisions()
    {
        using var temp = new TempDirectory();
        FileItem a = Item(temp.File("a.txt", "A")), b = Item(temp.File("b.txt", "B"));
        temp.File("c.txt");
        var (done, errors) = RenameEngine.Execute(RenameEngine.Validate([a, b], ["b.txt", "a.txt"]));
        Assert.Empty(errors);
        Assert.Equal(2, done.Count);
        Assert.Equal(("B", "A"), (File.ReadAllText(temp["a.txt"]), File.ReadAllText(temp["b.txt"])));
        Assert.Equal(["Already exists", "Invalid name"], RenameEngine.Validate([a, b], ["c.txt", "x?.txt"]).Select(r => r.Error));
        Assert.Equal([null, "Name too long"], RenameEngine.Validate([a, b], [new string('d', 255), new string('d', 256)]).Select(r => r.Error));
        Assert.All(RenameEngine.Validate([a, b], ["z", "Z"]), r => Assert.Equal("Duplicate name", r.Error));
    }

    /// <summary>Makes files whose contents are their names, renames them, and tells which file has which name then.</summary>
    /// <param name="fails">Tells for each step whether it fails.</param>
    private static (string Files, List<(string From, string To)> Done, List<string> Errors) Renamed(TempDirectory temp, string[] names, string[] targets, Func<string, string, bool>? fails = null)
    {
        foreach (string name in names) temp.File(name, name);
        var (done, errors) = RenameEngine.Execute(RenameEngine.Validate([.. names.Select(n => Item(temp[n]))], targets), (from, to) =>
        {
            if (fails?.Invoke(Path.GetFileName(from), Path.GetFileName(to)) == true) throw new IOException("Lost");
            File.Move(from, to);
        });
        return (Files(temp), done, errors);
    }

    private static string Files(TempDirectory temp) => string.Join(" ", Directory.GetFiles(temp.Path).Order().Select(f => $"{Path.GetFileName(f)}={File.ReadAllText(f)}"));

    [Theory]
    [InlineData("1 2 3", "2 3 4")]
    [InlineData("3 1 2", "4 2 3")]
    [InlineData("2 3 1", "3 4 2")]
    public void A_chain_of_names_stops_at_a_file_that_cannot_be_renamed(string names, string targets)
    {
        using (var temp = new TempDirectory())
        {
            var (files, done, errors) = Renamed(temp, names.Split(' '), targets.Split(' '), (_, to) => to.StartsWith('~')); // no temporary name is needed
            Assert.Equal(("2=1 3=2 4=3", 3, 0), (files, done.Count, errors.Count));
            Assert.Empty(RenameEngine.Undo(done).Errors);
            Assert.Equal("1=1 2=2 3=3", Files(temp));
        }
        using (var temp = new TempDirectory())
        {
            var (files, done, errors) = Renamed(temp, names.Split(' '), targets.Split(' '), (from, _) => from == "3");
            Assert.Equal(("1=1 2=2 3=3", 0), (files, done.Count));
            Assert.Equal(["3 → 4: Lost", "2 → 3: Not renamed, because \"3\" keeps its name.", "1 → 2: Not renamed, because \"2\" keeps its name."], errors);
        }
        using (var temp = new TempDirectory())
        {
            var (files, done, errors) = Renamed(temp, names.Split(' '), targets.Split(' '), (from, _) => from == "2"); // the end of the chain is not concerned
            Assert.Equal(("1=1 2=2 4=3", 1, 2), (files, done.Count, errors.Count));
        }
    }

    [Fact]
    public void Files_that_change_places_do_so_together_or_not_at_all()
    {
        string[] names = ["a", "b", "c", "x"], targets = ["b", "c", "a", "y"];
        using (var temp = new TempDirectory())
        {
            var (files, done, errors) = Renamed(temp, names, targets);
            Assert.Equal(("a=c b=a c=b y=x", 4, 0), (files, done.Count, errors.Count));
            Assert.Empty(RenameEngine.Undo(done).Errors);
            Assert.Equal("a=a b=b c=c x=x", Files(temp));
        }
        // Whichever step fails, also the last one, everything goes back, and other files are not concerned.
        foreach (string failing in new[] { "a", "b", "c", "~" })
        {
            using var temp = new TempDirectory();
            bool isFirst = true;
            var (files, done, errors) = Renamed(temp, names, targets, (from, to) => from.StartsWith(failing) && isFirst && !(isFirst = false));
            Assert.Equal(("a=a b=b c=c y=x", 1, 3), (files, done.Count, errors.Count));
            string failed = failing == "~" ? "a" : failing;
            Assert.StartsWith($"{failed} → {targets[Array.IndexOf(names, failed)]}: Lost", errors[0]);
            Assert.All(errors.Skip(1), e => Assert.EndsWith($"Not renamed, because \"{failed}\" keeps its name.", e));
        }
        // The connection is lost in the middle and only comes back later: what kept a wrong name is told, and can be undone.
        using (var temp = new TempDirectory())
        {
            int steps = 0;
            var (files, done, errors) = Renamed(temp, names, targets, (_, _) => ++steps > 2);
            Assert.Matches("^~[0-9a-f]{12}=a a=c b=b x=x$", files);
            Assert.Equal(2, done.Count);
            Assert.Contains(errors, e => e.StartsWith('~') && e.EndsWith(" → a: Lost"));
            Assert.Empty(RenameEngine.Undo(done).Errors);
            Assert.Equal("a=a b=b c=c x=x", Files(temp));
        }
        using (var temp = new TempDirectory())
        {
            string l = new('l', 251), m = new('m', 251);
            var (_, done, errors) = Renamed(temp, [l + ".txt", m + ".txt"], [m + ".txt", l + ".txt"]);
            Assert.Equal((2, 0), (done.Count, errors.Count));
            Assert.Equal(m + ".txt", File.ReadAllText(temp[l + ".txt"]));
        }
    }

    [Fact]
    public void A_directory_is_renamed_after_what_lies_in_it()
    {
        using var temp = new TempDirectory();
        temp.File(@"sub\f", "old");
        temp.File(@"other\f", "other");
        FileItem[] items = [Item(temp["other"]), Item(temp["sub"]), Item(temp[@"sub\f"])];
        var (done, errors) = RenameEngine.Execute(RenameEngine.Validate(items, ["sub", "sub2", "g"])); // "sub" is another directory in the end
        Assert.Empty(errors);
        Assert.Equal((3, "old", "other"), (done.Count, File.ReadAllText(temp[@"sub2\g"]), File.ReadAllText(temp[@"sub\f"])));
    }

    [Fact]
    public void Sync_proposes_directions()
    {
        using var temp = new TempDirectory();
        DateTime now = DateTime.UtcNow;
        void Put(string path, string text, int minutes) { temp.File(path, text); File.SetLastWriteTimeUtc(temp[path], now.AddMinutes(minutes)); }
        Put(@"l\same", "1", 0); Put(@"r\same", "1", 0);
        Put(@"l\newer", "12", 5); Put(@"r\newer", "1", 0);
        Put(@"l\older", "1", 0); Put(@"r\older", "12", 5);
        Put(@"l\left", "1", 0); Put(@"r\right", "1", 0);
        Put(@"l\differs", "1", 0); Put(@"r\differs", "22", 0);
        Put(@"l\sub\x", "1", 0);

        Dictionary<string, SyncAction> Compare(SyncOptions options) =>
            DirectoryComparer.Compare(temp["l"], temp["r"], options, null, default).ToDictionary(e => e.RelativePath, e => e.Action);

        var actions = Compare(new SyncOptions());
        Assert.Equal(6, actions.Count);
        Assert.Equal((SyncAction.None, SyncAction.CopyRight, SyncAction.CopyLeft, SyncAction.CopyRight, SyncAction.CopyLeft, SyncAction.None),
            (actions["same"], actions["newer"], actions["older"], actions["left"], actions["right"], actions["differs"]));
        var mirror = Compare(new SyncOptions { Asymmetric = true, Subdirectories = true });
        Assert.Equal((SyncAction.DeleteRight, SyncAction.CopyRight, SyncAction.CopyRight), (mirror["right"], mirror["older"], mirror[@"sub\x"]));
    }

    [Fact]
    public void A_file_that_cannot_be_read_does_not_end_the_comparison()
    {
        using var temp = new TempDirectory();
        foreach (string file in new[] { @"l\1", @"r\1", @"l\2", @"r\2", @"l\3" }) temp.File(file, "same");
        File.SetLastWriteTimeUtc(temp[@"l\2"], DateTime.UtcNow.AddDays(1)); // without the contents, it would count as newer
        using var program = new FileStream(temp[@"l\2"], FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        foreach (bool mirror in new[] { false, true })
        {
            var entries = DirectoryComparer.Compare(temp["l"], temp["r"], new SyncOptions { ByContent = true, Asymmetric = mirror }, null, default);
            Assert.Equal([("1", SyncState.Equal, SyncAction.None), ("2", SyncState.Different, SyncAction.None), ("3", SyncState.LeftOnly, SyncAction.CopyRight)], entries.Select(e => (e.RelativePath, e.State, e.Action)));
            Assert.Equal([false, true, false], entries.Select(e => e.Problem is not null));
        }
    }

    [Fact]
    public void Settings_directory_keeps_its_name() => Assert.Equal(@"C:\Music\R.E.M.", SettingsStore.DefaultDirectory(@"C:\Music\.\R.E.M."));

    [Fact]
    public void Parameters_expand_like_double_commander()
    {
        var source = new PanelContext(@"c:\my docs", @"c:\my docs\a b.txt", [@"c:\my docs\a b.txt", @"c:\my docs\c.txt"]);
        var target = new PanelContext(@"d:\", null, []);
        var expander = new ParameterExpander(source, target, true);
        Assert.Equal("\"c:\\my docs\\a b.txt\" \"c:\\my docs\\c.txt\"", expander.Expand("%p"));
        Assert.Equal("\"c:\\my docs\\a b.txt\" c.txt", new ParameterExpander(source with { Files = [@"c:\my docs\a b.txt"] }, target, true).Expand("\"%p\" c.txt"));
        Assert.Equal("/fp:\"c:\\my docs\"", expander.Expand("/fp:%ds"));
        Assert.Equal(@"d:\", expander.Expand("%Dt"));
        Assert.Equal(@"c:\my docs", expander.Expand("%\"0%Ds"));
        Environment.SetEnvironmentVariable("COMMANDER_PATH", @"c:\Program Files\Double Commander"); // as if started from there
        ParameterExpander.SetCommanderPath();
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, @"Programs\x.exe"), expander.ExpandPath(@"%commander_path%\Programs\x.exe"), ignoreCase: true);
        Assert.Equal("100%", expander.Expand("100%%"));

        // A list such as the recycle bin is no directory, and no other may take its place.
        var list0 = new ParameterExpander(new PanelContext(null, null, []), source, true);
        Assert.Contains("needs a directory", Assert.Throws<InvalidOperationException>(() => list0.Expand("x %/1%Ds")).Message);
        Assert.Equal("x  \"c:\\my docs\"", list0.Expand("x %ps %Dt"));

        string list = expander.Expand("Copy *%LW %Dt")["Copy *".Length..].Split(' ')[0];
        Assert.Equal([0xFF, 0xFE], File.ReadAllBytes(list).Take(2));
        Assert.Equal(source.Files, File.ReadAllLines(list));
        foreach (string file in expander.TemporaryFiles) File.Delete(file);
    }

    [Fact]
    public void Highlight_rules_apply_in_order()
    {
        var highlighter = new Highlighter(DefaultSettings.Highlights());
        long now = DateTime.UtcNow.Ticks;
        int Match(string name, double hours, bool directory = false) => highlighter.Match(new FileItem
        {
            Name = name, FullPath = name, ModifiedUtcTicks = now - TimeSpan.FromHours(hours).Ticks, Attributes = directory ? FileAttributes.Directory : 0,
        }, now);
        Assert.Equal((0, 1, 2, -1), (Match("a.jpg", 0.5), Match("a.jpg", 5), Match("a.jpg", 50), Match("a.xyz", 50)));
        Assert.Equal((0, -1), (Match("dir.zip", 0.5, true), Match("dir.zip", 50, true)));
    }

    [Fact]
    public void Settings_survive_a_round_trip_and_broken_files_are_kept()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.Path);
        AppSettings settings = store.LoadSettings();
        settings.FontSize = 17;
        settings.SearchTemplates.Add(new SearchQuery { Name = "x", SizeFrom = 5 });
        store.Save(settings);
        AppSettings loaded = store.LoadSettings();
        Assert.Equal((17.0, 5L, settings.Hotkeys.Count), (loaded.FontSize, loaded.SearchTemplates[^1].SizeFrom, loaded.Hotkeys.Count));

        File.WriteAllText(temp["settings.json"], "{ broken");
        Assert.NotNull(store.LoadSettings());
        Assert.NotNull(store.LoadError);
        Assert.Equal("{ broken", File.ReadAllText(temp["settings.json.bad"]));
    }

    [Theory]
    [InlineData("dd.MM.yyyy hh:nn:ss", "dd.MM.yyyy HH:mm:ss")]
    [InlineData("yyyy-mm-dd hh:nn", "yyyy-MM-dd HH:mm")]
    public void Delphi_date_formats_are_translated(string delphi, string expected) => Assert.Equal(expected, DoubleCommanderImport.DateFormat(delphi));

    private static FileItem Item(string name, long length = 0) => new() { Name = name, FullPath = @"c:\" + name, Length = length };
    private static FileItem Folder(string name) => new() { Name = name, FullPath = @"c:\" + name, Attributes = FileAttributes.Directory };
    private static string Matches(MatchMode mode, FileItem[] sources, params FileItem[] candidates) =>
        string.Join(" ", FileMatcher.Find(sources, candidates, mode, default).Select(i => i.Name));

    [Fact]
    public void Files_with_a_counterpart_are_found()
    {
        FileItem[] sources = [Item("Trip_01.jpg", 10), Item("notes.txt", 20), Folder("Photos 2024")];
        FileItem[] candidates = [Item("trip_02.png", 1), Item("Trip.jpg", 10), Item("notes.txt", 3), Item("NOTES.txt", 4), Item("other.txt", 20), Item(".gitignore", 5), Folder("photos"), Folder("music")];
        Assert.Equal("Trip.jpg notes.txt NOTES.txt photos", Matches(MatchMode.Loose, sources, candidates));
        Assert.Equal("notes.txt photos", Matches(MatchMode.Exact, sources, candidates));
        Assert.Equal("Trip.jpg other.txt photos", Matches(MatchMode.Size, sources, candidates));
        Assert.Equal("", Matches(MatchMode.Loose, [], candidates));
    }

    [Theory] // as CompareNames.exe of September 2025 answers
    [InlineData("holiday_1.jpg", "holiday_2.jpg", true)] // the common part, in lower case
    [InlineData("IMG_0001.jpg", "IMG_0001.CR2", true)]
    [InlineData("IMG_0001.jpg", "IMG_0002.CR2", false)] // not every picture of the same camera
    [InlineData("movie.2021.mkv", "movie.srt", true)] // without all extensions
    [InlineData("a.jpg", "jpg_1.txt", false)] // the extension of a marked file does not count
    [InlineData(".gitignore", ".gitignore", true)]
    [InlineData("readme.txt", ".gitignore", false)]
    public void Loose_names(string marked, string candidate, bool expected) =>
        Assert.Equal(expected ? candidate : "", Matches(MatchMode.Loose, [Item(marked, 1)], [Item(candidate, 2)]));

    [Theory]
    [InlineData("IMG_1.jpg", "IMG_1.CR3", true)]
    [InlineData("IMG_1.jpg", "IMG_1", true)]
    [InlineData("IMG_1.jpg", "IMG_10.CR3", false)]
    [InlineData("IMG_1.jpg", "IMG_1_2.jpg", false)]
    [InlineData("movie.2021.mkv", "movie.2021.srt", true)] // only the last extension
    [InlineData("movie.2021.mkv", "movie.2022.srt", false)]
    [InlineData(".gitignore", ".editorconfig", false)] // these have no extension
    public void Exact_names_except_the_extension(string marked, string candidate, bool expected) =>
        Assert.Equal(expected ? candidate : "", Matches(MatchMode.ExactBase, [Item(marked, 1)], [Item(candidate, 2)]));

    [Fact]
    public void Content_is_compared_and_not_only_the_size()
    {
        using var temp = new TempDirectory();
        FileItem File_(string name, string text) => NativeFind.Get(temp.File(name, text))!;
        FileItem[] sources = [File_("a.txt", "same"), File_("b.txt", "long text")];
        FileItem[] candidates = [File_("x.txt", "same"), File_("y.txt", "diff"), File_("gone.txt", "same")];
        File.Delete(temp["gone.txt"]);
        Assert.Equal("x.txt y.txt gone.txt", Matches(MatchMode.Size, sources, candidates));
        Assert.Equal("x.txt", Matches(MatchMode.Content, sources, candidates));
    }

    /// <summary>Whoever has settings already does not get the default toolbar any more.</summary>
    [Theory]
    [InlineData("cm_Search cm_MultiRename cm_SetFileProperties cm_SyncDirs", "cm_Search cm_MultiRename cm_SetFileProperties | cm_CheckSumCalc cm_CheckSumVerify | cm_SyncDirs")]
    [InlineData("cm_MultiRename | cm_SyncDirs", "cm_MultiRename | cm_CheckSumCalc cm_CheckSumVerify | cm_SyncDirs")] // no two separators in a row
    [InlineData("cm_Refresh", "cm_Refresh | cm_CheckSumCalc cm_CheckSumVerify")]
    [InlineData("cm_Refresh |", "cm_Refresh | cm_CheckSumCalc cm_CheckSumVerify")]
    [InlineData("cm_CheckSumVerify cm_MultiRename", "cm_CheckSumVerify cm_MultiRename")] // was put there by hand
    public void Buttons_of_new_commands_are_added_to_an_older_toolbar_once(string before, string after)
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.Path);
        store.Save(new AppSettings { Version = 1, Toolbar = [.. before.Split(' ').Select(c => c == "|" ? new ToolbarItem { Kind = ToolbarKind.Separator } : new ToolbarItem { Kind = ToolbarKind.Command, Target = c })] });
        AppSettings settings = store.LoadSettings();
        Assert.Equal(after, string.Join(' ', settings.Toolbar.Select(b => b.Kind == ToolbarKind.Separator ? "|" : b.Target)));

        settings.Toolbar.RemoveAll(b => b.Target.StartsWith("cm_CheckSum", StringComparison.Ordinal));
        store.Save(settings);
        Assert.DoesNotContain(store.LoadSettings().Toolbar, b => b.Target.StartsWith("cm_CheckSum", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(2, "#3c3c3c", "#808080")]
    [InlineData(2, "#112233", "#112233")] // was chosen by the user
    [InlineData(3, "#3C3C3C", "#3C3C3C")] // the same, since then
    public void Old_standard_color_of_the_inactive_cursor_is_replaced_once(int version, string before, string after)
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.Path);
        store.Save(new AppSettings { Version = version, Colors = new ColorSettings { InactiveCursor = before } });
        Assert.Equal((after, AppSettings.CurrentVersion), (store.LoadSettings().Colors.InactiveCursor, store.LoadSettings().Version));
    }

    [Fact]
    public void Buttons_for_tools_that_are_built_in_run_the_command()
    {
        using var temp = new TempDirectory();
        var settings = new AppSettings { Toolbar = [new ToolbarItem { Kind = ToolbarKind.Menu, Items = [new ToolbarItem { Kind = ToolbarKind.Script, Target = "compareNames", Parameters = "%Ds", Icon = "x.ico" },
                new ToolbarItem { Kind = ToolbarKind.Command, Target = "cm_CompareNames", Icon = @"%COMMANDER_PATH%\plugins\lua\Compare by similar names.ico" }] }, new ToolbarItem { Kind = ToolbarKind.Script, Target = "other" },
            new ToolbarItem { Kind = ToolbarKind.Program, Target = @"%COMMANDER_PATH%\Programs\UnzipFromList\UnzipFromList.exe", Parameters = "%LU", StartPath = @"c:\x", Hint = "unzip", Icon = @"%COMMANDER_PATH%\Programs\UnzipFromList\UnzipFromList.exe" },
            new ToolbarItem { Kind = ToolbarKind.Program, Target = @"c:\y\MySetRenamer.exe", Parameters = "\"%p\"", Icon = @"c:\y\nasr.ico" },
            new ToolbarItem { Kind = ToolbarKind.Program, Target = @"c:\y\MySetRenamer.exe", Parameters = "%L", Icon = @"c:\y\pad.ico" },
            new ToolbarItem { Kind = ToolbarKind.Program, Target = @"c:\y\My4kHelper.exe" }, new ToolbarItem { Kind = ToolbarKind.Program, Target = @"c:\y\AssetRenamer.exe", Parameters = "%L" },
            new ToolbarItem { Kind = ToolbarKind.Command, Target = "cm_RenameSets", Icon = @"c:\y\usr.ico" }] };
        new SettingsStore(temp.Path).Save(settings);
        List<ToolbarItem> loaded = new SettingsStore(temp.Path).LoadSettings().Toolbar;
        ToolbarItem button = loaded[0].Items[0];
        Assert.Equal((ToolbarKind.Command, "cm_CompareNames", "", "x.ico"), (button.Kind, button.Target, button.Parameters, button.Icon));
        Assert.Equal((ToolbarKind.Script, "other"), (loaded[1].Kind, loaded[1].Target));
        Assert.Equal((ToolbarKind.Command, "cm_UnzipEach", "", "", "unzip"), (loaded[2].Kind, loaded[2].Target, loaded[2].Parameters, loaded[2].StartPath, loaded[2].Hint));
        Assert.Equal(["cm_RenameSets", "cm_PadNumbers", "cm_DownloadedSet"], loaded.Skip(3).Take(3).Select(b => b.Target));
        // What only looks like one of them is left alone.
        Assert.Equal((ToolbarKind.Program, @"c:\y\AssetRenamer.exe", "%L"), (loaded[6].Kind, loaded[6].Target, loaded[6].Parameters));
        Assert.Equal(@"c:\y\usr.ico", loaded[7].Icon);
        // Their icons do not need the folders of the programs any more, nor that of the plugins of Double Commander.
        List<ToolbarItem> known = [.. loaded.Skip(2).Take(3), loaded[0].Items[1]];
        Assert.Equal(["UnzipEach", "RenameSets", "PadNumbers", "CompareNames"], known.Select(b => b.Icon.Replace(@"%COMMANDER_PATH%\Icons\", "").Replace(".ico", "")));
        Assert.All(known, b => Assert.True(File.Exists(b.Icon.Replace("%COMMANDER_PATH%", AppContext.BaseDirectory)), b.Icon));
    }

    [Fact]
    public void Directories_for_sets_are_taken_over_from_their_old_names()
    {
        using var temp = new TempDirectory();
        string file = temp.File("settings.json", """{ "Tools": { "Terminal": "t.exe", "My4kDirectory": "x:\\a", "SomeNamesDirectory": "x:\\b", "Other": 1 } }""");
        var store = new SettingsStore(temp.Path);
        AppSettings settings = store.LoadSettings();
        Assert.Equal(("t.exe", @"x:\a", @"x:\b"), (settings.Tools.Terminal, settings.Tools.VideoAndImagesDirectory, settings.Tools.VideoOrImagesDirectory));
        store.Save(settings);
        Assert.DoesNotContain("My4k", File.ReadAllText(file));
        Assert.Equal((@"x:\a", @"x:\b"), (store.LoadSettings().Tools.VideoAndImagesDirectory, store.LoadSettings().Tools.VideoOrImagesDirectory));
    }

    [Theory]
    [InlineData("07 Some Title [Site] Mar 5, 2021", "Some Title 2021-03-05 [Site]")]
    [InlineData("12 Monkeys [a][b] - Dec 24 2020 (12 pics) [c]", "Monkeys 2020-12-24 [a][b][c]")]
    [InlineData("Title 2021-03-05 [Site]", null)]
    [InlineData("Title [Site] March 5, 2021", null)]
    [InlineData("Title [Site] Feb 30, 2021", null)]
    [InlineData("Title Mar 5, 2021", null)]
    public void Names_of_picture_sets(string name, string? expected) => Assert.Equal(expected, PictureSets.DirectoryName(name));

    [Fact]
    public void Numbers_of_images_get_the_same_length()
    {
        using var temp = new TempDirectory();
        string Pad(params string[] names) => string.Join(" ", PictureSets.PadNumbers(names.Select(n => NativeFind.Get(temp.File(n))!).ToList()).Select(r => r.NewName));
        Assert.Equal("p09.jpg p10.jpg", Pad("p9.jpg", "p10.jpg"));
        Assert.Equal("001.jpg 100.jpg", Pad("1.JPEG", "100.jpg"));
        Assert.Equal("", Pad("p1.jpg", "p2.jpg")); // nothing to do
        Assert.Equal("", Pad("a1.jpg", "bb10.jpg")); // not one set
        Assert.Equal("", Pad("c (9).jpg", "c (10).jpg")); // only marked files, not those of a whole set
        string PadMarked(params string[] names) => string.Join("|", PictureSets.PadNumbers(names.Select(n => NativeFind.Get(temp.File(n))!).ToList(), inBrackets: true).Select(r => r.NewName));
        Assert.Equal("d (09).jpg|d (10).jpg", PadMarked("d (9).jpg", "d (10).jpg"));
        Assert.Equal("e09_.jpg|e10_.jpg", PadMarked("e9_.jpg", "e10_.jpg"));
        Assert.Equal("f09.jpg|f10.jpg", PadMarked("f9.jpg", "f10.jpg"));
        Assert.Equal("", PadMarked("g ().jpg", "g (a).jpg")); // no numbers at all
        Assert.Contains(PictureSets.PadNumbers([NativeFind.Get(temp.File("q1.jpg"))!, NativeFind.Get(temp.File("q01.jpg"))!]), r => r.Error is not null);
    }

    [Fact]
    public void Picture_sets_are_tidied()
    {
        using var temp = new TempDirectory();
        temp.File(@"sets\01 One [S] Jan 2, 2020\images\p1.jpg");
        temp.File(@"sets\01 One [S] Jan 2, 2020\images\p10.jpg");
        temp.File(@"sets\Two [S] Jan 3, 2020\p1.jpg");
        temp.File(@"sets\Two [S] Jan 3, 2020\p01.jpg");
        temp.File(@"sets\Three [S] Jan 4, 2020\images\deep\x.jpg");
        temp.Dir(@"sets\Four [S] Jan 5, 2020");
        temp.File(@"sets\Four 2020-01-05 [S]\in the way.txt");
        temp.Dir(@"sets\no date");
        PictureSetOperation operation = Run.Ok(new PictureSetOperation([temp["sets"]]) { Prompts = new FakePrompts() });
        Assert.Equal(["Four 2020-01-05 [S]", "Four [S] Jan 5, 2020", "no date", "One 2020-01-02 [S]", "Three 2020-01-04 [S]", "Two 2020-01-03 [S]"],
            Directory.GetDirectories(temp["sets"]).Select(d => Path.GetFileName(d)!).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(["p01.jpg", "p10.jpg"], Directory.GetFileSystemEntries(temp[@"sets\One 2020-01-02 [S]"]).Select(Path.GetFileName).Order());
        Assert.True(File.Exists(temp[@"sets\Three 2020-01-04 [S]\images\deep\x.jpg"])); // only empty directories are deleted
        Assert.Equal(3, operation.Renamed);
        Assert.Equal(["Four [S] Jan 5, 2020", "Two [S] Jan 3, 2020", "no date"], operation.Problems.Select(p => p.Split(": ")[0]).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("Some Title\n\n1,234\nThe Site 4K\nFirst Name\n12 May 2026", SetKind.VideoAndImages, "12 May 2026 First Name [TheSite4K] Some Title")]
    [InlineData("Title: what?\r\nSite\r\nName", SetKind.VideoAndImages, "Name [Site] Title what")]
    [InlineData("A Title\nModel\n120 Photos\n1/2/2026\nmore", SetKind.VideoOrImages, "Model 2026-01-02 A Title")]
    [InlineData("A Title\nModel\n12:30 of video\n12/31/2025", SetKind.VideoOrImages, "Model 2025-12-31 A Title")]
    [InlineData("A Title\nModel\n120 Photos\n13/31/2025", SetKind.VideoOrImages, "Model 13312025 A Title")] // no date
    public void Downloaded_sets_are_named(string text, SetKind kind, string name) => Assert.Equal(new DownloadedSet(kind, name), DownloadedSet.Parse(text));

    [Fact]
    public void Downloaded_files_find_their_place()
    {
        foreach (string text in new[] { "", "one\ntwo", "one\n2\n3 000", "A Title\nModel\n120 Photos" }) Assert.Null(DownloadedSet.Parse(text));
        string? Place(SetKind kind, params string[] files) => DownloadedSet.Place(kind, files, @"x:\set") is { } items ? string.Join(" ", items.Select(i => $"{i.Source}>{i.Target}")) : null;
        Assert.Equal(@"c:\v.MP4>x:\set\4k.mp4 c:\p.zip>x:\set\images.zip", Place(SetKind.VideoAndImages, @"c:\p.zip", @"c:\v.MP4"));
        Assert.Null(Place(SetKind.VideoAndImages, @"c:\p.zip"));
        Assert.Null(Place(SetKind.VideoAndImages, @"c:\p.zip", @"c:\q.zip"));
        Assert.Null(Place(SetKind.VideoAndImages, @"c:\p.zip", @"c:\v.mp4", @"c:\w.mp4"));
        Assert.Equal(@"c:\p.zip>x:\set\p.zip", Place(SetKind.VideoOrImages, @"c:\p.zip"));
        Assert.Null(Place(SetKind.VideoOrImages, @"c:\p.txt"));
    }

    [Theory]
    [InlineData("a | names | b sets c pad", "a | [names sets pad set] | b c")]
    [InlineData("a | names | sets pad | b", "a | [names sets pad set] | b")] // no empty group stays behind
    [InlineData("a names | sets", "a [names sets set]")]
    [InlineData("a | names | b", "a | names | b")] // a menu for one entry is of no use
    [InlineData("a | b", "a | b")]
    public void Imported_helpers_share_one_button(string buttons, string expected)
    {
        var short_ = new Dictionary<string, string> { ["cm_CompareNames"] = "names", ["cm_RenameSets"] = "sets", ["cm_PadNumbers"] = "pad", ["cm_DownloadedSet"] = "set" };
        string Text(IEnumerable<ToolbarItem> items) => string.Join(' ', items.Select(i => i.Kind switch
        {
            ToolbarKind.Separator => "|",
            ToolbarKind.Menu => $"[{Text(i.Items)}]",
            _ => short_.GetValueOrDefault(i.Target, i.Target),
        }));
        using var temp = new TempDirectory();
        temp.File("doublecmd.xml", "<doublecmd><Toolbars><MainToolbar><Row><Command><Command>cm_Options</Command></Command>" + string.Concat(buttons.Split(' ').Select(b => b switch
        {
            "|" => "<Separator/>",
            "names" => "<Command><Command>cm_ExecuteScript</Command><Param>compareNames.lua</Param></Command>",
            "sets" => "<Program><Command>MySetRenamer.exe</Command><Params>%p</Params></Program>",
            "pad" => "<Program><Command>MySetRenamer.exe</Command><Params>%L</Params></Program>",
            _ => $"<Program><Command>{b}</Command></Program>",
        })) + "</Row></MainToolbar></Toolbars></doublecmd>");
        AppSettings settings = AppSettings.CreateDefault();
        DoubleCommanderImport.Apply(settings, new DoubleCommanderImport.Source(@"c:\dc", temp.Path), _ => true);
        Assert.Equal("cm_Options " + expected, Text(settings.Toolbar));
    }

    [Fact]
    public void Double_commander_settings_are_imported()
    {
        using var temp = new TempDirectory();
        temp.File("colors.json", """
            { Styles : [ { Name : "Dark", FilePanel : { ForeColor : 65280, BackColor2 : 1315860, CursorColor : 8421504, InactiveCursorColor : -2147483645 } } ],
              FileColors : [
                { Name : "Fresh", Masks : ">Not older than 1 hour", Colors : [ 1, 7510783 ], Attributes : "" },
                { Name : "Ini", Masks : "*.ini", Colors : [ 45232, 45232 ], Attributes : "" } ] }
            """.Replace("{ Name", "{\nName").Replace(", ", ",\n").Replace("{ ", "{\n"));
        temp.File("shortcuts.scf", """
            <doublecmd><Hotkeys><Form Name="Main">
              <Hotkey><Shortcut>F5</Shortcut><Command>cm_Copy</Command></Hotkey>
              <Hotkey><Shortcut>Alt+1</Shortcut><Command>cm_ActivateTabByIndex</Command><Param>index=1</Param></Hotkey>
              <Hotkey><Shortcut>Ctrl+F1</Shortcut><Command>cm_BriefView</Command></Hotkey>
            </Form></Hotkeys></doublecmd>
            """);
        temp.File("doublecmd.xml", """
            <doublecmd><Toolbars><MainToolbar><Row>
              <Command><Icon>cm_refresh</Icon><Command>cm_Refresh</Command></Command><Separator/>
              <Command><Command>cm_BriefView</Command></Command><Separator/>
              <Program><Icon>x.ico</Icon><Hint>Tool</Hint><Command>%commander_path%\t.exe</Command><Params>%LU</Params></Program>
              <Command><Hint>Names</Hint><Command>cm_ExecuteScript</Command><Param>c:\s\names.lua</Param><Param>%Ds</Param></Command>
              <Program><Command>C:\DC\Programs\v.exe</Command><StartPath>c:\dc\Programs\</StartPath><Icon>c:\dc\v.ico</Icon></Program>
              <Program><Command>c:\dcx\w.exe</Command></Program>
              <Program><Command>%COMMANDER_PATH%\Programs\JPEGView\JPEGView.exe</Command></Program>
              <Program><Command>%COMMANDER_PATH%\Programs\TeraCopy\TeraCopy.exe</Command><Params>Copy *%LW %Dt</Params></Program>
              <Program><Command>%COMMANDER_PATH%\Programs\MySR\MySetRenamer.exe</Command><Params>%L</Params></Program>
            </Row></MainToolbar></Toolbars>
            <Behaviours><LynxLike>False</LynxLike><DateTimeFormat>dd.MM.yyyy hh:nn</DateTimeFormat></Behaviours>
            <Fonts><Main><Name>Segoe UI Semibold</Name><Size>15</Size><Style>1</Style></Main></Fonts>
            <SearchTemplates><Template><Name>Not older than 1 hour</Name><FilesMasks>*</FilesMasks><IsNotOlderThan>True</IsNotOlderThan><NotOlderThan>1</NotOlderThan><NotOlderThanUnit>2</NotOlderThanUnit></Template></SearchTemplates>
            </doublecmd>
            """);
        AppSettings settings = AppSettings.CreateDefault();
        DoubleCommanderImport.Apply(settings, new DoubleCommanderImport.Source(@"c:\dc", temp.Path), name => name is "cm_Copy" or "cm_Refresh" or "cm_ActivateTabByIndex");

        Assert.Equal(("#00FF00", "#141414", "#808080", "#808080"), (settings.Colors.Foreground, settings.Colors.Background2, settings.Colors.Cursor, settings.Colors.InactiveCursor));
        Assert.Equal(("Segoe UI", "SemiBold", 20.0), (settings.FontFamily, settings.FontWeight, settings.FontSize));
        Assert.Equal((false, "dd.MM.yyyy HH:mm"), (settings.Behavior.LynxNavigation, settings.Behavior.DateFormat));
        Assert.Equal(["F5", "Alt+1", "Shift+F12"], settings.Hotkeys.Select(h => h.Keys)); // the palette replaces the menu
        Assert.Equal("cm_Options", settings.Toolbar[0].Target); // must stay reachable
        Assert.Equal([ToolbarKind.Command, ToolbarKind.Command, ToolbarKind.Separator, ToolbarKind.Program, ToolbarKind.Script, ToolbarKind.Program, ToolbarKind.Program, ToolbarKind.Menu], settings.Toolbar.Select(t => t.Kind));
        Assert.Equal(@"%commander_path%\t.exe", settings.Toolbar[3].Target); // stays a variable: the folder of this program
        Assert.Equal(("names", "%Ds"), (settings.Toolbar[4].Target, settings.Toolbar[4].Parameters));
        ToolbarItem fixedPath = settings.Toolbar[5]; // names the folder of Double Commander
        Assert.Equal((@"%COMMANDER_PATH%\Programs\v.exe", @"%COMMANDER_PATH%\Programs\", @"%COMMANDER_PATH%\v.ico"), (fixedPath.Target, fixedPath.StartPath, fixedPath.Icon));
        Assert.Equal(@"c:\dcx\w.exe", settings.Toolbar[6].Target); // another folder; there are no buttons for JPEGView and TeraCopy
        Assert.Equal(["cm_PadNumbers", "cm_DownloadedSet"], settings.Toolbar[7].Items.Select(t => t.Target)); // the second never had a button there
        Assert.Equal((1, AgeUnit.Hours, "#FF9A72"), (settings.Highlights[0].NotOlderThan!.Value, settings.Highlights[0].Unit, settings.Highlights[0].Color));
        Assert.Equal("#B0B000", settings.Highlights[1].Color);
    }

    [Fact]
    public void Double_commander_is_found_installed_or_unpacked()
    {
        using var temp = new TempDirectory();
        string installed = temp["programs"], roaming = temp["roaming"], tool = temp.Dir(@"disk\utils\Double Commander");
        DoubleCommanderImport.Source? Find() => DoubleCommanderImport.Find(installed, roaming, DoubleCommanderImport.PortableCopies(temp["disk"]));
        Assert.Null(Find()); // no settings anywhere
        string settings = Path.GetDirectoryName(temp.File(@"disk\utils\Double Commander\settings\doublecmd.xml"))!;
        Assert.Equal(new(tool, settings), Find());
        temp.File(@"roaming\doublecmd.xml");
        Assert.Equal(new(installed, roaming), Find());
        temp.File(@"programs\doublecmd.xml");
        Assert.Equal(new(installed, installed), Find());
    }

    private sealed class Bridge : IScriptBridge
    {
        public readonly List<string> Lines = [];
        public JsonNode? Handle(string method, JsonObject arguments)
        {
            lock (Lines) Lines.Add($"{method}:{arguments["command"]}{arguments["side"]}{arguments["names"]?.ToJsonString()}");
            return method switch
            {
                "panel" => new JsonObject { ["Path"] = @"c:\täst" },
                "command" when (string)arguments["command"]! == "cm_Bad" => throw new InvalidOperationException("no such command"),
                _ => null,
            };
        }
        public void Output(string line, bool isError) { lock (Lines) Lines.Add((isError ? "err " : "out ") + line); }
    }

    [Fact]
    public async Task Scripts_talk_to_the_commander()
    {
        using var temp = new TempDirectory();
        string script = temp.File("demo script.ps1", """
            # name: Demo
            param($First, $Second)
            Write-Output "args=$First|$Second"
            Write-Output (Get-AcPanel Other).Path
            Invoke-Ac cm_Refresh
            Select-AcItem 'one','two'
            try { Invoke-Ac cm_Bad } catch { Write-Output "caught $_" }
            """);
        File.WriteAllText(script, File.ReadAllText(script), new UTF8Encoding(true));
        Assert.Equal("Demo", ScriptInfo.Load(temp.Path).Single().Name);
        var bridge = new Bridge();
        int exit = await new ScriptHost(bridge).RunAsync(script, ["a b", "täst"], temp.Path);
        string log = string.Join("\n", bridge.Lines);
        Assert.True(exit == 0, log);
        Assert.Contains("out args=a b|täst", log);
        Assert.Contains(@"out c:\täst", log);
        Assert.Contains("command:cm_Refresh", log);
        Assert.Contains("select:Active[\"one\",\"two\"]", log);
        Assert.Contains("out caught no such command", log);
    }

    [Fact]
    public async Task Script_errors_are_reported()
    {
        using var temp = new TempDirectory();
        var bridge = new Bridge();
        int exit = await new ScriptHost(bridge).RunAsync(temp.File("bad.ps1", "throw 'broken on purpose'"), [], temp.Path);
        Assert.Equal(1, exit);
        Assert.Contains(bridge.Lines, l => l.StartsWith("err ") && l.Contains("broken on purpose"));
    }
}
