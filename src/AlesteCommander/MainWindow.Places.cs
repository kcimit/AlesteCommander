using System.IO;
using System.Windows;
using AlesteCommander.Commands;
using AlesteCommander.Core.Devices;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Dialogs;
using AlesteCommander.Native;
using AlesteCommander.Panels;

namespace AlesteCommander;

// The recycle bin and the uninstaller, whose entries are no files like others.
public partial class MainWindow
{
    /// <summary>These work with the files of a panel although they are not in the category "Files".</summary>
    private static readonly HashSet<string> ForFiles = ["cm_CalculateSpace", "cm_CountDirContent", "cm_OpenArchive", "cm_FlatView", "cm_FlatViewSel"];
    private static readonly HashSet<string> ForDirectories = ["cm_OpenDirInNewTab", "cm_TransferLeft", "cm_TransferRight"];

    /// <summary>These know how to get at the files of a phone or camera.</summary>
    private static readonly HashSet<string> ForDevices = ["cm_View", "cm_Copy", "cm_Rename", "cm_MakeDir", "cm_Delete", "cm_CalculateSpace", "cm_CountDirContent"];

    /// <summary>These can also do something with a whole drive.</summary>
    private static readonly HashSet<string> ForDrives = ["cm_ContextMenu", "cm_View", "cm_CalculateSpace", "cm_FileProperties", "cm_ShellExecute"];

    /// <summary>
    /// In the bin a file has the name "$R1A2B3C.txt", and when anything but Windows or this window moves or renames it, its old path is lost.
    /// So all commands for files stop here, also those of keys, buttons and scripts, except the few that know such entries.
    /// </summary>
    private bool MayRun(Command command)
    {
        bool forFiles = command.Category == "Files" || ForFiles.Contains(command.Name);
        if (Active.Tab.Listing?.Kind == LocationKind.Device)
        {
            if (!forFiles || ForDevices.Contains(command.Name)) return true;
            ShowError($"\"{command.Title}\" does not work on phones and cameras. Copy the files to a drive first.");
            return false;
        }
        if (Active.HasFiles ? !forFiles || !Places.IsPlace(Active.Tab.Path) : command.Name is "cm_View" or "cm_Delete" || !(forFiles || ForDirectories.Contains(command.Name))) return true;
        if (Active.HasFiles && ForDrives.Contains(command.Name) && Active.SelectedOrCurrent() is { Count: > 0 } drives && drives.All(d => PathUtil.IsRoot(d.FullPath) && !PathUtil.IsUnc(d.FullPath))) return true;
        ShowError($"\"{command.Title}\" does not work here. " + Active.Tab.Listing?.Kind switch
        {
            LocationKind.Bin => "Restore the files first, with Enter.",
            LocationKind.Programs => "These are installed programs, not files.",
            _ => "Open one of the entries first, with Enter.",
        });
        return false;
    }

    /// <summary>With the time and size, because the same file can be in the bin several times.</summary>
    private string Deleted(FileItem item) => $"{item.Name}\n    deleted {Settings.Behavior.DateText(item)}, {SizeFormat.Format(item.EffectiveSize)}";

    private string List(IReadOnlyList<FileItem> items) => string.Join("\n", items.Take(8).Select(Deleted)) + (items.Count > 8 ? $"\n… and {items.Count - 8} more" : "");

    private async Task RestoreAsync()
    {
        var items = Active.MarkedEntries();
        if (items.Count == 0) return;
        string question = items.Count == 1 ? $"Restore this to where it was deleted?\n\n{Deleted(items[0])}" : $"Restore {items.Count} items to where they were deleted?\n\n{List(items)}";
        if (!MessageDialog.Confirm(this, "Recycle bin", question, "Restore")) return;
        await TakeOutOfBinAsync(items, new TransferOperation([.. items.Select(i => new TransferItem(i.FullPath, i.Name))], move: true) { Prompts = _prompts });
    }

    private async Task DeleteFromBinAsync()
    {
        var items = Active.MarkedEntries();
        if (items.Count == 0) return;
        string question = items.Count == 1 ? $"Delete this for good?\n\n{Deleted(items[0])}" : $"Delete {items.Count} items for good?\n\n{List(items)}";
        if (!MessageDialog.Confirm(this, "Recycle bin", question + "\n\nThis cannot be undone.", "Delete")) return;
        await TakeOutOfBinAsync(items, new DeleteOperation([.. items.Select(i => i.FullPath)], DeleteMode.Permanent) { Prompts = _prompts });
    }

    private async Task TakeOutOfBinAsync(IReadOnlyList<FileItem> items, FileOperation operation)
    {
        await Operations.Start(operation);
        // Also after a cancelled operation: what is gone is gone.
        await Task.Run(() => RecycleBin.Forget(items));
        Shell.UpdateRecycleBinIcon();
        await RefreshAllAsync(LocationKind.Bin);
    }

    private async Task UninstallAsync()
    {
        if (Active.Current?.Program is not { } program) return;
        if (!MessageDialog.Confirm(this, "Uninstall", $"Start the uninstaller of \"{program.Name}\"?\n\n{program.Details}", "Uninstall")) return;
        var (file, arguments) = InstalledPrograms.Split(program.Command);
        await Shell.RunAsync(file, arguments);
        await RefreshAllAsync(LocationKind.Programs);
    }

    private void ShowProgram()
    {
        if (Active.Current?.Program is { } program) MessageDialog.Show(this, program.Name, program.Details, ["OK"]);
    }

    private async Task PairPhoneAsync()
    {
        List<LinkPhone> phones = PairPhoneDialog.Show(this, Settings.Phones);
        if (phones.SequenceEqual(Settings.Phones)) return;
        LinkPhones.All = Settings.Phones = phones;
        SaveSettings();
        await Active.NavigateAsync(Places.ThisPc);
    }

    /// <summary>Comes from the thread that has looked for the phone.</summary>
    private void OnPhoneMoved() => Dispatcher.BeginInvoke(SaveSettings);

    private Task RefreshAllAsync(LocationKind kind) =>
        IsLoaded ? Task.WhenAll(new[] { Left_, Right_ }.Where(p => p.Tab.Listing?.Kind == kind).Select(p => p.RefreshAsync())) : Task.CompletedTask;
}
