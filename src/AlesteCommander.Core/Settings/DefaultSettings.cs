using AlesteCommander.Core.Search;

namespace AlesteCommander.Core.Settings;

/// <summary>Factory defaults: the key table and colors of Double Commander.</summary>
public static class DefaultSettings
{
    public static List<HighlightRule> Highlights() =>
    [
        new() { Name = "Not older than 1 hour", NotOlderThan = 1, Unit = AgeUnit.Hours, Color = "#FF9A72" },
        new() { Name = "Not older than 1 day", NotOlderThan = 1, Unit = AgeUnit.Days, Color = "#FFD7D7" },
        new() { Name = "Image", Masks = "*.jpg;*.png;*.pcx;*.tiff;*.jpeg;*.cr2;*.bmp;*.gif", Color = "#FF8CFF" },
        new() { Name = "Executables", Masks = "*.exe;*.com;*.pif;*.jsc;*.scr;*.msi", Color = "#FF8000" },
        new() { Name = "Media", Masks = "*.mpg;*.qt;*.ogm;*.mov;*.mp4;*.m4v;*.vob;*.avi;*.mpeg;*.divx;*.mp3;*.flac;*.mkv;*.m1v;*.m2v;*.mpe;*.rm;*.asf;*.wav;*.m4a;*.swf;*.wmv", Color = "#00FFFF" },
        new() { Name = "Documents", Masks = "*.doc;*.docx;*.xls;*.xlsx;*.rtf;*.vsd;*.vsdx", Color = "#B7B7FF" },
        new() { Name = "Settings", Masks = "*.ini", Color = "#B0B000" },
        new() { Name = "Text", Masks = "*.txt;*.pdf;*.me", Color = "#FFFFFF" },
        new() { Name = "Archives", Masks = "*.zip;*.7z;*.rar;*.arj;*.tar;*.bz2", Color = "#FFFF00" },
        new() { Name = "Batch files", Masks = "*.bat;*.cmd", Color = "#C0C0C0" },
        new() { Name = "Links", Masks = "*.torrent;*.url", Color = "#FF00FF" },
        new() { Name = "Databases", Masks = "*.mdb;*.accdb;*.db3", Color = "#FF8AFF" },
    ];

    public static List<SearchQuery> Templates() =>
    [
        new() { Name = "Not older than 1 hour", NotOlderThan = 1, NotOlderThanUnit = AgeUnit.Hours },
        new() { Name = "Not older than 1 day", NotOlderThan = 1, NotOlderThanUnit = AgeUnit.Days },
    ];

    public static List<ToolbarItem> Toolbar()
    {
        static ToolbarItem Command(string name) => new() { Kind = ToolbarKind.Command, Target = name };
        static ToolbarItem Separator() => new() { Kind = ToolbarKind.Separator };
        return
        [
            Command("cm_Refresh"), Command("cm_RunTerm"), Command("cm_Options"), Separator(),
            Command("cm_FlatView"), Command("cm_TreeView"), Command("cm_QuickView"), Separator(),
            Command("cm_ViewHistoryPrev"), Command("cm_ViewHistoryNext"), Separator(),
            Command("cm_MarkPlus"), Command("cm_MarkMinus"), Command("cm_MarkInvert"), Separator(),
            Command("cm_PackFiles"), Command("cm_ExtractFiles"), Separator(),
            Command("cm_Search"), Command("cm_MultiRename"), Command("cm_SetFileProperties"), Separator(),
            Command("cm_CheckSumCalc"), Command("cm_CheckSumVerify"), Separator(),
            Command("cm_SyncDirs"), Command("cm_CopyFullNamesToClip"),
        ];
    }

