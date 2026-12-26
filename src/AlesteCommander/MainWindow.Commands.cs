using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using AlesteCommander.Commands;
using AlesteCommander.Core.Archives;
using AlesteCommander.Core.Devices;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Rename;
using AlesteCommander.Core.Scripting;
using AlesteCommander.Core.Settings;
using AlesteCommander.Dialogs;
using AlesteCommander.Native;
using AlesteCommander.Panels;

namespace AlesteCommander;

// All commands. Names follow Double Commander so that its keys, toolbars and habits carry over.
public partial class MainWindow : IScriptBridge
{
    private const string Blue = "#6CB8F6", Green = "#7BD88F", Yellow = "#FFD166", Orange = "#F4A259", Red = "#FF7B72", Violet = "#C792EA", Grey = "#C8CDD3";

    private nint Handle => new WindowInteropHelper(this).Handle;

    private static int IndexParameter(string parameter) =>
        int.TryParse(parameter.Replace("index=", "", StringComparison.OrdinalIgnoreCase).Trim(), out int index) ? index : 0;

    private void RegisterCommands()
    {
        void Add(string name, string title, string category, Action<string> run, int glyph = 0, string tint = Grey) => Commands.Add(name, title, category, run, glyph, tint);
        void AddAsync(string name, string title, string category, Func<string, Task> run, int glyph = 0, string tint = Grey) => Commands.Add(name, title, category, run, glyph, tint);

        // Files
        AddAsync("cm_View", "View", "Files", _ => ViewAsync(), 0xE890, Blue);
        AddAsync("cm_Edit", "Edit", "Files", _ => EditAsync(), 0xE70F, Yellow);
        AddAsync("cm_EditNew", "Edit new file", "Files", _ => EditNewAsync(), 0xE7C3, Yellow);
        AddAsync("cm_Copy", "Copy", "Files", _ => CopyOrMoveAsync(false), 0xE8C8, Blue);
        AddAsync("cm_CopySamePanel", "Copy in the same directory", "Files", _ => CopySamePanelAsync(), 0xF413, Blue);
        AddAsync("cm_Rename", "Move or rename", "Files", _ => CopyOrMoveAsync(true), 0xE8DE, Blue);
        Add("cm_RenameOnly", "Rename in place", "Files", _ => Active.BeginRename(), 0xE8AC, Blue);
        AddAsync("cm_MakeDir", "Create directory", "Files", _ => MakeDirectoryAsync(), 0xE8F4, Yellow);
        AddAsync("cm_Delete", "Delete", "Files", p => DeleteAsync(ModeOfDeletion(p.Contains("reverse", StringComparison.OrdinalIgnoreCase))), 0xE74D, Red);
        AddAsync("cm_Wipe", "Wipe (overwrite and delete)", "Files", _ => DeleteAsync(DeleteMode.Wipe), 0xE75C, Red);
        AddAsync("cm_PackFiles", "Pack files", "Files", _ => PackAsync(), 0xE7B8, Orange);
        AddAsync("cm_ExtractFiles", "Extract files", "Files", _ => ExtractAsync(), 0xE8B7, Orange);
        AddAsync("cm_TestArchive", "Test archive", "Files", _ => TestArchiveAsync(), 0xE9D5, Orange);
        AddAsync("cm_CheckSumCalc", "Calculate checksums and save them", "Files", _ => CalculateChecksumsAsync(), 0xE928, Orange);
        AddAsync("cm_CheckSumVerify", "Check files against their checksums", "Files", _ => CheckChecksumsAsync(), 0xE9D5, Green);
        Add("cm_FileProperties", "Properties", "Files", _ => { if (Active.SelectedOrCurrent() is [var first, ..] && first.InnerPath is null) Shell.ShowProperties(Handle, first.FullPath); }, 0xE946);
        Add("cm_EditComment", "Edit comment", "Files", _ => EditComment(), 0xE90A);
        AddAsync("cm_SetFileProperties", "Change attributes", "Files", _ => ChangeAttributesAsync(), 0xE8EC);
        AddAsync("cm_UnzipEach", "Unzip marked files, each into its own directory, and delete them", "Files", _ => UnzipEachAsync(), 0xE8B7, Yellow);
        AddAsync("cm_RenameSets", "Rename picture sets below this directory: title, date, [site]", "Files", _ => RenameSetsAsync(), 0xE8B9, Violet);
        AddAsync("cm_PadNumbers", "Add leading zeros to the numbers of marked images", "Files", _ => PadNumbersAsync(), 0xE8EF, Violet);
        AddAsync("cm_DownloadedSet", "Move a downloaded set into a directory named after its page", "Files", _ => FileDownloadedSetAsync(), 0xE896, Violet);
        Add("cm_MultiRename", "Multi-rename tool", "Files", _ => MultiRename(), 0xE8AC, Green);
        Add("cm_ShellExecute", "Open with the default program", "Files", _ => { if (Active.Current is { IsParent: false, InnerPath: null } item) Shell.Open(item.FullPath); }, 0xE8A7);
        Add("cm_RunAsAdmin", "Open as administrator", "Files", _ => { if (Active.Current is { IsParent: false, InnerPath: null } item) Shell.Open(item.FullPath, elevated: true); }, 0xE7EF);
        Add("cm_ContextMenu", "Explorer context menu", "Files", _ => ShowContextMenu(false, Active.List.PointToScreen(Active.List.NameBounds(Active.List.Cursor).BottomLeft)), 0xE712);
        Add("cm_CompareContents", "Compare by contents", "Files", _ => CompareContents(), 0xE8F1, Violet);
        Add("cm_CopyToClipboard", "Copy files to the clipboard", "Files", _ => PutOnClipboard(false), 0xE8C8);
        Add("cm_CutToClipboard", "Cut files to the clipboard", "Files", _ => PutOnClipboard(true), 0xE8C6);
        AddAsync("cm_PasteFromClipboard", "Paste files", "Files", _ => PasteAsync(), 0xE77F);

        // Marks
        AddAsync("cm_MarkPlus", "Mark by mask", "Marks", p => MarkByMaskAsync(true, p), 0xE710, Yellow);
        AddAsync("cm_MarkMinus", "Unmark by mask", "Marks", p => MarkByMaskAsync(false, p), 0xE738, Yellow);
        Add("cm_MarkInvert", "Invert marks", "Marks", _ => Active.InvertMarks(), 0xE8AB, Yellow);
        Add("cm_MarkMarkAll", "Mark all", "Marks", _ => Active.Mark(_ => true, true, includeDirectories: true), 0xE8B3, Yellow);
        Add("cm_MarkUnmarkAll", "Unmark all", "Marks", _ => Active.Mark(_ => true, false, includeDirectories: true), 0xE8E6, Yellow);
        Add("cm_MarkCurrentExtension", "Mark same extension", "Marks", _ => MarkExtension(true));
        Add("cm_UnmarkCurrentExtension", "Unmark same extension", "Marks", _ => MarkExtension(false));
        Add("cm_CompareDirectories", "Mark newer and missing files", "Marks", _ => CompareDirectories(), 0xE895, Yellow);
        Add("cm_CompareNames", "Mark files in the other panel that match the marked ones", "Marks", _ => CompareNames(), 0xE9D5, Yellow);
        Add("cm_LoadSelectionFromFile", "Mark names from a list file", "Marks", p => LoadMarks(File.ReadAllLines(p)));
        Add("cm_LoadSelectionFromClip", "Mark names from the clipboard", "Marks", _ => LoadMarks(Clipboard.GetText().Split('\n')));
        AddAsync("cm_CalculateSpace", "Calculate occupied space", "Marks", _ => CalculateSpaceAsync(), 0xE8EF, Green);
        AddAsync("cm_CountDirContent", "Show sizes of all directories", "Marks", _ => Active.MeasureAsync(Active.Tab.View.ToList()), 0xE8EF, Green);

        // Navigation
        AddAsync("cm_ChangeDir", "Change directory", "Navigation", async p =>
        {
            string? path = p.Length > 0 ? p : InputDialog.Show(this, "Change directory", "Directory:", Active.Tab.Path, Session.DirectoryHistory);
            if (!string.IsNullOrWhiteSpace(path)) await Active.NavigateAsync(PathUtil.FromInput(path, Active.Tab.Path));
        }, 0xE8DA, Yellow);
        AddAsync("cm_ChangeDirToParent", "Parent directory", "Navigation", _ => Active.Tab.Listing?.Items.Find(i => i.IsParent) is { } parent ? Active.NavigateAsync(parent.FullPath)
            : PathUtil.Parent(Active.Tab.Path) is { } up ? Active.NavigateAsync(up) : Task.CompletedTask, 0xE74A, Green);
        AddAsync("cm_ChangeDirToRoot", "Root directory", "Navigation", _ => Active.NavigateAsync(Path.GetPathRoot(Active.Tab.Path) ?? "c:\\"));
        AddAsync("cm_ChangeDirToHome", "Home directory", "Navigation", _ => Active.NavigateAsync(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), 0xE80F, Green);
        AddAsync("cm_ViewHistoryPrev", "Back", "Navigation", _ => Active.GoBackAsync(false), 0xE72B, Green);
        AddAsync("cm_ViewHistoryNext", "Forward", "Navigation", _ => Active.GoBackAsync(true), 0xE72A, Green);
        AddAsync("cm_DirHistory", "Directory history", "Navigation", _ => PickDirectoryAsync("Directory history", Session.DirectoryHistory.Select(p => new PickerItem(p, Value: p)).ToList()), 0xE81C);
        AddAsync("cm_DirHotList", "Favorite directories", "Navigation", _ => PickHotDirectoryAsync(), 0xE734, Yellow);
        Add("cm_ConfigDirHotList", "Configure favorite directories", "Navigation", _ => OpenSettings("Favorites"));
        Add("cm_LeftOpenDrives", "Drives for the left panel", "Navigation", _ => PickDrive(Left_), 0xEDA2);
        Add("cm_RightOpenDrives", "Drives for the right panel", "Navigation", _ => PickDrive(Right_), 0xEDA2);
        Add("cm_OpenDriveByIndex", "Open drive by number", "Navigation", p =>
        {
            DriveInfo[] drives = Drives.All();
            if (IndexParameter(p) is > 0 and var i && i <= drives.Length) Active.OpenDrive(drives[i - 1].Name);
        });
        Add("cm_EditPath", "Edit path", "Navigation", _ => Active.EditPath(Active.Tab.Path));
        AddAsync("cm_OpenArchive", "Open archive or directory", "Navigation", _ => Active.Current is { } item ? Active.NavigateAsync(item.FullPath) : Task.CompletedTask);
        AddAsync("cm_Exchange", "Swap panels", "Navigation", _ => ExchangeAsync(), 0xE8AB, Green);
        AddAsync("cm_TargetEqualSource", "Same directory in the other panel", "Navigation", _ => Inactive.NavigateAsync(Active.Tab.Path));
        AddAsync("cm_TransferLeft", "Open the directory under the cursor in the left panel", "Navigation", _ => ShowInAsync(Left_));
        AddAsync("cm_TransferRight", "Open the directory under the cursor in the right panel", "Navigation", _ => ShowInAsync(Right_));
        Add("cm_FocusSwap", "Switch to the other panel", "Navigation", _ => SwitchPanel());

        // Tabs
        Add("cm_NewTab", "New tab", "Tabs", _ => Active.NewTab(Active.Tab.Path), 0xE710);
        Add("cm_OpenDirInNewTab", "Open directory in a new tab", "Tabs", _ => Active.NewTab(Active.Current is { IsDirectory: true } item ? item.FullPath : Active.Tab.Path));
        Add("cm_CloseTab", "Close tab", "Tabs", _ => Active.CloseTab(Active.Tab));
        Add("cm_CloseAllTabs", "Close the other tabs", "Tabs", _ => Active.CloseOtherTabs(Active.Tab));
        Add("cm_NextTab", "Next tab", "Tabs", _ => Active.StepTab(1));
        Add("cm_PrevTab", "Previous tab", "Tabs", _ => Active.StepTab(-1));
        Add("cm_ActivateTabByIndex", "Activate tab by number", "Tabs", p =>
        {
            int i = IndexParameter(p);
            if (i == -1) i = Active.Tabs.Count;
            if (i > 0 && i <= Active.Tabs.Count) Active.SwitchTo(Active.Tabs[i - 1]);
        });
        Add("cm_ShowTabsList", "List of tabs", "Tabs", _ =>
        {
            if (PickerDialog.Pick(this, "Tabs", Active.Tabs.Select(t => new PickerItem(t.Title, t.Path, Value: t)).ToList(), selected: Active.Tabs.IndexOf(Active.Tab))?.Value is PanelTab tab) Active.SwitchTo(tab);
        });

        // View
        AddAsync("cm_Refresh", "Refresh", "View", _ => { RefreshDrives(); Active.UpdateSpace(); return Active.RefreshAsync(); }, 0xE72C, Green);
        AddAsync("cm_FlatView", "Flat view (with subdirectories)", "View", _ => Active.Tab.IsFlat ? Active.NavigateAsync(Active.Tab.Path) : Active.IsArchive ? Task.CompletedTask : Active.ShowFlatAsync(null), 0xE8FD, Violet);
        AddAsync("cm_FlatViewSel", "Flat view of the marked directories", "View", _ => Active.IsArchive ? Task.CompletedTask : Active.ShowFlatAsync(Active.SelectedOrCurrent().Where(i => i.IsDirectory).Select(i => i.FullPath).ToList()));
        Add("cm_QuickView", "Quick view", "View", _ => ToggleQuickView(), 0xE8FF, Blue);
        Add("cm_TreeView", "Directory tree", "View", _ => Active.ToggleTree(), 0xEC50, Yellow);
        Add("cm_FocusTreeView", "Focus the directory tree", "View", _ => Active.FocusTree());
        Add("cm_QuickSearch", "Quick search", "View", _ => Active.OpenSearch(false, ""), 0xE721);
        Add("cm_QuickFilter", "Quick filter", "View", _ => Active.OpenSearch(true, ""), 0xE71C);
        Add("cm_ShowSysFiles", "Show hidden and system files", "View", _ =>
        {
            Settings.Behavior.ShowHidden = !Settings.Behavior.ShowHidden;
            Left_.Rebuild();
            Right_.Rebuild();
            SaveSettings();
        }, 0xE7B3);
        Add("cm_HorizontalFilePanels", "Panels above each other", "View", _ => { Settings.HorizontalPanels = !Settings.HorizontalPanels; BuildPanels(); SaveSettings(); Active.FocusList(); }, 0xE7A8);
        Add("cm_SortByName", "Sort by name", "View", _ => Active.SortBy(SortField.Name));
        Add("cm_SortByExt", "Sort by extension", "View", _ => Active.SortBy(SortField.Extension));
        Add("cm_SortBySize", "Sort by size", "View", _ => Active.SortBy(SortField.Size));
        Add("cm_SortByDate", "Sort by date", "View", _ => Active.SortBy(SortField.Date));
        Add("cm_ToggleFullscreenConsole", "Show command output", "View", _ => ToggleConsole(ConsoleRow.Height.Value == 0, full: true), 0xE756);

        // Tools
        Add("cm_Search", "Find files", "Tools", _ => OpenSearch(), 0xE721, Blue);
        Add("cm_AddNewSearch", "Another search window", "Tools", _ => OpenSearch(), 0xE721, Blue);
        Add("cm_SyncDirs", "Synchronize directories", "Tools", _ =>
        {
            if (Left_.Tab.Listing?.Kind != LocationKind.Disk || Right_.Tab.Listing?.Kind != LocationKind.Disk) { ShowError("Both panels must show a directory."); return; }
            new SyncWindow(this, Left_.Tab.Path, Right_.Tab.Path).Show();
        }, 0xE895, Green);
        Add("cm_RunTerm", "Open terminal", "Tools", _ => OpenTerminal(Active.DirectoryOrHome), 0xE756);
        Add("cm_Options", "Settings", "Tools", p => OpenSettings(p), 0xE713, Grey);
        Add("cm_DoAnyCmCommand", "All commands", "Tools", _ => ShowPalette(), 0xE8FD);
        AddAsync("cm_PairPhone", "Pair a phone in the Wi-Fi (Aleste Link)", "Tools", _ => PairPhoneAsync(), 0xE8EA, Blue);
        Add("cm_About", "About Aleste Commander: version and changes", "Tools", _ => ShowAbout(), 0xE946, Blue);
        Add("cm_HelpIndex", "Keyboard help", "Tools", _ => new HelpWindow(this).Show(), 0xE897, Blue);
        Add("cm_OperationsViewer", "Pause or continue all operations", "Tools", _ => Operations.TogglePauseAll(), 0xE769);
        Add("cm_RestartAsAdmin", "Restart as administrator", "Tools", _ => RestartAsAdministrator(), 0xE7EF, Yellow);
        Add("cm_Exit", "Exit", "Tools", _ => Close(), 0xE7E8, Red);

        // Command line
        Add("cm_FocusCmdLine", "Go to the command line", "Command line", _ => CommandLine.Focus());
        Add("cm_ShowCmdLineHistory", "Command history", "Command line", _ =>
        {
            if (Session.CommandHistory.Count == 0) { ShowError("No command has been typed into the command line yet."); return; }
            if (PickerDialog.Pick(this, "Command history", Session.CommandHistory.Select(c => new PickerItem(c, Value: c)).ToList())?.Value is not string text) return;
            CommandLine.Focus();
            (CommandLine.Text, CommandLine.CaretIndex) = (text, text.Length);
        });
        Add("cm_AddPathToCmdLine", "Insert path", "Command line", _ => InsertIntoCommandLine(Active.Tab.Path));
        Add("cm_AddFilenameToCmdLine", "Insert file name", "Command line", _ => { foreach (FileItem item in Active.SelectedOrCurrent()) InsertIntoCommandLine(item.Name); });
        Add("cm_AddPathAndFilenameToCmdLine", "Insert path and file name", "Command line", _ => { foreach (FileItem item in Active.SelectedOrCurrent()) InsertIntoCommandLine(item.FullPath); });
        Add("cm_CopyNamesToClip", "Copy file names as text", "Command line", _ => PutNames(withPath: false), 0xE8C8);
        Add("cm_CopyFullNamesToClip", "Copy names with path as text", "Command line", _ => PutNames(withPath: true), 0xE71B, Blue);

        RegisterScripts();
    }

