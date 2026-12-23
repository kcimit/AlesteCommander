using System.IO;
using System.Reflection;
using System.Windows.Media;
using AlesteCommander.Commands;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Scripting;
using AlesteCommander.Core.Search;
using AlesteCommander.Core.Settings;

namespace AlesteCommander.ViewModels;

/// <summary>All settings. Works on a copy; Apply makes it the real one, and without that it is simply forgotten.</summary>
public sealed class SettingsViewModel : ObservableObject
{
    public static readonly string[] PageNames = ["Appearance", "Colors", "Highlighting", "Behavior", "Keyboard", "Toolbar", "Favorites", "Programs", "Scripts", "Import"];

    private readonly IAppHost _host;
    private readonly IDialogs _dialogs;

    /// <param name="page">Name of the page to start with. The first one when there is no such page.</param>
    public SettingsViewModel(IAppHost host, IDialogs dialogs, string page = "")
    {
        (_host, _dialogs, Draft) = (host, dialogs, host.Settings.Clone());
        ApplyCommand = new RelayCommand(Apply);
        AcceptCommand = new RelayCommand(() => { Apply(); CloseRequested?.Invoke(); });
        SelectedPage = PageNames.FirstOrDefault(p => p.Equals(page, StringComparison.OrdinalIgnoreCase)) ?? PageNames[0];
    }

    public AppSettings Draft { get; private set; }

    public string SelectedPage { get; set { if (Set(ref field, value)) Page = CreatePage(); } } = "";

    /// <summary>A FormPage, ListPage or ScriptsPage.</summary>
    public object Page { get; private set => Set(ref field, value); } = null!;

    public RelayCommand ApplyCommand { get; }
    public RelayCommand AcceptCommand { get; }

    public event Action? CloseRequested;

    /// <summary>Shows a list in a window of its own and returns when that is closed. For the entries of toolbar menus.</summary>
    public Action<string, ListPage>? ShowList { get; set; }

    public void Apply() => _host.ReplaceSettings(Draft.Clone());

    private object CreatePage() => SelectedPage switch
    {
        "Colors" => ColorsPage(),
        "Highlighting" => HighlightingPage(),
        "Behavior" => BehaviorPage(),
        "Keyboard" => KeyboardPage(),
        "Toolbar" => ToolbarPage(Draft.Toolbar),
        "Favorites" => FavoritesPage(),
        "Programs" => ProgramsPage(),
        "Scripts" => new ScriptsPage(_host, _dialogs),
        "Import" => ImportPage(),
        _ => AppearancePage(),
    };

    private string TitleOf(string command) => _host.Commands.Find(command)?.Title ?? command;

    private FormPage AppearancePage()
    {
        AppSettings s = Draft;
        string[] weights = ["Light", "Normal", "Medium", "SemiBold", "Bold"];
        var families = Fonts.SystemFontFamilies.Select(f => f.Source).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        return new FormPage(
        [
            new HeadingField("File list"),
            new ChoiceField("Font", families, families.IndexOf(s.FontFamily), i => s.FontFamily = families[i]),
            new ChoiceField("Weight", weights, Array.IndexOf(weights, s.FontWeight), i => s.FontWeight = weights[i]),
            TextField.Number("Size", s.FontSize, 6, 60, v => s.FontSize = v),
            TextField.Number("Space between rows", s.RowSpacing, 0, 30, v => s.RowSpacing = v),
            TextField.Number("Icon size", s.IconSize, 8, 64, v => s.IconSize = v),
            new TextField("Date format", s.Behavior.DateFormat, v => s.Behavior.DateFormat = v, 220),
            new ChoiceField("File sizes", ["Short (1.5 K, 28.0 G)", "Exact bytes"], (int)s.Behavior.SizeStyle, i => s.Behavior.SizeStyle = (SizeStyle)i),
            new HeadingField("Viewer, editor and console"),
            new ChoiceField("Font", families, families.IndexOf(s.MonoFont), i => s.MonoFont = families[i]),
            TextField.Number("Size", s.MonoFontSize, 6, 60, v => s.MonoFontSize = v),
            new HeadingField("Window"),
            new FlagField("Toolbar", s.ShowToolbar, v => s.ShowToolbar = v),
            new FlagField("Drive buttons", s.ShowDriveBar, v => s.ShowDriveBar = v),
            new FlagField("Tabs", s.ShowTabs, v => s.ShowTabs = v),
            new FlagField("Status line", s.ShowStatusBar, v => s.ShowStatusBar = v),
            new FlagField("Command line", s.ShowCommandLine, v => s.ShowCommandLine = v),
            new FlagField("Function key buttons", s.ShowFunctionKeys, v => s.ShowFunctionKeys = v),
            new FlagField("Panels above each other", s.HorizontalPanels, v => s.HorizontalPanels = v),
            TextField.Number("Toolbar icon size", s.ToolbarIconSize, 12, 80, v => s.ToolbarIconSize = v),
        ]);
    }

