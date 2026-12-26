using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlesteCommander.Core.Devices;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Rename;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Core.Settings;

public enum TypingAction { None, CommandLine, QuickSearch, QuickFilter }

public sealed class ColorSettings
{
    public string Foreground { get; set; } = "#00FF00";
    public string Background { get; set; } = "#000000";
    public string Background2 { get; set; } = "#141414";
    public string Mark { get; set; } = "#FF0000";
    public string Cursor { get; set; } = "#808080";
    public string CursorText { get; set; } = "#EDF2F4";
    public string InactiveCursor { get; set; } = "#808080";
    public string Window { get; set; } = "#353535";
    public string Header { get; set; } = "#3E3E3E";
    public string Tab { get; set; } = "#5D5D5D";
    public string ActivePath { get; set; } = "#2982DB";
    public string ActivePathText { get; set; } = "#FFFFFF";
    public string WindowText { get; set; } = "#FFFFFF";
    public string GaugeStart { get; set; } = "#00BD00";
    public string GaugeEnd { get; set; } = "#D0BD00";
    public string GaugeFull { get; set; } = "#E03030";
    public string GaugeBack { get; set; } = "#F0F0F0";
}

public sealed class ColumnSettings
{
    public double Extension { get; set; } = 67;
    public double Size { get; set; } = 112;
    public double Date { get; set; } = 196;
    public double Attributes { get; set; } = 44;
}

/// <summary>Color for rows that match. Exactly one of Masks and NotOlderThan is used; the first matching rule wins.</summary>
public sealed class HighlightRule
{
    public string Name { get; set; } = "";
    public string Masks { get; set; } = "";
    public int? NotOlderThan { get; set; }
    public AgeUnit Unit { get; set; } = AgeUnit.Hours;
    public string Color { get; set; } = "#FFFFFF";
}

public enum ToolbarKind { Command, Program, Script, Separator, Menu }

public sealed class ToolbarItem
{
    public ToolbarKind Kind { get; set; }
    public string Hint { get; set; } = "";
    /// <summary>Command name, program path or script name.</summary>
    public string Target { get; set; } = "";
    public string Parameters { get; set; } = "";
    public string StartPath { get; set; } = "";
    /// <summary>Optional: image, ico, exe, or "file.dll,index".</summary>
    public string Icon { get; set; } = "";
    public List<ToolbarItem> Items { get; set; } = [];
}

public sealed class HotkeyBinding
{
    public string Keys { get; set; } = "";
    public string Command { get; set; } = "";
    public string Parameter { get; set; } = "";
}

public sealed class HotDirectory
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}

public sealed class BehaviorSettings
{
    public bool ShowHidden { get; set; } = true;
    public bool UseRecycleBin { get; set; } = true;
    public bool ConfirmDelete { get; set; } = true;
    public bool ConfirmCopyMove { get; set; } = true;
    /// <summary>Reads copies back and compares them. The copy dialog can decide otherwise.</summary>
    public bool VerifyCopies { get; set; }
    public bool LynxNavigation { get; set; } = true;
    public bool SpaceMovesDown { get; set; } = true;
    public bool NaturalSorting { get; set; }
    public bool DirectoriesFirst { get; set; } = true;
    public bool SmoothScrolling { get; set; } = true;
    public bool FlashUpdatedFiles { get; set; } = true;
    public bool RestoreTabs { get; set; } = true;
    public TypingAction Typing { get; set; } = TypingAction.QuickSearch;
    public TypingAction TypingCtrlAlt { get; set; } = TypingAction.QuickFilter;
    public SizeStyle SizeStyle { get; set; } = SizeStyle.Float;
    public string DateFormat { get; set; } = "dd.MM.yyyy HH:mm:ss";

    public string SizeText(FileItem item)
    {
        if (!item.IsDirectory) return SizeFormat.Format(item.Length, SizeStyle);
        return item.CalculatedSize switch
        {
            >= 0 => SizeFormat.Format(item.CalculatedSize, SizeStyle),
            FileItem.SizeWaiting => "<WAIT>",
            FileItem.SizeInWork => "<CALC>",
            _ => item.IsLink ? "<LNK>" : "<DIR>",
        };
    }

    public string DateText(FileItem item)
    {
        if (item.ModifiedUtcTicks <= 0) return "";
        try { return item.Modified.ToString(DateFormat); }
        catch (FormatException) { return item.Modified.ToString("g"); }
    }
}