    // ---------------------------------------------------------------- files

    private async Task<List<string>> LocalFilesAsync(IEnumerable<FileItem> items)
    {
        var files = items.Where(i => !i.IsDirectory).ToList();
        if (files.Count == 0) return [];
        return files[0].InnerPath is null ? files.Select(f => f.FullPath).ToList() : await ExtractTemporaryAsync(files);
    }

    private async Task ViewAsync()
    {
        if (Active.Current is not { IsParent: false } current) return;
        if (current.Program is not null) { ShowProgram(); return; }
        if (current.IsDirectory) { await Active.MeasureAsync([current]); return; }
        bool external = Settings.Tools.Viewer.Length > 0;
        if (current.InnerPath is not null)
        {
            if (await LocalFilesAsync([current]) is not { Count: > 0 } extracted) return;
            if (external) RunProgram(Settings.Tools.Viewer, Settings.Tools.ViewerParameters, "", Expander(extracted[0]));
            else new ViewerWindow(this, extracted, 0).Show();
            return;
        }
        if (external) { RunProgram(Settings.Tools.Viewer, Settings.Tools.ViewerParameters, "", Active.HasFiles ? null : Expander(current.FullPath)); return; }
        var marked = Active.MarkedEntries().Where(i => !i.IsDirectory).ToList();
        var files = marked.Count > 1 ? marked : Active.Tab.View.Where(i => !i.IsDirectory).ToList();
        new ViewerWindow(this, files.Select(f => f.FullPath).ToList(), Math.Max(0, files.IndexOf(current)))
        {
            NameOf = Active.HasFiles ? PathUtil.FileName : path => PathUtil.FileName(files.Find(f => f.FullPath == path)?.Name ?? path),
            Delete = Active.HasFiles ? (window, path, isReversed) => DeleteAsync(window, new UiPrompts(window), [path], ModeOfDeletion(isReversed)) : null,
        }.Show();
    }