    private FormPage ColorsPage()
    {
        ColorSettings colors = Draft.Colors;
        ColorField Color(string label, string name)
        {
            PropertyInfo property = typeof(ColorSettings).GetProperty(name)!;
            return new ColorField(label, (string)property.GetValue(colors)!, v => property.SetValue(colors, v));
        }
        return new FormPage(
        [
            new HeadingField("File list"),
            Color("Text", nameof(colors.Foreground)), Color("Background", nameof(colors.Background)), Color("Background of every second row", nameof(colors.Background2)), Color("Marked files", nameof(colors.Mark)),
            Color("Cursor", nameof(colors.Cursor)), Color("Text under the cursor", nameof(colors.CursorText)), Color("Frame of the cursor in the inactive panel", nameof(colors.InactiveCursor)),
            new HeadingField("Window"),
            Color("Background", nameof(colors.Window)), Color("Text", nameof(colors.WindowText)), Color("Column titles", nameof(colors.Header)), Color("Active tab", nameof(colors.Tab)),
            Color("Active path", nameof(colors.ActivePath)), Color("Text of the active path", nameof(colors.ActivePathText)),
            new HeadingField("Free space"),
            Color("Used, left end", nameof(colors.GaugeStart)), Color("Used, right end", nameof(colors.GaugeEnd)), Color("Nearly full", nameof(colors.GaugeFull)), Color("Free", nameof(colors.GaugeBack)),
            new ActionField(("Reset to the standard colors", () => { Draft.Colors = new ColorSettings(); Page = CreatePage(); })) { Above = 14 },
        ]);
    }

    private ListPage<HighlightRule> HighlightingPage() => new(Draft.Highlights, () => new HighlightRule { Name = "New rule", Masks = "*.xyz" }, (rule, changed) =>
    [
        new NoteField("The first matching rule wins. With a mask and an age, both must match. Masks apply to files only.") { Below = 8 },
        new TextField("Name", rule.Name, v => { rule.Name = v; changed(); }),
        new TextField("File masks", rule.Masks, v => { rule.Masks = v; changed(); }),
        new RowField("Not older than", new TextField("", rule.NotOlderThan?.ToString() ?? "", v => rule.NotOlderThan = int.TryParse(v, out int n) && n > 0 ? n : null, 70),
            new ChoiceField("", Enum.GetNames<AgeUnit>(), (int)rule.Unit, i => rule.Unit = (AgeUnit)i)),
        new ColorField("Color", rule.Color, v => { rule.Color = v; changed(); }),
    ], r => r.Name.Length > 0 ? r.Name : r.Masks, color: r => r.Color);

    private FormPage BehaviorPage()
    {
        BehaviorSettings b = Draft.Behavior;
        string[] typing = ["Nothing", "Command line", "Quick search", "Quick filter"];
        return new FormPage(
        [
            new HeadingField("Files"),
            new FlagField("Show hidden and system files", b.ShowHidden, v => b.ShowHidden = v),
            new FlagField("Directories always on top", b.DirectoriesFirst, v => b.DirectoriesFirst = v),
            new FlagField("Sort numbers by value (file2 before file10)", b.NaturalSorting, v => b.NaturalSorting = v),
            new FlagField("Let new and changed files glow", b.FlashUpdatedFiles, v => b.FlashUpdatedFiles = v),
            new HeadingField("Copying and deleting"),
            new FlagField("Delete to the recycle bin (Shift+Del does the opposite)", b.UseRecycleBin, v => b.UseRecycleBin = v),
            new FlagField("Ask before moving to the recycle bin", b.ConfirmDelete, v => b.ConfirmDelete = v),
            new FlagField("Show the target dialog before copying and moving", b.ConfirmCopyMove, v => b.ConfirmCopyMove = v),
            new FlagField("Verify copies: read them back and compare them with the originals", b.VerifyCopies, v => b.VerifyCopies = v),
            new HeadingField("Keyboard and mouse"),
            new FlagField("Left and right arrow change the directory", b.LynxNavigation, v => b.LynxNavigation = v),
            new FlagField("Space moves the cursor down", b.SpaceMovesDown, v => b.SpaceMovesDown = v),
            new FlagField("Smooth scrolling", b.SmoothScrolling, v => b.SmoothScrolling = v),
            new ChoiceField("Typing letters", typing, (int)b.Typing, i => b.Typing = (TypingAction)i),
            new ChoiceField("Ctrl+Alt+letters", typing, (int)b.TypingCtrlAlt, i => b.TypingCtrlAlt = (TypingAction)i),
            new HeadingField("Start"),
            new FlagField("Open the tabs of the last session", b.RestoreTabs, v => b.RestoreTabs = v),
        ]);
    }

