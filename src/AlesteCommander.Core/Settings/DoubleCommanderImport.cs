using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Core.Settings;

/// <summary>Takes over colors, highlighting, keys, toolbar, hotlist and templates from a Double Commander installation. Only reads.</summary>
public static partial class DoubleCommanderImport
{
    public sealed record Source(string ProgramDirectory, string ConfigDirectory);

    /// <summary>Commands that have no counterpart here on purpose: there is a single view.</summary>
    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase)
    {
        "cm_BriefView", "cm_ColumnsView", "cm_ThumbnailsView",
    };

    /// <summary>Programs whose work is done here: the viewer shows pictures, and copying verifies.</summary>
    private static readonly HashSet<string> DroppedPrograms = new(StringComparer.OrdinalIgnoreCase) { "JPEGView", "TeraCopy" };

    private static readonly string Installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Double Commander");

    public static Source? Find() => Find(Installed, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "doublecmd"),
        PortableCopies(Path.GetPathRoot(Environment.SystemDirectory)!));

    /// <summary>The settings of an installed program win over those of portable copies.</summary>
    internal static Source? Find(string installed, string roaming, IEnumerable<string> portable)
    {
        static IEnumerable<Source> Beside(string program) => [new(program, Path.Combine(program, "settings")), new(program, program)];
        return Beside(installed).Append(new Source(installed, roaming)).Concat(portable.SelectMany(Beside))
            .FirstOrDefault(s => File.Exists(Path.Combine(s.ConfigDirectory, "doublecmd.xml")));
    }

    /// <summary>A portable copy is usually unpacked to C:\Double Commander or one directory deeper, such as C:\Tools\Double Commander.</summary>
    internal static IEnumerable<string> PortableCopies(string root) =>
        Directory.EnumerateDirectories(root, "*", new EnumerationOptions()).Prepend(root).Select(d => Path.Combine(d, "Double Commander")).Where(Directory.Exists);

    /// <param name="isKnown">Tells which commands exist here, so that no dead buttons or keys are imported.</param>
    /// <returns>A short summary for the user.</returns>
    public static string Apply(AppSettings settings, Source source, Func<string, bool> isKnown)
    {
        XElement root = XDocument.Load(Path.Combine(source.ConfigDirectory, "doublecmd.xml")).Root!;

        ImportTemplates(settings, root);
        ImportLook(settings, root);
        int rules = ImportColors(settings, Path.Combine(source.ConfigDirectory, "colors.json"));
        ImportBehavior(settings, root);
        int buttons = ImportToolbar(settings, root, source, isKnown);
        AppSettings.UseBuiltInTools(settings.Toolbar);
        GroupHelpers(settings.Toolbar);
        int keys = ImportHotkeys(settings, Path.Combine(source.ConfigDirectory, (string?)root.Element("NameShortcutFile") ?? "shortcuts.scf"), isKnown);
        int directories = ImportHotDirectories(settings, root);
        KeepReachable(settings);
        return $"{keys} keyboard shortcuts, {buttons} toolbar buttons, {rules} highlight rules and {directories} favorite directories";
    }

    /// <summary>Double Commander has a menu for these two. Here they need a button and a key, or the user is locked out of the settings.</summary>
    private static void KeepReachable(AppSettings settings)
    {
        static bool Has(IEnumerable<ToolbarItem> items, string command) => items.Any(i => (i.Kind == ToolbarKind.Command && i.Target == command) || Has(i.Items, command));
        if (!Has(settings.Toolbar, "cm_Options")) settings.Toolbar.Insert(0, new ToolbarItem { Kind = ToolbarKind.Command, Target = "cm_Options" });
        if (settings.Hotkeys.Any(h => h.Command == "cm_DoAnyCmCommand")) return;
        settings.Hotkeys.RemoveAll(h => h.Keys.Equals("Shift+F12", StringComparison.OrdinalIgnoreCase));
        settings.Hotkeys.Add(new HotkeyBinding { Keys = "Shift+F12", Command = "cm_DoAnyCmCommand" });
    }

    /// <summary>
    /// The helpers for names and picture sets share one button. That for downloaded sets never had its own in Double Commander,
    /// so whoever renames sets gets an entry for it.
    /// </summary>
    private static void GroupHelpers(List<ToolbarItem> toolbar)
    {
        static bool IsHelper(ToolbarItem item) => item.Kind == ToolbarKind.Command && item.Target is "cm_CompareNames" or "cm_RenameSets" or "cm_PadNumbers" or "cm_DownloadedSet";
        var helpers = toolbar.Where(IsHelper).ToList();
        if (helpers.Exists(i => i.Target is "cm_RenameSets" or "cm_PadNumbers") && !helpers.Exists(i => i.Target == "cm_DownloadedSet"))
            helpers.Add(new ToolbarItem { Kind = ToolbarKind.Command, Target = "cm_DownloadedSet", Hint = "Move a downloaded set into a directory named after its page" });
        if (helpers.Count < 2) return;

        toolbar[toolbar.FindIndex(IsHelper)] = new ToolbarItem { Kind = ToolbarKind.Menu, Hint = "Helpers", Icon = @"%windir%\System32\shell32.dll,35", Items = helpers };
        toolbar.RemoveAll(IsHelper);
        for (int i = toolbar.Count - 1; i >= 0; i--) // nothing may be left between two separators
            if (toolbar[i].Kind == ToolbarKind.Separator && (i == toolbar.Count - 1 || toolbar[i + 1].Kind == ToolbarKind.Separator)) toolbar.RemoveAt(i);
    }

    private static string Color(long value) =>
        $"#{value & 0xFF:X2}{(value >> 8) & 0xFF:X2}{(value >> 16) & 0xFF:X2}";

    /// <summary>Negative numbers refer to Windows system colors, which do not fit a dark window. Those keep the default.</summary>
    private static string? Color(string? text) =>
        long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) && value is >= 0 and <= 0xFFFFFF ? Color(value) : null;

    private static bool Flag(XElement? parent, string name, bool fallback) =>
        bool.TryParse((string?)parent?.Element(name), out bool value) ? value : fallback;

    private static void ImportLook(AppSettings settings, XElement root)
    {
        XElement? font = root.Element("Fonts")?.Element("Main");
        if ((string?)font?.Element("Name") is { Length: > 0 } name && name != "default")
        {
            // Delphi names the weight inside the family name, WPF keeps them apart.
            foreach (string weight in new[] { "Semibold", "Semilight", "Light", "Black" })
                if (name.EndsWith(" " + weight, StringComparison.OrdinalIgnoreCase))
                {
                    settings.FontFamily = name[..^(weight.Length + 1)];
                    settings.FontWeight = weight == "Semibold" ? "SemiBold" : weight;
                    name = "";
                    break;
                }
            if (name.Length > 0)
            {
                settings.FontFamily = name;
                settings.FontWeight = ((int?)font!.Element("Style") & 1) == 1 ? "Bold" : "Normal";
            }
        }
        if ((int?)font?.Element("Size") is > 4 and < 60 and var points) settings.FontSize = Math.Round(points * 96 / 72.0, 1);

        XElement? layout = root.Element("Layout");
        settings.ShowTabs = Flag(layout, "DirectoryTabs", settings.ShowTabs);
        settings.ShowCommandLine = Flag(layout, "CmdLine", settings.ShowCommandLine);
        settings.ShowStatusBar = Flag(layout, "StatusBar", settings.ShowStatusBar);
        settings.ShowFunctionKeys = Flag(layout, "KeyButtons", settings.ShowFunctionKeys);
        settings.HorizontalPanels = Flag(layout, "HorizontalFilePanels", settings.HorizontalPanels);
    }

    private static void ImportBehavior(AppSettings settings, XElement root)
    {
        BehaviorSettings behavior = settings.Behavior;
        XElement? general = root.Element("Behaviours"), misc = root.Element("Miscellaneous");
        behavior.LynxNavigation = Flag(general, "LynxLike", behavior.LynxNavigation);
        behavior.ShowHidden = Flag(general, "ShowSystemFiles", behavior.ShowHidden);
        behavior.FlashUpdatedFiles = Flag(general, "HighlightUpdatedFiles", behavior.FlashUpdatedFiles);
        behavior.SpaceMovesDown = Flag(misc, "SpaceMovesDown", behavior.SpaceMovesDown);
        behavior.UseRecycleBin = Flag(root.Element("FileOperations"), "UseTrash", behavior.UseRecycleBin);
        behavior.NaturalSorting = Flag(root.Element("FilesViews")?.Element("Sorting"), "NaturalSorting", behavior.NaturalSorting);
        if ((string?)general?.Element("DateTimeFormat") is { Length: > 0 } format) behavior.DateFormat = DateFormat(format);

        XElement? typing = root.Element("Keyboard")?.Element("Typing")?.Element("Actions");
        if ((int?)typing?.Element("NoModifier") is >= 0 and <= 3 and var plain) behavior.Typing = (TypingAction)plain;
        if ((int?)typing?.Element("CtrlAlt") is >= 0 and <= 3 and var ctrlAlt) behavior.TypingCtrlAlt = (TypingAction)ctrlAlt;

        XElement? tools = root.Element("Tools");
        foreach (var (name, set) in new (string, Action<string>)[]
                 {
                     ("Viewer", v => settings.Tools.Viewer = v), ("Editor", v => settings.Tools.Editor = v), ("Differ", v => settings.Tools.Differ = v),
                 })
            if (tools?.Element(name) is { } tool && (string?)tool.Attribute("Enabled") == "True" && (string?)tool.Element("Path") is { Length: > 0 } path) set(path);
    }

    /// <summary>Delphi writes minutes as "nn" and hours as "hh".</summary>
    internal static string DateFormat(string delphi) =>
        delphi.Replace("nn", "\u0001").Replace("hh", "HH").Replace("mm", "MM").Replace("\u0001", "mm");

    [GeneratedRegex(@"^(\s*)([A-Za-z_]\w*)(\s*):", RegexOptions.Multiline)]
    private static partial Regex BareKey();

    private static int ImportColors(AppSettings settings, string path)
    {
        if (!File.Exists(path)) return 0;
        // The file is JSON with unquoted keys.
        string json = BareKey().Replace(File.ReadAllText(path), "$1\"$2\"$3:");
        using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });

        foreach (JsonElement style in document.RootElement.GetProperty("Styles").EnumerateArray())
        {
            if (style.GetProperty("Name").GetString() != "Dark" || !style.TryGetProperty("FilePanel", out JsonElement panel)) continue;
            string Read(string key, string fallback) =>
                panel.TryGetProperty(key, out JsonElement value) && Color(value.GetRawText()) is { } color ? color : fallback;
            ColorSettings colors = settings.Colors;
            colors.Foreground = Read("ForeColor", colors.Foreground);
            colors.Background = Read("BackColor", colors.Background);
            colors.Background2 = Read("BackColor2", colors.Background2);
            colors.Mark = Read("MarkColor", colors.Mark);
            colors.Cursor = Read("CursorColor", colors.Cursor);
            colors.CursorText = Read("CursorText", colors.CursorText);
            colors.InactiveCursor = Read("InactiveCursorColor", colors.InactiveCursor);
        }

        if (!document.RootElement.TryGetProperty("FileColors", out JsonElement rules)) return 0;
        var result = new List<HighlightRule>();
        foreach (JsonElement rule in rules.EnumerateArray())
        {
            string masks = rule.GetProperty("Masks").GetString() ?? "";
            JsonElement.ArrayEnumerator pair = rule.GetProperty("Colors").EnumerateArray();
            string? color = Color(pair.Last().GetRawText()); // light, dark
            if (color is null) continue;
            var imported = new HighlightRule { Name = rule.GetProperty("Name").GetString() ?? "", Color = color };
            if (masks.StartsWith('>'))
            {
                SearchQuery? template = settings.SearchTemplates.FirstOrDefault(t => t.Name == masks[1..]);
                if (template is null) continue;
                imported.NotOlderThan = template.NotOlderThan;
                imported.Unit = template.NotOlderThanUnit;
                imported.Masks = template.Masks == "*" ? "" : template.Masks;
            }
            else imported.Masks = masks;
            result.Add(imported);
        }
        if (result.Count > 0) settings.Highlights = result;
        return result.Count;
    }

    private static void ImportTemplates(AppSettings settings, XElement root)
    {
        var result = new List<SearchQuery>();
        foreach (XElement template in root.Element("SearchTemplates")?.Elements("Template") ?? [])
        {
            int unit = (int?)template.Element("NotOlderThanUnit") ?? 3; // 0 is seconds
            result.Add(new SearchQuery
            {
                Name = (string?)template.Element("Name") ?? "",
                Masks = (string?)template.Element("FilesMasks") is { Length: > 0 } masks ? masks : "*",
                ExcludeFiles = (string?)template.Element("ExcludeFiles") ?? "",
                ExcludeDirectories = (string?)template.Element("ExcludeDirectories") ?? "",
                PartialNames = Flag(template, "IsPartialNameSearch", true),
                NameIsRegex = Flag(template, "RegExp", false),
                Depth = (int?)template.Element("SearchDepth") ?? -1,
                Text = Flag(template, "IsFindText", false) ? (string?)template.Element("FindText") ?? "" : "",
                CaseSensitive = Flag(template, "CaseSensitive", false),
                NotOlderThan = Flag(template, "IsNotOlderThan", false) ? (int?)template.Element("NotOlderThan") : null,
                NotOlderThanUnit = (AgeUnit)Math.Clamp(unit - 1, 0, 5),
            });
        }
        if (result.Count > 0) settings.SearchTemplates = result;
    }

    private static int ImportToolbar(AppSettings settings, XElement root, Source source, Func<string, bool> isKnown)
    {
        XElement? row = root.Element("Toolbars")?.Element("MainToolbar")?.Element("Row");
        if (row is null) return 0;
        var items = ReadToolbar(row, source, isKnown);
        int count = items.Count(i => i.Kind != ToolbarKind.Separator);
        if (count > 0) settings.Toolbar = items;
        return count;
    }

    /// <summary>
    /// Some buttons name the folder of Double Commander itself, even one where it was installed before. They get the variable,
    /// so that they start the copy beside this program like the other buttons.
    /// </summary>
    private static string OwnPath(string path, Source source)
    {
        foreach (string directory in new[] { source.ProgramDirectory, Installed })
            if (path.StartsWith(directory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return "%COMMANDER_PATH%" + path[directory.TrimEnd('\\').Length..];
        return path;
    }

    private static List<ToolbarItem> ReadToolbar(XElement parent, Source source, Func<string, bool> isKnown)
    {
        var result = new List<ToolbarItem>();
        foreach (XElement element in parent.Elements())
        {
            string hint = (string?)element.Element("Hint") ?? (string?)element.Element("Text") ?? "";
            string icon = OwnPath((string?)element.Element("Icon") ?? "", source);
            string command = (string?)element.Element("Command") ?? "";
            string[] parameters = element.Elements("Param").Select(p => p.Value).ToArray();
            switch (element.Name.LocalName)
            {
                case "Separator":
                    if (result.Count > 0 && result[^1].Kind != ToolbarKind.Separator) result.Add(new ToolbarItem { Kind = ToolbarKind.Separator });
                    break;
                case "Program" when DroppedPrograms.Contains(Path.GetFileNameWithoutExtension(command)):
                    break;
                case "Program":
                    result.Add(new ToolbarItem
                    {
                        Kind = ToolbarKind.Program, Hint = hint, Icon = icon, Target = OwnPath(command, source),
                        Parameters = ((string?)element.Element("Params") ?? "").Trim(), StartPath = OwnPath((string?)element.Element("StartPath") ?? "", source),
                    });
                    break;
                case "Menu":
                    var children = ReadToolbar(element.Element("MenuItems") ?? new XElement("None"), source, isKnown);
                    if (children.Count > 0) result.Add(new ToolbarItem { Kind = ToolbarKind.Menu, Hint = hint, Icon = icon, Items = children });
                    break;
                case "Command" when command.Equals("cm_ExecuteScript", StringComparison.OrdinalIgnoreCase) && parameters.Length > 0:
                    // Lua scripts cannot run here; a PowerShell script of the same name takes their place.
                    result.Add(new ToolbarItem
                    {
                        Kind = ToolbarKind.Script, Hint = hint, Icon = icon,
                        Target = Path.GetFileNameWithoutExtension(parameters[0]), Parameters = string.Join(' ', parameters.Skip(1)),
                    });
                    break;
                case "Command" when !Dropped.Contains(command) && isKnown(command):
                    result.Add(new ToolbarItem
                    {
                        Kind = ToolbarKind.Command, Hint = hint, Target = command, Parameters = string.Join(' ', parameters),
                        Icon = icon.StartsWith("cm_", StringComparison.OrdinalIgnoreCase) ? "" : icon,
                    });
                    break;
            }
        }
        if (result.Count > 0 && result[^1].Kind == ToolbarKind.Separator) result.RemoveAt(result.Count - 1);
        return result;
    }

    private static int ImportHotkeys(AppSettings settings, string path, Func<string, bool> isKnown)
    {
        if (!File.Exists(path)) return 0;
        XElement? form = XDocument.Load(path).Descendants("Form").FirstOrDefault(f => (string?)f.Attribute("Name") == "Main");
        var result = new List<HotkeyBinding>();
        foreach (XElement hotkey in form?.Elements("Hotkey") ?? [])
        {
            string command = (string?)hotkey.Element("Command") ?? "";
            var shortcuts = hotkey.Elements("Shortcut").Select(s => s.Value).ToList();
            if (shortcuts.Count != 1 || Dropped.Contains(command) || !isKnown(command)) continue;
            result.Add(new HotkeyBinding { Keys = shortcuts[0], Command = command, Parameter = string.Join(' ', hotkey.Elements("Param").Select(p => p.Value)) });
        }
        if (result.Count > 0) settings.Hotkeys = result;
        return result.Count;
    }

    private static int ImportHotDirectories(AppSettings settings, XElement root)
    {
        var result = (root.Element("DirectoryHotList")?.Descendants("HotDir") ?? [])
            .Select(d => new HotDirectory { Name = (string?)d.Attribute("Name") ?? "", Path = (string?)d.Attribute("Path") ?? "" })
            .Where(d => d.Path.Length > 0).ToList();
        if (result.Count > 0) settings.HotDirectories = result;
        return result.Count;
    }
}