    private void CompareNames()
    {
        var sources = Active.SelectedOrCurrent();
        if (sources.Count == 0) { ShowError("Mark some files first."); return; }
        var window = new CompareNamesWindow(this, sources, Inactive.Tab.View.Where(i => !i.IsParent).ToList());
        window.ShowDialog();
        if (window.Result is not { } found) return;
        SwitchPanel();
        // By path: the panel may have been read again in the meantime.
        foreach (FileItem item in Active.Tab.View) item.IsSelected = found.Contains(item.FullPath) && !item.IsParent;
        Active.MarksChanged();
    }

    private Task EditAsync()
    {
        if (Active.Current is not { IsParent: false, IsDirectory: false } item) return Task.CompletedTask;
        if (item.InnerPath is not null) { ShowError("Files inside archives cannot be edited. Extract them first."); return Task.CompletedTask; }
        return EditFileAsync(item.FullPath);
    }

    public Task EditFileAsync(string path)
    {
        if (Settings.Tools.Editor.Length == 0) return EditorWindow.OpenAsync(this, path);
        ParameterExpander expander = Expander(path);
        Shell.Open(expander.ExpandPath(Settings.Tools.Editor), expander.Expand(Settings.Tools.EditorParameters));
        return Task.CompletedTask;
    }

    private Task EditNewAsync()
    {
        if (Active.Tab.Listing?.Kind != LocationKind.Disk) return Task.CompletedTask;
        string? name = InputDialog.Show(this, "Edit new file", "File name:", Active.Current is { IsParent: false, IsDirectory: false } item ? item.Name : "new.txt");
        return string.IsNullOrWhiteSpace(name) ? Task.CompletedTask : EditFileAsync(PathUtil.FromInput(PathUtil.WithoutLooseEnds(name), Active.Tab.Path));
    }

    private async Task CopyOrMoveAsync(bool move)
    {
        var items = Active.SelectedOrCurrent();
        if (items.Count == 0) return;
        if (Active.IsArchive)
        {
            if (move) { ShowError("Moving out of archives is not supported. Copy the files, then delete them."); return; }
            await ExtractSelectionAsync(items);
            return;
        }
        if (Active.Tab.Listing?.Kind == LocationKind.Server) return;
        if (Places.IsPlace(Inactive.Tab.Path)) { ShowError($"Files cannot be put into the other panel: {Inactive.Tab.Shown}"); return; }
        await TransferAsync(items.Select(i => i.FullPath).ToList(), Inactive.Tab.Path, move, Settings.Behavior.ConfirmCopyMove);
    }

    private Task CopySamePanelAsync()
    {
        if (Active.Current is not { IsParent: false, InnerPath: null } item) return Task.CompletedTask;
        return TransferAsync([item.FullPath], Active.Tab.Path, false, true, suggestion: PathUtil.UniqueName(item.FullPath));
    }

    private async Task ExtractSelectionAsync(List<FileItem> items)
    {
        Listing listing = Active.Tab.Listing!;
        if (ExtractDialog.Show(this, Describe(items.Select(i => i.FullPath).ToList()), Inactive.Tab.Listing?.Kind is not (LocationKind.Disk or LocationKind.Results) ? Path.GetDirectoryName(listing.ArchiveFile!)! : Inactive.Tab.Path) is not { } answer) return;
        if (DeviceFiles.IsPath(answer.Target)) { ShowError("Archives cannot be extracted to a phone or camera. Extract them to a drive first."); return; }
        Active.Unmark(items.Select(i => i.FullPath));
        await Operations.Start(new ExtractOperation(listing.ArchiveFile!, items.Select(i => i.InnerPath!).ToList(), listing.InnerPath, PathUtil.FromInput(answer.Target, Path.GetDirectoryName(listing.ArchiveFile!)!)) { Prompts = _prompts, OverwriteAll = answer.Overwrite });
    }