public sealed class ToolSettings
{
    public string Terminal { get; set; } = "cmd.exe";
    public string TerminalKeepOpen { get; set; } = "/K {command}";
    /// <summary>Empty: the built-in viewer, editor. A path: that program, with "%p" as default parameters.</summary>
    public string Viewer { get; set; } = "";
    public string ViewerParameters { get; set; } = "%p";
    public string Editor { get; set; } = "";
    public string EditorParameters { get; set; } = "%p";
    public string Differ { get; set; } = "";
    public string DifferParameters { get; set; } = "%ps %pt";
    /// <summary>Downloaded sets get their directories below. Empty until the first time.</summary>
    public string VideoAndImagesDirectory { get; set; } = "";
    public string VideoOrImagesDirectory { get; set; } = "";

    /// <summary>What the file has and this version does not know.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    /// <summary>Up to 0.10.0, these two directories had other names.</summary>
    internal void TakeOverOldNames()
    {
        foreach (var (name, value) in Unknown ?? [])
        {
            if (value.ValueKind != JsonValueKind.String) continue;
            if (name.EndsWith("4kDirectory", StringComparison.Ordinal)) VideoAndImagesDirectory = value.GetString()!;
            else if (name.EndsWith("sDirectory", StringComparison.Ordinal)) VideoOrImagesDirectory = value.GetString()!;
        }
        Unknown = null;
    }
}

public sealed class AppSettings
{
    public const int CurrentVersion = 3;

    public int Version { get; set; } = CurrentVersion;
    public string FontFamily { get; set; } = "Segoe UI";
    public string FontWeight { get; set; } = "SemiBold";
    public double FontSize { get; set; } = 20;
    public double RowSpacing { get; set; } = 1;
    public double IconSize { get; set; } = 16;
    public double ToolbarIconSize { get; set; } = 26;
    public string MonoFont { get; set; } = "Consolas";
    public double MonoFontSize { get; set; } = 15;

    public bool ShowToolbar { get; set; } = true;
    public bool ShowDriveBar { get; set; } = true;
    public bool ShowTabs { get; set; } = true;
    public bool ShowCommandLine { get; set; } = true;
    public bool ShowStatusBar { get; set; } = true;
    public bool ShowFunctionKeys { get; set; }
    public bool HorizontalPanels { get; set; }

    public ColorSettings Colors { get; set; } = new();
    public ColumnSettings Columns { get; set; } = new();
    public BehaviorSettings Behavior { get; set; } = new();
    public ToolSettings Tools { get; set; } = new();
    public List<HighlightRule> Highlights { get; set; } = [];
    public List<ToolbarItem> Toolbar { get; set; } = [];
    public List<HotkeyBinding> Hotkeys { get; set; } = [];
    /// <summary>Phones with Aleste Link that this PC is paired with.</summary>
    public List<LinkPhone> Phones { get; set; } = [];
    public List<HotDirectory> HotDirectories { get; set; } = [];
    public List<SearchQuery> SearchTemplates { get; set; } = [];
    public List<RenamePreset> RenamePresets { get; set; } = [];