    private ListPage<HotkeyBinding> KeyboardPage()
    {
        Draft.Hotkeys = Grouped(Draft.Hotkeys);
        return new ListPage<HotkeyBinding>(Draft.Hotkeys, () => new HotkeyBinding(), (binding, changed) =>
        {
            var warning = new NoteField(Conflict(binding), NoteStyle.Warning);
            return
            [
                new KeysField("Keys", binding.Keys, v => { binding.Keys = v; changed(); warning.Text = Conflict(binding); }),
                new CommandField("Command", binding.Command, _host.Commands, _dialogs, v => { binding.Command = v; changed(); }),
                new TextField("Parameter", binding.Parameter, v => { binding.Parameter = v; changed(); }),
                new NoteField("Click into \"Keys\" and press the combination you want. Tab goes on to the next field."),
                warning,
                new ActionField(("Reset all keys to the defaults", () => { Draft.Hotkeys = DefaultSettings.Hotkeys(); Page = CreatePage(); })) { Above = 20 },
            ];
        }, h => $"{TitleOf(h.Command)}  {h.Parameter}", lead: h => h.Keys) { ListWidth = 470 };
    }

    /// <summary>Grouped by command, as that is what people look for. Of keys used twice only the first ones work, so those keep their order.</summary>
    private List<HotkeyBinding> Grouped(List<HotkeyBinding> bindings)
    {
        var result = bindings.OrderBy(h => _host.Commands.Find(h.Command)?.Category).ThenBy(h => _host.Commands.Find(h.Command)?.Title).ToList();
        foreach (var same in bindings.GroupBy(h => KeyChord.Parse(h.Keys)).Where(g => g.Key is not null && g.Count() > 1))
        {
            var places = same.Select(h => result.IndexOf(h)).Order().ToList();
            foreach (var (place, binding) in places.Zip(same)) result[place] = binding;
        }
        return result;
    }

    private string Conflict(HotkeyBinding binding)
    {
        if (KeyChord.Parse(binding.Keys) is not { } chord) return "";
        HotkeyBinding? other = Draft.Hotkeys.FirstOrDefault(h => h != binding && KeyChord.Parse(h.Keys) is { } used && used.Equals(chord));
        return other is null ? "" : $"Also used for: {TitleOf(other.Command)}. Only the first one works.";
    }

    private ListPage<ToolbarItem> ToolbarPage(List<ToolbarItem> items) => new(items, () => new ToolbarItem { Kind = ToolbarKind.Command, Target = "cm_Refresh" }, (item, changed) =>
    {
        DependentFields details = null!;
        details = new DependentFields(() => ToolbarFields(item, changed, () => details.Update()));
        return [new ChoiceField("Type", Enum.GetNames<ToolbarKind>(), (int)item.Kind, i => { item.Kind = (ToolbarKind)i; changed(); details.Update(); }), details];
    }, i => i.Kind == ToolbarKind.Separator ? "────────" : i.Hint.Length > 0 ? i.Hint : _host.Commands.Find(i.Target)?.Title ?? PathUtil.FileName(i.Target));

    private List<SettingField> ToolbarFields(ToolbarItem item, Action changed, Action update)
    {
        if (item.Kind == ToolbarKind.Separator) return [];
        var fields = new List<SettingField> { new TextField("Hint", item.Hint, v => { item.Hint = v; changed(); }) };
        switch (item.Kind)
        {
            case ToolbarKind.Command:
                fields.Add(new CommandField("Command", item.Target, _host.Commands, _dialogs, v => { item.Target = v; changed(); }));
                break;
            case ToolbarKind.Program:
                fields.Add(new TextField("Program", item.Target, v => { item.Target = v; changed(); }));
                fields.Add(new TextField("Start in", item.StartPath, v => item.StartPath = v));
                break;
            case ToolbarKind.Script:
                var scripts = ScriptInfo.Load(_host.Store.ScriptsPath).Select(s => s.Id).ToList();
                fields.Add(new ChoiceField("Script", scripts, scripts.FindIndex(s => s.Equals(item.Target, StringComparison.OrdinalIgnoreCase)), i => { item.Target = scripts[i]; changed(); }));
                break;
        }
        if (item.Kind != ToolbarKind.Menu) fields.Add(new TextField("Parameters", item.Parameters, v => item.Parameters = v));
        fields.Add(new TextField("Icon file", item.Icon, v => item.Icon = v));
        if (item.Kind is ToolbarKind.Program or ToolbarKind.Script)
            fields.Add(new NoteField("%p full path, %f name, %o name without extension, %e extension, %D directory, %L list file with full paths, %F with names. Followed by s, t, l, r: source, target, left, right panel (%Dt). %LU and %LW write the list as UTF-8 or UTF-16."));
        if (item.Kind == ToolbarKind.Menu)
            fields.Add(new ActionField(($"Edit the {item.Items.Count} entries …", () => { ShowList?.Invoke(item.Hint, ToolbarPage(item.Items)); update(); })) { Above = 6 });
        return fields;
    }