    private async Task MakeDirectoryAsync()
    {
        bool onDevice = Active.Tab.Listing?.Kind == LocationKind.Device;
        if (onDevice ? DeviceFiles.IsDevice(Active.Tab.Path) || Active.Tab.Listing!.IsFound : Active.Tab.Listing?.Kind != LocationKind.Disk) { ShowError("Directories cannot be created here."); return; }
        string? names = InputDialog.Show(this, "Create directory", "Name (a\\b creates both, | separates several):", Active.Current is { IsParent: false } item ? item.BaseName : "");
        if (string.IsNullOrWhiteSpace(names)) return;
        FilePanel panel = Active;
        string directory = panel.Tab.Path, first = "";
        await Task.Run(() =>
        {
            if (onDevice)
            {
                var all = names.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(n => PathUtil.WithoutLooseEnds(n).Trim('\\')).Where(n => n.Length > 0).ToList();
                DeviceFiles.MakeDirectories(directory, all);
                first = all.Count > 0 ? all[0].Split('\\')[0] : "";
                return;
            }
            foreach (string name in names.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(PathUtil.WithoutLooseEnds))
            {
                string path = PathUtil.Full(name, directory);
                if (PathUtil.IsMisread(name)) throw new IOException($"\"{name}\" is not a valid name.");
                if (NativeFind.Get(path) is not null) throw new IOException($"\"{name}\" already exists.");
                try { Directory.CreateDirectory(PathUtil.Extended(path)); }
                catch (IOException e) { throw new IOException(LongNames.Explain(e, name), e); }
                if (first.Length == 0) first = name.Split('\\', '/')[0];
            }
        });
        await panel.RefreshAsync(first);
    }

    /// <param name="isReversed">With Shift: the other way than in the settings.</param>
    private DeleteMode ModeOfDeletion(bool isReversed) => isReversed != Settings.Behavior.UseRecycleBin ? DeleteMode.RecycleBin : DeleteMode.Permanent;

    private async Task DeleteAsync(DeleteMode mode)
    {
        if (!Active.HasFiles) { await (Active.Tab.Listing!.Kind == LocationKind.Bin ? DeleteFromBinAsync() : UninstallAsync()); return; }
        var items = Active.SelectedOrCurrent();
        if (items.Count == 0 || Active.Tab.Listing?.Kind == LocationKind.Server) return;
        if (Active.IsArchive)
        {
            if (!Active.IsWritableArchive) { ShowError("Files can only be deleted from zip archives."); return; }
            if (!MessageDialog.Confirm(this, "Delete", $"Delete {Describe(items.Select(i => i.FullPath).ToList())} from the archive? This cannot be undone.", "Delete")) return;
            await Operations.Start(new ZipDeleteOperation(Active.Tab.Listing!.ArchiveFile!, items.Select(i => i.InnerPath!).ToList()) { Prompts = _prompts });
            return;
        }
        if (Active.Tab.Listing?.Kind == LocationKind.Device)
        {
            var doomed = items.Select(i => i.FullPath).ToList();
            string names = items.Count == 1 ? "" : "\n\n" + string.Join("\n", items.Take(8).Select(i => i.IsDirectory ? $"[{i.Name}]" : i.Name)) + (items.Count > 8 ? $"\n… and {items.Count - 8} more" : "");
            if (doomed.Exists(p => DeviceFiles.IsDevice(PathUtil.Parent(p)!))) { ShowError("A whole storage of a device cannot be deleted. Open it first."); return; }
            if (!MessageDialog.Confirm(this, "Delete", $"Delete {Describe(doomed)} from the device for good? It has no recycle bin, so this cannot be undone.{names}", "Delete")) return;
            await Operations.Start(new DeviceDeleteOperation(doomed) { Prompts = _prompts });
            return;
        }
        string list = string.Join("\n", items.Take(8).Select(i => (i.IsDirectory ? "[" + i.Name + "]" : i.Name))) + (items.Count > 8 ? $"\n… and {items.Count - 8} more" : "");
        await DeleteAsync(this, _prompts, items.Select(i => i.FullPath).ToList(), mode, list);
    }

    /// <summary>Deletes real files after asking. True when all of them are gone.</summary>
    /// <param name="list">Names them in the question, when there are several.</param>
    private async Task<bool> DeleteAsync(Window owner, IOperationPrompts prompts, IReadOnlyList<string> paths, DeleteMode mode, string list = "")
    {
        bool noBin = mode == DeleteMode.RecycleBin && !paths.All(DeleteOperation.HasRecycleBin);
        if (noBin) mode = DeleteMode.Permanent;
        if (Settings.Behavior.ConfirmDelete || mode != DeleteMode.RecycleBin)
        {
            string question = mode switch
            {
                DeleteMode.RecycleBin => $"Move {Describe(paths)} to the recycle bin?",
                DeleteMode.Wipe => $"Overwrite and delete {Describe(paths)}? Nothing can bring the data back.",
                _ => (noBin ? "This cannot go to the recycle bin. " : "") + $"Permanently delete {Describe(paths)}?",
            };
            if (!MessageDialog.Confirm(owner, "Delete", paths.Count == 1 ? question : $"{question}\n\n{list}", mode == DeleteMode.Wipe ? "Wipe" : "Delete")) return false;
        }
        var operation = new DeleteOperation(paths, mode) { Prompts = prompts };
        await Operations.Start(operation);
        return operation is { State: OperationState.Completed, Skipped: 0 };
    }

    private async Task PackAsync()
    {
        var items = Active.SelectedOrCurrent();
        if (items.Count == 0 || Active.IsArchive) return;
        var paths = items.Select(i => i.FullPath).ToList();
        // The dot in the name of a directory does not begin an extension.
        string name = items.Count > 1 ? NameOfPlace(Active) : items[0].IsDirectory ? PathUtil.FileName(items[0].FullPath) : Path.GetFileNameWithoutExtension(items[0].FullPath);
        string directory = Inactive.Tab.Listing?.Kind == LocationKind.Disk ? Inactive.Tab.Path : Active.Tab.Path;
        if (PackDialog.Show(this, Describe(paths), Path.Combine(directory, name)) is not { } answer) return;
        string archive = await Task.Run(() => PathUtil.ForNewFile(answer.Archive, directory));
        if (File.Exists(PathUtil.Extended(archive)))
        {
            if (answer.Format != "zip") { ShowError("The archive exists already: " + archive); return; }
            if (!MessageDialog.Confirm(this, "Pack files", $"\"{PathUtil.FileName(archive)}\" exists. Add the files to it?", "Add")) return;
        }
        await Operations.Start(new PackOperation(paths, archive, answer.Format, answer.Level, "", answer.DeleteSources) { Prompts = _prompts });
    }

    /// <summary>For a file that is made of several items: the name of the directory, or the letter of the drive. The title of a share is its whole path.</summary>
    private static string NameOfPlace(FilePanel panel) => PathUtil.FileName(panel.Tab.Title).TrimEnd(':');

    private async Task ExtractAsync()
    {
        if (Active.IsArchive) { await ExtractSelectionAsync(Active.SelectedOrCurrent()); return; }
        var archives = Active.SelectedOrCurrent().Where(i => !i.IsDirectory && ArchivePath.IsArchive(i.FullPath)).ToList();
        if (archives.Count == 0) { ShowError("Select one or more archives."); return; }
        string directory = Inactive.Tab.Listing?.Kind == LocationKind.Disk ? Inactive.Tab.Path : Active.Tab.Path;
        if (ExtractDialog.Show(this, Describe(archives.Select(a => a.FullPath).ToList()), directory) is not { } answer) return;
        string target = PathUtil.FromInput(answer.Target, Active.Tab.Path);
        if (DeviceFiles.IsPath(target)) { ShowError("Archives cannot be extracted to a phone or camera. Extract them to a drive first."); return; }
        await Task.WhenAll(archives.Select(a => Operations.Start(new ExtractOperation(a.FullPath, null, "",
            answer.SeparateDirectories ? Path.Combine(target, Path.GetFileNameWithoutExtension(a.Name)) : target) { Prompts = _prompts, OverwriteAll = answer.Overwrite }, queued: archives.Count > 1)));
    }

