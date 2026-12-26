using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace AlesteCommander.Native;

/// <summary>Dark popup menus for the shell context menu. Windows has no documented switch for classic menus.</summary>
public static partial class DarkMode
{
    [LibraryImport("uxtheme.dll", EntryPoint = "#135")] private static partial int SetPreferredAppMode(int mode);
    [LibraryImport("uxtheme.dll", EntryPoint = "#136")] private static partial void FlushMenuThemes();

    public static void EnableForMenus()
    {
        try { SetPreferredAppMode(2); FlushMenuThemes(); }
        catch (EntryPointNotFoundException) { } // menus stay light
    }
}

public static partial class Shell
{
    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SHObjectProperties(nint window, uint type, string name, string? page);

    [LibraryImport("shell32.dll")]
    private static partial int SHMultiFileProperties(nint dataObject, int flags);

    [LibraryImport("shell32.dll", EntryPoint = "SHUpdateRecycleBinIcon")]
    public static partial void UpdateRecycleBinIcon();

    /// <summary>What Windows shows when it wants to shut down and this program does not agree.</summary>
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShutdownBlockReasonCreate(nint window, string reason);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShutdownBlockReasonDestroy(nint window);

    /// <summary>Opens a file with its default program.</summary>
    public static void Open(string path, string? arguments = null, string? directory = null, bool elevated = false) => Start(path, arguments, directory, elevated)?.Dispose();

    /// <summary>Returns the number of the process, or null when the user has refused.</summary>
    public static int? StartAsAdministrator(string program, string arguments)
    {
        using Process? process = Start(program, arguments, null, elevated: true);
        return process?.Id;
    }

    /// <summary>Starts a program and waits for its end. Many uninstallers go on in another process, though.</summary>
    public static async Task RunAsync(string program, string arguments)
    {
        using Process? process = Start(program, arguments, null, elevated: false);
        if (process is not null) await process.WaitForExitAsync();
    }

    private static Process? Start(string path, string? arguments, string? directory, bool elevated)
    {
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            Arguments = arguments ?? "",
            WorkingDirectory = directory ?? Path.GetDirectoryName(path) ?? "",
        };
        if (elevated) start.Verb = "runas";
        const int cancelledByUser = 1223;
        try { return OwnDotNet.Start(start); }
        catch (Win32Exception e) when (e.NativeErrorCode == cancelledByUser) { return null; }
    }

    public static void ShowProperties(nint window, string path) => SHObjectProperties(window, 2, path, null);

    private const string DropEffect = "Preferred DropEffect";

    public static void PutFiles(IEnumerable<string> paths, bool cut)
    {
        var list = new StringCollection();
        foreach (string path in paths) list.Add(path);
        if (list.Count == 0) return;
        var data = new DataObject();
        data.SetFileDropList(list);
        data.SetData(DropEffect, new MemoryStream(BitConverter.GetBytes((int)(cut ? DragDropEffects.Move : DragDropEffects.Copy | DragDropEffects.Link))));
        SetClipboard(() => Clipboard.SetDataObject(data, copy: true));
    }

    public static (string[] Paths, bool Cut)? GetFiles()
    {
        try
        {
            if (Clipboard.GetDataObject() is not { } data || data.GetData(DataFormats.FileDrop) is not string[] paths) return null;
            bool cut = data.GetData(DropEffect) is MemoryStream { Length: >= 4 } stream && (BitConverter.ToInt32(stream.ToArray()) & (int)DragDropEffects.Move) != 0;
            return (paths, cut);
        }
        catch (COMException) { return null; }
    }

    /// <summary>Takes files that have been moved off the clipboard, unless something else was put there while they were on their way.</summary>
    public static void ForgetCut(string[] paths)
    {
        if (GetFiles() is { Cut: true } now && now.Paths.SequenceEqual(paths)) SetClipboard(Clipboard.Clear);
    }

    /// <summary>The text on the clipboard, or null.</summary>
    public static string? GetText()
    {
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch (COMException) { return null; } // another program holds it
    }

    public static void PutText(string text) => SetClipboard(() => Clipboard.SetDataObject(text, copy: true));

    /// <summary>Another program may hold the clipboard for a moment.</summary>
    private static void SetClipboard(Action action)
    {
        for (int i = 0; ; i++)
        {
            try { action(); return; }
            catch (COMException) when (i < 8) { Thread.Sleep(25); }
        }
    }
}