    public AppSettings Clone() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, SettingsStore.Json), SettingsStore.Json)!;

    private const string SetRenamer = "97FCA65646390D8C", DownloadHelper = "C1AC6A02A9035C59";

    /// <summary>Two programs are known by the checksum of their name only. Tests give their own for names that they have made up.</summary>
    internal static Func<string, string> KeyOf { get; set; } = name => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..SetRenamer.Length];

    /// <summary>
    /// Some small programs have become commands. Their buttons run the command and keep their hint and icon.
    /// Icons from the folders of these programs come along with this one, so that the folders are not needed.
    /// Only whole names count: this happens at every start, and a program of somebody else would lose its button.
    /// </summary>
    internal static void UseBuiltInTools(List<ToolbarItem> items)
    {
        foreach (ToolbarItem item in items)
        {
            string? command = (item.Kind, Path.GetFileNameWithoutExtension(item.Target).ToLowerInvariant()) switch
            {
                (ToolbarKind.Script, "comparenames") => "cm_CompareNames",
                (ToolbarKind.Program, "unzipfromlist") => "cm_UnzipEach",
                (ToolbarKind.Program, var name) when KeyOf(name) == DownloadHelper => "cm_DownloadedSet",
                // With a list of files it adds zeros, with a directory it renames the ones below.
                (ToolbarKind.Program, var name) when KeyOf(name) == SetRenamer => item.Parameters.Contains("%L") ? "cm_PadNumbers" : "cm_RenameSets",
                _ => null,
            };
            if (command is not null) (item.Kind, item.Target, item.Parameters, item.StartPath) = (ToolbarKind.Command, command, "", "");
            string? icon = Path.GetFileName(item.Icon).ToLowerInvariant() switch
            {
                "pad.ico" => "PadNumbers",
                "unzipfromlist.exe" => "UnzipEach",
                "compare by similar names.ico" => "CompareNames",
                "nasr.ico" when item.Target is "cm_RenameSets" or "cm_PadNumbers" => "RenameSets", // the one of the program
                _ => null,
            };
            if (item.Kind == ToolbarKind.Command && icon is not null) item.Icon = $@"%COMMANDER_PATH%\Icons\{icon}.ico";
            UseBuiltInTools(item.Items);
        }
    }

    /// <summary>
    /// Puts the buttons of new commands on a toolbar from before them. The version sees to it that this happens only once: a button that was removed since then stays away.
    /// </summary>
    internal void AddNewButtons()
    {
        static bool Has(List<ToolbarItem> items, string command) => items.Exists(i => (i.Kind == ToolbarKind.Command && i.Target == command) || Has(i.Items, command));
        if (Version < 2 && !Has(Toolbar, "cm_CheckSumCalc") && !Has(Toolbar, "cm_CheckSumVerify"))
        {
            // A group of its own beside the other tools for files, as on the default toolbar.
            int at = Toolbar.FindLastIndex(i => i is { Kind: ToolbarKind.Command, Target: "cm_SetFileProperties" or "cm_MultiRename" }) is >= 0 and var tool ? tool + 1 : Toolbar.Count;
            var group = new[] { "cm_CheckSumCalc", "cm_CheckSumVerify" }.Select(c => new ToolbarItem { Kind = ToolbarKind.Command, Target = c }).ToList();
            if (at > 0 && Toolbar[at - 1].Kind != ToolbarKind.Separator) group.Insert(0, new ToolbarItem { Kind = ToolbarKind.Separator });
            if (at < Toolbar.Count && Toolbar[at].Kind != ToolbarKind.Separator) group.Add(new ToolbarItem { Kind = ToolbarKind.Separator });
            Toolbar.InsertRange(at, group);
        }
        Version = Math.Max(Version, CurrentVersion);
    }

    public static AppSettings CreateDefault() => new()
    {
        Highlights = DefaultSettings.Highlights(),
        Toolbar = DefaultSettings.Toolbar(),
        Hotkeys = DefaultSettings.Hotkeys(),
        SearchTemplates = DefaultSettings.Templates(),
    };
}

public sealed class TabSession
{
    public string Path { get; set; } = "";
    public SortField Sort { get; set; }
    public bool Descending { get; set; }
    public string Current { get; set; } = "";
}

public sealed class PanelSession
{
    public List<TabSession> Tabs { get; set; } = [];
    public int ActiveTab { get; set; }
}

/// <summary>State that changes all the time and is kept apart from the settings.</summary>
public sealed class SessionState
{
    public PanelSession Left { get; set; } = new();
    public PanelSession Right { get; set; } = new();
    public bool RightActive { get; set; }
    public double SplitRatio { get; set; } = 0.5;
    public double X { get; set; } = double.NaN;
    public double Y { get; set; } = double.NaN;
    public double Width { get; set; } = 1280;
    public double Height { get; set; } = 800;
    public bool Maximized { get; set; } = true;
    public List<string> DirectoryHistory { get; set; } = [];
    public List<string> CommandHistory { get; set; } = [];
    public List<string> MaskHistory { get; set; } = [];
    public List<string> SearchTextHistory { get; set; } = [];
    /// <summary>The last choice in the dialog for checksums.</summary>
    public ChecksumKind Checksum { get; set; }

    public static void Remember(List<string> history, string entry, int limit = 60)
    {
        if (string.IsNullOrWhiteSpace(entry)) return;
        history.RemoveAll(e => e.Equals(entry, StringComparison.OrdinalIgnoreCase));
        history.Insert(0, entry);
        if (history.Count > limit) history.RemoveRange(limit, history.Count - limit);
    }
}