    private async Task UnzipEachAsync()
    {
        var archives = Active.SelectedOrCurrent().Where(i => i is { IsDirectory: false, InnerPath: null } && i.Extension.Equals("zip", StringComparison.OrdinalIgnoreCase)).Select(i => i.FullPath).ToList();
        if (archives.Count == 0) { ShowError("Mark one or more zip files."); return; }
        await Task.WhenAll(archives.Select(a => Operations.Start(new ExtractOperation(a, null, "", a[..^4]) { Prompts = _prompts, OverwriteAll = true, DeleteArchive = true }, queued: archives.Count > 1)));
    }

    private async Task RenameSetsAsync()
    {
        var parents = Active.SelectedOrCurrent().Where(i => i is { IsDirectory: true, InnerPath: null }).Select(i => i.FullPath).ToList();
        if (parents.Count == 0) { ShowError("Put the cursor on the directory that contains the picture sets."); return; }
        var operation = new PictureSetOperation(parents) { Prompts = _prompts };
        await Operations.Start(operation);
        if (operation.Problems.Count > 0)
            ShowError($"{operation.Renamed} directories renamed. These need a look:\n\n" + string.Join("\n", operation.Problems.Take(20)) + (operation.Problems.Count > 20 ? $"\n… and {operation.Problems.Count - 20} more" : ""));
    }

    private async Task FileDownloadedSetAsync()
    {
        var files = Active.SelectedOrCurrent().Where(i => i is { IsDirectory: false, InnerPath: null }).Select(i => i.FullPath).ToList();
        if (DownloadedSetDialog.Show(this, files, Settings.Tools) is not { } set) return;
        SaveSettings();
        if (set.Files.Count > 0) { await Operations.Start(new TransferOperation(set.Files, move: true) { Prompts = _prompts, Verify = Settings.Behavior.VerifyCopies }, queued: true); return; }
        await Task.Run(() =>
        {
            if (NativeFind.Get(set.Directory) is not null) throw new IOException($"\"{set.Directory}\" already exists.");
            Directory.CreateDirectory(PathUtil.Extended(set.Directory));
        });
        await Task.WhenAll(Left_.RefreshAsync(), Right_.RefreshAsync());
    }

    private async Task PadNumbersAsync()
    {
        var images = Active.SelectedOrCurrent().Where(i => i.InnerPath is null && PictureSets.IsImage(i)).ToList();
        var rows = PictureSets.PadNumbers(images, inBrackets: true);
        if (images.Count < 2) ShowError("Mark the JPEG images of a set first.");
        else if (rows.Count == 0) ShowError("Nothing to do: the numbers already have the same length, or the texts before them do not.");
        else if (rows.FirstOrDefault(r => r.Error is not null) is { } bad) ShowError($"Nothing was renamed. {bad.Item.Name} → {bad.NewName}: {bad.Error}");
        else
        {
            var (done, errors) = await Task.Run(() => RenameEngine.Execute(rows));
            await RefreshPanelsAsync(done);
            if (errors.Count > 0) ShowError(string.Join("\n", errors.Take(20)));
        }
    }

    private async Task TestArchiveAsync()
    {
        var results = new List<string>();
        foreach (FileItem item in Active.SelectedOrCurrent().Where(i => !i.IsDirectory && i.InnerPath is null && ArchivePath.IsArchive(i.Name)))
        {
            var operation = new ExtractOperation(item.FullPath, null, "", null) { Prompts = _prompts };
            await Operations.Start(operation);
            if (operation.State == OperationState.Completed) results.Add($"{item.Name}: {(operation.Skipped == 0 ? "no errors" : $"{operation.Skipped} damaged")}, {operation.FilesDone} entries");
            else if (operation.State == OperationState.Cancelled) results.Add($"{item.Name}: cancelled");
        }
        if (results.Count > 0) MessageDialog.Show(this, "Test archive", string.Join("\n", results), ["OK"]);
    }

    private async Task CalculateChecksumsAsync()
    {
        var items = Active.SelectedOrCurrent().Where(i => !i.IsParent).ToList();
        if (items.Count == 0) return;
        if (items.Exists(i => i.InnerPath is not null)) { ShowError("Checksums can only be calculated of files on a drive, not inside an archive."); return; }
        FilePanel panel = Active;
        // No file can be put between the shares of a computer.
        string directory = panel.Tab.Listing?.Kind != LocationKind.Server ? panel.Tab.Path
            : Inactive.Tab.Listing?.Kind == LocationKind.Disk ? Inactive.Tab.Path : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string name = items.Count > 1 ? NameOfPlace(panel) : PathUtil.FileName(items[0].FullPath);
        var paths = items.Select(i => i.FullPath).ToList();
        if (ChecksumDialog.Show(this, Describe(paths), PathUtil.Combine(directory, name), Session.Checksum) is not { } answer) return;
        Session.Checksum = answer.Kind;
        string? list = null;
        FileItem? old = null;
        if (answer.List is { } typed)
            await Task.Run(() =>
            {
                list = PathUtil.ForNewFile(typed, directory);
                old = NativeFind.Get(list);
                if (old is not { IsDirectory: true } && !PathUtil.IsRoot(list)) old = NativeFind.Get(list = Checksums.WithExtension(list, answer.Kind));
            });
        if (old is not null)
        {
            if (old.IsDirectory) { ShowError($"\"{list}\" is a directory."); return; }
            // When a file was damaged since then, only the old list can tell.
            if (!MessageDialog.Confirm(this, "Calculate checksums", $"\"{old.Name}\" exists. Replace it?\n\nIt can no longer show then whether files have changed since it was made.", "Replace")) return;
        }
        PanelTab tab = panel.Tab;
        string? current = panel.Current?.FullPath;
        var operation = new ChecksumOperation(paths, list, answer.Kind) { Prompts = _prompts };
        await Operations.Start(operation);
        if (operation.State != OperationState.Completed) return;
        if (operation.Skipped > 0) ShowError($"{operation.Skipped} files or directories were not read. They have no checksum.");
        else if (operation is { FilesTotal: 0 }) ShowError("There are no files in it.");
        // It may have taken an hour. Whoever has gone on in the meantime wants the cursor to stay where it is; the list appears there anyway.
        if (list is not null && operation.Saved > 0 && tab == panel.Tab && current == panel.Current?.FullPath && PathUtil.Same(Path.GetDirectoryName(list)!, tab.Path))
            await panel.RefreshAsync(PathUtil.FileName(list));
    }