    public static List<HotkeyBinding> Hotkeys()
    {
        const string table = """
            F1=cm_HelpIndex
            F2=cm_RenameOnly
            Shift+F6=cm_RenameOnly
            F3=cm_View
            F4=cm_Edit
            F5=cm_Copy
            F6=cm_Rename
            F7=cm_MakeDir
            F8=cm_Delete
            Shift+F8=cm_Delete trashcan=reversesetting
            Del=cm_Delete
            Shift+Del=cm_Delete trashcan=reversesetting
            F9=cm_RunTerm
            Alt+F8=cm_ShowCmdLineHistory
            Ctrl+Down=cm_ShowCmdLineHistory
            Ctrl+B=cm_FlatView
            Ctrl+Shift+B=cm_FlatViewSel
            Ctrl+D=cm_DirHotList
            Ctrl+F=cm_QuickFilter
            Ctrl+H=cm_DirHistory
            Alt+Down=cm_DirHistory
            Ctrl+L=cm_CalculateSpace
            Ctrl+M=cm_MultiRename
            Ctrl+O=cm_ToggleFullscreenConsole
            Ctrl+P=cm_AddPathToCmdLine
            Ctrl+Q=cm_QuickView
            Ctrl+S=cm_QuickSearch
            Ctrl+R=cm_Refresh
            Ctrl+T=cm_NewTab
            Ctrl+U=cm_Exchange
            Ctrl+W=cm_CloseTab
            Ctrl+F3=cm_SortByName
            Ctrl+F4=cm_SortByExt
            Ctrl+F5=cm_SortByDate
            Ctrl+F6=cm_SortBySize
            Ctrl+Enter=cm_AddFilenameToCmdLine
            Ctrl+PgDn=cm_OpenArchive
            Ctrl+PgUp=cm_ChangeDirToParent
            Ctrl+Alt+Enter=cm_ShellExecute
            Ctrl+Shift+A=cm_ShowTabsList
            Ctrl+Shift+C=cm_CopyFullNamesToClip
            Ctrl+Shift+D=cm_ConfigDirHotList
            Ctrl+Shift+H=cm_HorizontalFilePanels
            Ctrl+Shift+X=cm_CopyNamesToClip
            Ctrl+Shift+Enter=cm_AddPathAndFilenameToCmdLine
            Ctrl+Shift+Tab=cm_PrevTab
            Ctrl+Tab=cm_NextTab
            Ctrl+Shift+F7=cm_AddNewSearch
            Ctrl+Shift+F8=cm_TreeView
            Ctrl+Up=cm_OpenDirInNewTab
            Ctrl+\=cm_ChangeDirToRoot
            Ctrl+.=cm_ShowSysFiles
            Ctrl+Shift+Home=cm_ChangeDirToHome
            Ctrl+Left=cm_TransferLeft
            Ctrl+Right=cm_TransferRight
            Ctrl+C=cm_CopyToClipboard
            Ctrl+V=cm_PasteFromClipboard
            Ctrl+X=cm_CutToClipboard
            Ctrl+Z=cm_EditComment
            Ctrl+A=cm_MarkMarkAll
            Ctrl+Num+=cm_MarkMarkAll
            Ctrl+Num-=cm_MarkUnmarkAll
            Num+=cm_MarkPlus
            Num-=cm_MarkMinus
            Num*=cm_MarkInvert
            Shift+Num+=cm_MarkCurrentExtension
            Shift+Num-=cm_UnmarkCurrentExtension
            Shift+F2=cm_FocusCmdLine
            Shift+F4=cm_EditNew
            Shift+F5=cm_CopySamePanel
            Shift+F10=cm_ContextMenu
            Shift+F12=cm_DoAnyCmCommand
            Shift+Tab=cm_FocusTreeView
            Alt+V=cm_OperationsViewer
            Alt+X=cm_Exit
            Alt+Z=cm_TargetEqualSource
            Alt+F1=cm_LeftOpenDrives
            Alt+F2=cm_RightOpenDrives
            Alt+F5=cm_PackFiles
            Alt+F7=cm_Search
            Alt+F9=cm_ExtractFiles
            Shift+Alt+F9=cm_TestArchive
            Alt+Del=cm_Wipe
            Alt+Enter=cm_FileProperties
            Shift+Alt+Enter=cm_CountDirContent
            Alt+Left=cm_ViewHistoryPrev
            Alt+Right=cm_ViewHistoryNext
            """;
        var result = new List<HotkeyBinding>();
        foreach (string line in table.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = line.IndexOf("=cm_", StringComparison.Ordinal);
            string[] command = line[(separator + 1)..].Split(' ', 2);
            result.Add(new HotkeyBinding { Keys = line[..separator], Command = command[0], Parameter = command.Length > 1 ? command[1] : "" });
        }
        for (int i = 1; i <= 9; i++)
        {
            result.Add(new HotkeyBinding { Keys = $"Alt+{i}", Command = "cm_ActivateTabByIndex", Parameter = $"index={i}" });
            result.Add(new HotkeyBinding { Keys = $"Ctrl+{i}", Command = "cm_OpenDriveByIndex", Parameter = $"index={i}" });
        }
        result.Add(new HotkeyBinding { Keys = "Alt+0", Command = "cm_ActivateTabByIndex", Parameter = "index=-1" });
        return result;
    }
}