/// <summary>Loads and saves settings.json and session.json.</summary>
public sealed class SettingsStore(string directory)
{
    private const string SettingsFile = "settings.json", SessionFile = "session.json";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string DirectoryPath { get; } = directory;
    public string ScriptsPath => Path.Combine(DirectoryPath, "scripts");
    public bool IsFirstRun => !File.Exists(Path.Combine(DirectoryPath, SettingsFile));

    /// <summary>Set when a file could not be read. Defaults stand in for it then.</summary>
    public string? LoadError { get; private set; }

    /// <summary>Files that could not be read, and whether a copy of them is safe.</summary>
    private readonly Dictionary<string, bool> _unread = [];

    /// <summary>The settings as they were last read or written here, and the contents of the file at that time.</summary>
    private string _known = "", _file = "";

    /// <summary>--config wins, then a "config" directory beside the program (portable), then the user profile.</summary>
    public static string DefaultDirectory(string? fromCommandLine)
    {
        if (!string.IsNullOrWhiteSpace(fromCommandLine)) return PathUtil.Full(fromCommandLine, Environment.CurrentDirectory);
        string portable = Path.Combine(AppContext.BaseDirectory, "config");
        return Directory.Exists(portable)
            ? portable
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AlesteCommander");
    }

    public AppSettings LoadSettings()
    {
        AppSettings settings = Load<AppSettings>(SettingsFile) ?? AppSettings.CreateDefault();
        AppSettings.UseBuiltInTools(settings.Toolbar);
        settings.Tools.TakeOverOldNames();
        // The cursor of the inactive panel was a dark bar once. As a frame it would hardly be seen in that color.
        if (settings.Version < 3 && settings.Colors.InactiveCursor.Equals("#3C3C3C", StringComparison.OrdinalIgnoreCase)) settings.Colors.InactiveCursor = new ColorSettings().InactiveCursor;
        settings.AddNewButtons();
        _known = JsonSerializer.Serialize(settings, Json);
        return settings;
    }

    public SessionState LoadSession() => Load<SessionState>(SessionFile) ?? new SessionState();
    public void Save(AppSettings settings) => _known = _file = Write(SettingsFile, settings);
    public void Save(SessionState session) => Write(SessionFile, session);

    /// <summary>
    /// Writes only what was changed here. Another window may have saved newer settings in the meantime,
    /// and defaults must not replace a file that could not be read.
    /// </summary>
    public void SaveOnExit(AppSettings settings, SessionState session)
    {
        if (_unread.GetValueOrDefault(SessionFile, true)) Save(session);
        if (_unread.ContainsKey(SettingsFile) || JsonSerializer.Serialize(settings, Json) == _known) return;
        string path = Path.Combine(DirectoryPath, SettingsFile);
        if (!File.Exists(path) || File.ReadAllText(path) == _file) Save(settings);
    }

    private T? Load<T>(string name) where T : class
    {
        string path = Path.Combine(DirectoryPath, name);
        if (!File.Exists(path)) return null;
        try
        {
            string text = Read(path);
            if (name == SettingsFile) _file = text;
            return JsonSerializer.Deserialize<T>(text, Json);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            LoadError = $"{path}: {e.Message}";
            try { KeepCopy(path); _unread[name] = true; }
            catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { _unread[name] = false; }
            return null;
        }
    }

    /// <summary>A backup program or another window may hold the file for a moment.</summary>
    private static string Read(string path)
    {
        for (int attempt = 0; ; attempt++)
            try { return File.ReadAllText(path); }
            catch (IOException) when (attempt < 5) { Thread.Sleep(100); }
    }

    private static void KeepCopy(string path) => File.Copy(path, path + ".bad", overwrite: true);

    private string Write<T>(string name, T value)
    {
        Directory.CreateDirectory(DirectoryPath);
        string path = Path.Combine(DirectoryPath, name);
        // Nobody has seen what is in there, so it is not overwritten before a copy exists.
        if (!_unread.GetValueOrDefault(name, true) && File.Exists(path)) KeepCopy(path);
        string temporary = path + ".tmp", text = JsonSerializer.Serialize(value, Json);
        File.WriteAllText(temporary, text);
        FileCopy.Flush(temporary);
        File.Move(temporary, path, overwrite: true);
        _unread.Remove(name);
        return text;
    }
}