    private ListPage<HotDirectory> FavoritesPage() => new(Draft.HotDirectories, () => new HotDirectory { Name = _host.ActiveDirectory.Title, Path = _host.ActiveDirectory.Path }, (directory, changed) =>
    [
        new TextField("Name", directory.Name, v => { directory.Name = v; changed(); }),
        new TextField("Directory", directory.Path, v => { directory.Path = v; changed(); }),
        new NoteField("Ctrl+D opens this list. Variables such as %USERPROFILE% are allowed."),
    ], d => d.Name.Length > 0 ? d.Name : d.Path);

    private FormPage ProgramsPage()
    {
        ToolSettings t = Draft.Tools;
        return new FormPage(
        [
            new HeadingField("Terminal"),
            new TextField("Program (F9)", t.Terminal, v => t.Terminal = v),
            new TextField("Parameters to run a command", t.TerminalKeepOpen, v => t.TerminalKeepOpen = v),
            new HeadingField("External programs"),
            new NoteField("Leave a field empty to use the built-in viewer, editor and side-by-side compare."),
            new TextField("Viewer (F3)", t.Viewer, v => t.Viewer = v),
            new TextField("Parameters", t.ViewerParameters, v => t.ViewerParameters = v),
            new TextField("Editor (F4)", t.Editor, v => t.Editor = v),
            new TextField("Parameters", t.EditorParameters, v => t.EditorParameters = v),
            new TextField("Compare program", t.Differ, v => t.Differ = v),
            new TextField("Parameters", t.DifferParameters, v => t.DifferParameters = v),
            new HeadingField("Downloaded sets"),
            new NoteField("Where cm_DownloadedSet puts the sets."),
            new TextField("Video and images", t.VideoAndImagesDirectory, v => t.VideoAndImagesDirectory = v),
            new TextField("Video or images", t.VideoOrImagesDirectory, v => t.VideoOrImagesDirectory = v),
            new HeadingField("Variables"),
            new NoteField($"%COMMANDER_PATH% is the folder of this program: {AppContext.BaseDirectory.TrimEnd('\\')}", NoteStyle.Plain),
        ]);
    }

    private FormPage ImportPage()
    {
        DoubleCommanderImport.Source? found = DoubleCommanderImport.Find();
        string program = found?.ProgramDirectory ?? @"C:\Program Files\Double Commander", config = found?.ConfigDirectory ?? "";
        var result = new NoteField("", NoteStyle.Result);
        void Import()
        {
            try
            {
                // A damaged file ends it halfway, and then nothing may have changed.
                AppSettings draft = Draft.Clone();
                result.Text = "Imported: " + DoubleCommanderImport.Apply(draft, new DoubleCommanderImport.Source(program, config), n => _host.Commands.Find(n) is not null) + ". Press Apply or OK to use them.";
                Draft = draft;
            }
            catch (Exception e) when (e is IOException or System.Xml.XmlException or System.Text.Json.JsonException or UnauthorizedAccessException or KeyNotFoundException or FormatException or InvalidOperationException or ArgumentException)
            {
                result.Text = "Import failed: " + e.Message;
            }
        }
        void ResetEverything()
        {
            if (!_dialogs.Confirm("Settings", "Set everything in this dialog back to the defaults? Nothing is stored until you press Apply or OK.", "Reset")) return;
            // These two are made in other windows, and the question does not speak of them.
            var (templates, presets) = (Draft.SearchTemplates, Draft.RenamePresets);
            Draft = AppSettings.CreateDefault();
            (Draft.SearchTemplates, Draft.RenamePresets) = (templates, presets);
            Page = CreatePage();
        }
        return new FormPage(
        [
            new HeadingField("Double Commander"),
            new NoteField("Takes over colors, highlighting, font, keys, toolbar, favorites and search templates. Double Commander itself is not changed.", NoteStyle.Text),
            new NoteField("Toolbar programs below %COMMANDER_PATH% are expected in the folder of this program. Copy them there from the Double Commander folder.", NoteStyle.Text),
            new TextField("Program directory", program, v => program = v),
            new TextField("Directory of doublecmd.xml", config, v => config = v),
            new ActionField(("Import", Import)) { Above = 8, Below = 8 },
            result,
            new HeadingField("This program"),
            new NoteField($"Settings are stored in {_host.Store.DirectoryPath}", NoteStyle.Text),
            new ActionField(("Open that directory", () => _host.OpenExternally(_host.Store.DirectoryPath)), ("Reset everything", ResetEverything)) { Above = 6 },
        ]);
    }
}