    /// <summary>
    /// With lists of checksums: the files that are named there. With other files: those that have such a list of their own, or a single one with a checksum
    /// from elsewhere. Marked directories are looked through for both. Whatever else is marked is shown as not checked, so that nobody takes it for unchanged.
    /// </summary>
    private async Task CheckChecksumsAsync()
    {
        var marked = Active.SelectedOrCurrent().Where(i => !i.IsParent).ToList();
        var items = marked.Where(i => !i.IsDirectory).ToList();
        if (marked.Exists(i => i.InnerPath is not null)) { ShowError("Checksums can only be checked of files on a drive, not inside an archive."); return; }
        var lists = items.Where(i => Checksums.IsList(i.Name)).Select(i => i.FullPath).ToList();
        var files = items.Where(i => !Checksums.IsList(i.Name)).ToList();
        var reading = new ChecksumListsOperation([.. items.Where(i => Checksums.IsList(i.Name))]) { Prompts = _prompts };
        if (lists.Count > 0)
        {
            await Operations.Start(reading);
            if (reading.State != OperationState.Completed) return;
        }
        var (read, others) = (reading.Lists, reading.Others);
        // What the marked lists do not name may have some of its own: a file next to it, a directory in it.
        var directories = await Task.Run(() => Checksums.WithoutChecksum(marked.Where(i => i.IsDirectory), read.SelectMany(l => l.Entries)));
        int named = read.Sum(l => l.Entries.Count);
        var search = new ChecksumSearchOperation(directories, named) { Prompts = _prompts };
        if (directories.Count > 0)
        {
            await Operations.Start(search);
            if (search.State != OperationState.Completed) return;
            read.AddRange(search.Lists);
            others.AddRange(search.Others);
            named += search.Lists.Sum(l => l.Entries.Count);
        }
        await Task.Run(() =>
        {
            foreach (FileItem file in Checksums.WithoutChecksum(files, read.SelectMany(l => l.Entries)))
                foreach (string path in Checksums.All.Select(k => file.FullPath + Checksums.Extension(k)))
                {
                    if (NativeFind.Get(path) is not { IsDirectory: false } list || lists.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
                    if (list.IsLink && Links.Of(path) is { End: not PathEnd.There } trace) { others.Add(ChecksumResult.NotOpened(list.Name, path, trace)); continue; }
                    lists.Add(path);
                    read.Add(Checksums.Read(path, named));
                    named += read[^1].Entries.Count;
                }
        });
        var entries = read.SelectMany(l => l.Entries).ToList();
        // What could not be read or was not followed has to be told, even when there is nothing to check.
        bool toTell = others.Exists(r => r.Details != ChecksumResult.NoChecksum);
        if (read.Count == 0 && !(toTell && files.Count != 1))
        {
            if (files is not [var single]) { ShowError("Mark files with checksums, such as .sha256, .md5 or .sfv, directories with such files, or a single file to compare it with a checksum that you have."); return; }
            string copied = Shell.GetText() is { Length: < 10_000 } text && Checksums.Find(text, single.FullPath, anyLength: false) is { } found ? found.Hash : "";
            if (InputDialog.Show(this, "Check a checksum", $"The checksum that \"{single.Name}\" should have (SHA-256, SHA-1, MD5 and others):", copied) is not { } typed) return;
            if (Checksums.Find(typed, single.FullPath, anyLength: true) is not { } entry) { ShowError("This is no checksum, or more than one. A checksum consists of 8, 32, 40, 64, 96 or 128 digits and letters from a to f."); return; }
            entries.Add(entry);
        }
        if (entries.Count == 0 && !toTell) { ShowError("No checksums were found in " + Describe(lists)); return; }

        var left = await Task.Run(() => Checksums.WithoutChecksum(files, entries));
        var operation = new ChecksumCheckOperation(entries) { Prompts = _prompts };
        await Operations.Start(operation);
        if (operation.State != OperationState.Completed || !IsLoaded) return;
        new ChecksumWindow(this, [.. operation.Results, .. others, .. left.Select(i => ChecksumResult.Without(i.Name, i.FullPath))], read.Sum(l => l.NotUnderstood)).Show();
    }

    private async Task ChangeAttributesAsync()
    {
        var items = Active.SelectedOrCurrent().Where(i => !i.IsParent).ToList();
        if (items.Count == 0 || Active.Tab.Listing?.Kind == LocationKind.Server) return;
        if (items.Exists(i => i.InnerPath is not null)) { ShowError("Attributes can only be changed on a drive, not inside an archive."); return; }
        // The panel knows only when a file was changed. The other times come from the disk, which may be slow.
        string first = items[0].FullPath;
        AttributesDialog.Times? times = await Task.Run(() =>
        {
            try
            {
                string path = PathUtil.Extended(first);
                FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
                return info.Exists ? new AttributesDialog.Times(info.CreationTime, info.LastWriteTime, info.LastAccessTime) : null;
            }
            // .NET throws for times after the year 9999, which Windows allows.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { return null; }
        });
        if (AttributesDialog.Show(this, items, times, Settings.Behavior.DateFormat) is not { } change) return;
        await Operations.Start(new AttributesOperation([.. items.Select(i => i.FullPath)], change) { Prompts = _prompts });
    }

    private void EditComment()
    {
        if (Active.Current is not { IsParent: false, InnerPath: null } item) return;
        string directory = Path.GetDirectoryName(item.FullPath)!, name = PathUtil.FileName(item.FullPath);
        string before = Descriptions.Read(directory).GetValueOrDefault(name, "");
        if (InputDialog.Show(this, "Comment", $"Comment for {name} (F2 saves):", before, multiline: true) is { } text && text != before) Descriptions.Write(directory, name, text);
    }

    private void MultiRename()
    {
        var items = Active.SelectedOrCurrent().Where(i => i.InnerPath is null).ToList();
        if (items.Count > 0) new MultiRenameWindow(this, items).Show();
    }

    private void CompareContents()
    {
        var marked = Active.SelectedOrCurrent().Where(i => i is { IsDirectory: false, InnerPath: null }).ToList();
        string? first = marked.FirstOrDefault()?.FullPath;
        string? second = marked.Count == 2 ? marked[1].FullPath
            : Inactive.SelectedOrCurrent().FirstOrDefault(i => i is { IsDirectory: false, InnerPath: null })?.FullPath
              ?? Inactive.Tab.View.Find(i => i is { IsDirectory: false, InnerPath: null } && i.Name.Equals(marked.FirstOrDefault()?.Name, StringComparison.OrdinalIgnoreCase))?.FullPath;
        if (first is null || second is null) { ShowError("Mark two files, or put the cursor on one file in each panel. A file with the same name in the other panel is found by itself."); return; }
        if (Settings.Tools.Differ.Length > 0)
        {
            var expander = new ParameterExpander(new PanelContext("", first, [first]), new PanelContext("", second, [second]), true);
            Shell.Open(expander.ExpandPath(Settings.Tools.Differ), expander.Expand(Settings.Tools.DifferParameters));
            return;
        }
        // The left file stands on the left, whichever panel is active.
        if (marked.Count != 2 && Active == Right_) (first, second) = (second, first);
        new CompareWindow(this, first, second).Show();
    }

    /// <summary>In the recycle bin and the uninstaller, the name is what the user knows. The path there only serves this program.</summary>
    internal string NamesAsText(bool withPath) => string.Join("\r\n", Active.MarkedEntries().Select(i => withPath && Active.HasFiles ? i.FullPath : i.Name));

    private void PutNames(bool withPath)
    {
        // Without any name, what is on the clipboard stays there.
        if (NamesAsText(withPath) is { Length: > 0 } names) Shell.PutText(names);
    }

    private void PutOnClipboard(bool cut)
    {
        if (Active.IsArchive) { ShowError("Copy files out of archives with F5."); return; }
        Shell.PutFiles(Active.SelectedOrCurrent().Select(i => i.FullPath), cut);
    }

    private async Task PasteAsync()
    {
        if (Shell.GetFiles() is not { } files || Active.Tab.Listing?.Kind is LocationKind.Results or LocationKind.Server) return;
        string target = Active.Tab.Path;
        // Pasting beside the originals makes numbered copies.
        var inPlace = files.Paths.Where(p => PathUtil.Same(Path.GetDirectoryName(p) ?? "", target)).ToList();
        var others = files.Paths.Except(inPlace).ToList();
        if (inPlace.Count > 0 && !files.Cut)
            await Operations.Start(new TransferOperation(inPlace.Select(p => new TransferItem(p, PathUtil.UniqueName(p))).ToList(), false) { Prompts = _prompts, Verify = Settings.Behavior.VerifyCopies });
        bool done = await TransferAsync(others, target, files.Cut, askFirst: false);
        if (files.Cut && done) Shell.ForgetCut(files.Paths);
    }

    /// <summary>The menu of Explorer for a drive: eject, format, properties and the like.</summary>
    private void ShowDriveMenu(FilePanel panel, string root, Point screen) => ShellMenu.Show(this, [root], screen, background: false, verb =>
    {
        if (verb != "open") return false;
        Dispatcher.BeginInvoke(() => panel.OpenDrive(root));
        return true;
    }, mayRename: false);

    private void ShowContextMenu(bool background, Point screen)
    {
        if (!background && Active.Tab.Path == Places.ThisPc && Active.SelectedOrCurrent() is [{ FullPath: [_, ':', '\\'] root }]) { ShowDriveMenu(Active, root, screen); return; }
        if (!Active.HasFiles || Active.Tab.Listing?.Kind is LocationKind.Archive or LocationKind.Server or LocationKind.Device or null) return;
        var paths = background ? [Active.Tab.Path] : Active.SelectedOrCurrent().Select(i => i.FullPath).ToList();
        if (paths.Count == 0) paths = [Active.Tab.Path];
        // Explorer would open the menu of another file, the one without the dot.
        if (paths.Any(PathUtil.IsMisread)) { ShowError(MisreadName); return; }
        ShellMenu.Show(this, paths, screen, background, verb =>
        {
            if (verb == "rename") { Dispatcher.BeginInvoke(Active.BeginRename); return true; }
            if (verb == "delete") { _ = RunCommandAsync("cm_Delete"); return true; }
            return false;
        });
    }

    // ---------------------------------------------------------------- marks

    private async Task MarkByMaskAsync(bool select, string mask)
    {
        if (mask.Length == 0)
        {
            mask = MaskDialog.Show(this, select ? "Mark" : "Unmark", Session.MaskHistory, [.. Settings.SearchTemplates.Select(t => t.Name)]) ?? "";
            if (mask.Length == 0) return;
            if (!mask.StartsWith('>')) SessionState.Remember(Session.MaskHistory, mask);
        }
        if (mask.StartsWith('>') && (Settings.SearchTemplates.Find(t => t.Name == mask[1..]) ?? Settings.SearchTemplates.Find(t => t.Name.Equals(mask[1..], StringComparison.OrdinalIgnoreCase))) is { } template)
        {
            FilePanel panel = Active;
            if (template.Text.Length > 0 && (panel.IsArchive || panel.Tab.Listing?.Kind == LocationKind.Device)) { ShowError("This template looks for a text. Files inside archives and on phones have to be copied to a drive for that."); return; }
            var search = new Core.Search.SearchEngine(template);
            long now = DateTime.UtcNow.Ticks;
            Listing? listing = panel.Tab.Listing;
            var items = panel.Tab.View.Where(i => i is { IsParent: false, IsDirectory: false }).ToList();
            if (template.Text.Length > 0) panel.Status.Text = "Looking into the files …";
            HashSet<string> found;
            try { found = await Task.Run(() => items.AsParallel().Where(i => search.Matches(i, now, default)).Select(i => i.FullPath).ToHashSet()); } // in an archive, upper and lower case make two files
            catch (AggregateException e) when (e.Flatten().InnerException is RegexMatchTimeoutException slow)
            {
                panel.MarksChanged(); // takes the note away
                ShowError(slow.Message);
                return;
            }
            // By path: the panel may have been read again in the meantime. Another directory is left alone.
            if (listing is not null && panel.Tab.Listing is { } shown && PathUtil.Same(shown.Path, listing.Path)) panel.Mark(i => found.Contains(i.FullPath), select);
            return;
        }
        MaskSet set = MaskSet.Parse(mask);
        Active.Mark(i => set.Matches(PathUtil.FileName(i.Name)), select);
    }

    private void MarkExtension(bool select)
    {
        if (Active.Current is { IsParent: false, IsDirectory: false } current)
            Active.Mark(i => i.Extension.Equals(current.Extension, StringComparison.OrdinalIgnoreCase), select);
    }

    private void LoadMarks(IEnumerable<string> names)
    {
        var set = names.Select(n => PathUtil.FileName(n.Trim())).Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Active.Mark(i => set.Contains(PathUtil.FileName(i.Name)), true, includeDirectories: true);
    }

    private void CompareDirectories()
    {
        static Dictionary<string, FileItem> Files(FilePanel panel) => panel.Tab.View.Where(i => !i.IsDirectory).DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
        var here = Files(Active);
        var there = Files(Inactive);
        static bool Newer(FileItem item, Dictionary<string, FileItem> other) => !other.TryGetValue(item.Name, out FileItem? match) || item.ModifiedUtcTicks > match.ModifiedUtcTicks + 2 * TimeSpan.TicksPerSecond;
        Active.Mark(i => Newer(i, there), true);
        Inactive.Mark(i => Newer(i, here), true);
    }

    private void ShowAbout()
    {
        string text = $"Aleste Commander {App.Version}\n\nProgram: {AppContext.BaseDirectory.TrimEnd('\\')}\nSettings: {Store.DirectoryPath}\n{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}";
        if (MessageDialog.Show(this, "About", text, ["OK", "Changes"]) == 1) new ViewerWindow(this, [Path.Combine(AppContext.BaseDirectory, "CHANGELOG.md")], 0).Show();
    }

    private async Task CalculateSpaceAsync()
    {
        var items = Active.SelectedOrCurrent();
        if (items.Count == 0) return;
        if (await Active.MeasureAsync(items) is not var (bytes, files, directories)) return;
        foreach (FileItem item in items)
            if (item.IsDirectory) directories++;
            else { bytes += item.Length; files++; }
        MessageDialog.Show(this, "Occupied space", $"{SizeFormat.Format(bytes)}  ({SizeFormat.FormatExact(bytes)} bytes)\n{SizeFormat.FormatExact(files)} files, {SizeFormat.FormatExact(directories)} directories", ["OK"]);
    }

    // ---------------------------------------------------------------- navigation

    private async Task PickDirectoryAsync(string title, List<PickerItem> items)
    {
        if (PickerDialog.Pick(this, title, items, 760)?.Value is string path) await Active.NavigateAsync(path);
    }

    private async Task PickHotDirectoryAsync()
    {
        string current = Active.Tab.Path;
        var items = Settings.HotDirectories.Select(d => new PickerItem(d.Name.Length > 0 ? d.Name : PathUtil.FileName(d.Path), d.Path, Value: d.Path)).ToList();
        bool known = Settings.HotDirectories.Any(d => PathUtil.Same(d.Path, current));
        items.Add(new PickerItem(known ? "Remove this directory" : "Add this directory", current, Value: true));
        items.Add(new PickerItem("Configure …", Value: false));
        switch (PickerDialog.Pick(this, "Favorite directories", items, 760)?.Value)
        {
            case string path: await Active.NavigateAsync(path); break;
            case true:
                if (known) Settings.HotDirectories.RemoveAll(d => PathUtil.Same(d.Path, current));
                else Settings.HotDirectories.Add(new HotDirectory { Name = Active.Tab.Title, Path = current });
                SaveSettings();
                break;
            case false: OpenSettings("Favorites"); break;
        }
    }

    private (PickerItem Item, bool IsAway) DescribeDrive(DriveInfo drive)
    {
        string name = drive.Name.TrimEnd('\\').ToLowerInvariant();
        var (state, label) = LookAtDrive(drive);
        try
        {
            if (state == DriveState.Ready) return (new PickerItem(name, $"{label}  {drive.DriveFormat}", $"{SizeFormat.Format(drive.AvailableFreeSpace)} free of {SizeFormat.Format(drive.TotalSize)}", drive.Name), false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return (new PickerItem(name, Drives.Describe(state, label), "", drive.Name), state == DriveState.Away);
    }

    private async void PickDrive(FilePanel panel)
    {
        SetActive(panel);
        var asked = Drives.All().Select(d => (d.Name, Answer: AskDrive(() => DescribeDrive(d)))).ToList();
        await Task.WhenAny(Task.WhenAll(asked.Select(a => a.Answer)), Task.Delay(DrivePatience));
        var drives = asked.Select(a =>
        {
            var (item, isAway) = a.Answer.IsCompletedSuccessfully ? a.Answer.Result : (new PickerItem(a.Name.TrimEnd('\\').ToLowerInvariant(), "has not answered yet", "", a.Name), false);
            var icon = IconCache.GetDrive(a.Name);
            return item with { Icon = () => new Image { Source = icon, Width = 16, Height = 16, Opacity = isAway ? Controls.FileListView.Away : 1 } };
        }).ToList();
        int selected = PathUtil.IsUnc(panel.Tab.Path) ? drives.Count : Math.Max(0, drives.FindIndex(d => PathUtil.Root((string)d.Value!) == PathUtil.Root(panel.Tab.Path)));
        drives.Add(new PickerItem(PathUtil.NetworkRoot, "Network, recycle bin, this PC, uninstaller", "", PathUtil.NetworkRoot));
        object? chosen = PickerDialog.Pick(this, "Drives", drives, 520, selected)?.Value;
        SetActive(panel); // Tab may have been pressed before the list was there
        if (chosen is string root) panel.OpenDrive(root);
        panel.FocusList();
    }

    private async Task ExchangeAsync()
    {
        string left = Left_.Tab.Path, right = Right_.Tab.Path;
        await Task.WhenAll(Left_.NavigateAsync(right, ""), Right_.NavigateAsync(left, ""));
    }

    private async Task ShowInAsync(FilePanel panel)
    {
        string path = Active.Current is { IsParent: false } item && (item.IsDirectory || ArchivePath.IsArchive(item.Name)) ? item.FullPath : Active.Tab.Path;
        await panel.NavigateAsync(path);
    }

    private void ShowPalette()
    {
        var items = Commands.All.Select(c => new PickerItem(c.Title, c.Category, Commands.KeysFor(c.Name), c.Name, Hidden: c.Name)).OrderBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (PickerDialog.Pick(this, "Commands", items, 720)?.Value is string name) Dispatcher.BeginInvoke(() => _ = RunCommandAsync(name));
    }

    private void OpenSearch()
    {
        // The entries of "This PC" are whole phones, whose paths are those of devices as well.
        bool onDevice = Active.Tab.Listing?.Kind == LocationKind.Device;
        var marked = Active.Tab.View.Where(i => i is { IsSelected: true, IsDirectory: true } && Active.HasFiles && !Places.IsPlace(i.FullPath) && (onDevice || !DeviceFiles.IsPath(i.FullPath))).Select(i => i.FullPath).ToList();
        new SearchWindow(this, marked.Count > 0 ? string.Join(";", marked.Select(d => d.Contains(';') ? $"\"{d}\"" : d)) : onDevice ? Active.Tab.Path : Active.DirectoryOrHome).Show();
    }

    public void OpenSettings(string page = "") => new SettingsWindow(this, page).ShowDialog();

    private void RestartAsAdministrator()
    {
        Shell.Open(Environment.ProcessPath!, $"--config \"{Store.DirectoryPath}\" \"{Left_.DirectoryOrHome.TrimEnd('\\')}\\.\" \"{Right_.DirectoryOrHome.TrimEnd('\\')}\\.\"", elevated: true);
    }

    // ---------------------------------------------------------------- scripts

    private CancellationTokenSource? _scriptCancel;
    private readonly Dictionary<string, string> _scriptIcons = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Copies the bundled examples once; later changes or deletions by the user are respected.</summary>
    private void InstallSampleScripts()
    {
        try
        {
            string source = Path.Combine(AppContext.BaseDirectory, "Scripts");
            if (Directory.Exists(Store.ScriptsPath) || !Directory.Exists(source)) return;
            Directory.CreateDirectory(Store.ScriptsPath);
            foreach (string file in Directory.EnumerateFiles(source, "*.ps1")) File.Copy(file, Path.Combine(Store.ScriptsPath, Path.GetFileName(file)));
            RegisterScripts();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void RegisterScripts()
    {
        Commands.RemoveCategory("Scripts");
        _scriptIcons.Clear();
        foreach (ScriptInfo script in ScriptInfo.Load(Store.ScriptsPath))
        {
            if (script.Icon.Length > 0) _scriptIcons[script.Id] = Path.Combine(Store.ScriptsPath, script.Icon);
            Commands.Add("script:" + script.Id, script.Name, "Scripts", p => RunScriptAsync(script, p), 0xE943, Violet);
        }
    }

    private async Task RunScriptAsync(ScriptInfo script, string parameters)
    {
        if (_scriptCancel is not null) { ShowError("Another script is still running."); return; }
        using var cancel = new CancellationTokenSource();
        _scriptCancel = cancel;
        ConsoleStop.Visibility = Visibility.Visible;
        ParameterExpander expander = Expander();
        try
        {
            // Every word becomes one argument, whatever spaces its value contains.
            var arguments = parameters.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(p => expander.Expand(p.StartsWith("%\"0", StringComparison.Ordinal) ? p : "%\"0" + p)).ToList();
            int exit = await new ScriptHost(this).RunAsync(script.Path, arguments, Active.Context().Directory ?? "", cancel.Token);
            if (exit != 0) ToggleConsole(true);
        }
        catch (OperationCanceledException) { WriteConsole($"{script.Name}: stopped"); }
        finally
        {
            _scriptCancel = null;
            ConsoleStop.Visibility = Visibility.Collapsed;
            foreach (string file in expander.TemporaryFiles) try { File.Delete(file); } catch (IOException) { }
        }
    }

    void IScriptBridge.Output(string line, bool isError) => Dispatcher.BeginInvoke(() => WriteConsole(line));

    JsonNode? IScriptBridge.Handle(string method, JsonObject arguments) => Dispatcher.InvokeAsync(() => HandleScriptAsync(method, arguments)).Task.Unwrap().GetAwaiter().GetResult();

    private async Task<JsonNode?> HandleScriptAsync(string method, JsonObject arguments)
    {
        string Get(string key) => (string?)arguments[key] ?? "";
        FilePanel Side() => Get("side") switch { "Left" => Left_, "Right" => Right_, "Other" => Inactive, _ => Active };
        switch (method)
        {
            case "command":
                if (Commands.Find(Get("command")) is not { } command) throw new InvalidOperationException("Unknown command: " + Get("command"));
                if (MayRun(command)) await command.Run(Get("parameter"));
                return null;
            case "panel":
                FilePanel panel = Side();
                return new JsonObject
                {
                    ["Path"] = panel.Tab.Path,
                    ["Current"] = panel.Current is { IsParent: false } current ? current.FullPath : null,
                    ["Selected"] = new JsonArray(panel.SelectedOrCurrent().Select(i => (JsonNode?)i.FullPath).ToArray()),
                    ["Items"] = new JsonArray(panel.Tab.View.Where(i => !i.IsParent).Select(i => (JsonNode?)new JsonObject
                    {
                        ["Name"] = i.Name, ["FullPath"] = i.FullPath, ["Size"] = i.EffectiveSize, ["Modified"] = i.Modified.ToString("s"), ["IsDirectory"] = i.IsDirectory, ["IsSelected"] = i.IsSelected,
                    }).ToArray()),
                };
            case "path": await Side().NavigateAsync(PathUtil.FromInput(Get("path"), Side().Tab.Path)); return null;
            case "select":
                var names = (arguments["names"] as JsonArray ?? []).Select(n => ((string?)n ?? "").Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                FilePanel target = Side();
                foreach (FileItem item in target.Tab.View.Where(i => !i.IsParent))
                    item.IsSelected = names.Contains(item.Name) || ((bool?)arguments["add"] == true && item.IsSelected);
                target.MarksChanged();
                return null;
            case "message": MessageDialog.Show(this, Get("title"), Get("text"), ["OK"]); return null;
            case "confirm": return MessageDialog.Confirm(this, Get("title"), Get("text"));
            case "input": return InputDialog.Show(this, Get("title"), Get("prompt"), Get("default"));
            default: throw new InvalidOperationException("Unknown request: " + method);
        }
    }
}
