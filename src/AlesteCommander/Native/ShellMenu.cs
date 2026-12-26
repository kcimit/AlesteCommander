using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace AlesteCommander.Native;

/// <summary>The Explorer context menu for one or more files, also of different directories.</summary>
public static class ShellMenu
{
    private const uint FirstId = 1, LastId = 0x7FFF;
    private const int InitMenuPopup = 0x117, DrawItem = 0x2B, MeasureItem = 0x2C, MenuChar = 0x120;

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        void ParseDisplayName(); void EnumObjects(); void BindToObject(); void BindToStorage(); void CompareIDs();
        [PreserveSig] int CreateViewObject(nint window, in Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        void GetAttributesOf();
        [PreserveSig] int GetUIObjectOf(nint window, int count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[] items, in Guid id, nint reserved, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeInfo info);
        [PreserveSig] int GetCommandString(nint id, uint type, nint reserved, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] name, int size);
    }

    [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3
    {
        void QueryContextMenu(); void InvokeCommand(); void GetCommandString();
        [PreserveSig] int HandleMenuMsg(int message, nint w, nint l);
        [PreserveSig] int HandleMenuMsg2(int message, nint w, nint l, out nint result);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InvokeInfo
    {
        public int Size;
        public uint Mask;
        public nint Window, Verb, Parameters, Directory;
        public int Show;
        public uint HotKey;
        public nint Icon, Title, VerbW, ParametersW, DirectoryW, TitleW;
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MenuContents
    {
        public nint Window, Callback, FolderItem, Folder;
        public int Count;
        public nint Items, Associations;
        public int KeyCount;
        public nint Keys;
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetDesktopFolder(out nint folder);
    [DllImport("shell32.dll")]
    private static extern int SHCreateDefaultContextMenu(in MenuContents contents, in Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object menu);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, nint context, out nint item, uint query, out uint attributes);
    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(nint item, in Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object folder, out nint child);
    [DllImport("shell32.dll")]
    private static extern int SHBindToObject(nint parent, nint item, nint context, in Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object folder);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);

    private static readonly Guid ShellFolderId = typeof(IShellFolder).GUID, ContextMenuId = typeof(IContextMenu).GUID;

    private static List<nint> Parse(IEnumerable<string> paths)
    {
        var items = new List<nint>();
        foreach (string path in paths)
            if (SHParseDisplayName(path, 0, out nint item, 0, out _) == 0) items.Add(item);
        return items;
    }

    private static object ForItems(nint window, List<nint> items, IReadOnlyList<string> paths)
    {
        object menu;
        if (paths.Select(System.IO.Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
        {
            object? folder = null;
            var children = new nint[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                Marshal.ThrowExceptionForHR(SHBindToParent(items[i], ShellFolderId, out object parent, out children[i]));
                folder ??= parent;
            }
            Marshal.ThrowExceptionForHR(((IShellFolder)folder!).GetUIObjectOf(window, children.Length, children, ContextMenuId, 0, out menu));
            return menu;
        }
        // A folder knows its items by their names alone and would take files of other folders for its own.
        // The desktop is above all of them and accepts their full paths.
        Marshal.ThrowExceptionForHR(SHGetDesktopFolder(out nint desktop));
        GCHandle pinned = GCHandle.Alloc(items.ToArray(), GCHandleType.Pinned);
        try
        {
            var contents = new MenuContents { Window = window, Folder = desktop, Count = items.Count, Items = pinned.AddrOfPinnedObject() };
            Marshal.ThrowExceptionForHR(SHCreateDefaultContextMenu(contents, ContextMenuId, out menu));
            return menu;
        }
        finally
        {
            pinned.Free();
            Marshal.Release(desktop);
        }
    }

    /// <summary>Runs a command of the menu by its name and without any question. For tests.</summary>
    internal static void Invoke(IReadOnlyList<string> paths, string verb)
    {
        List<nint> items = Parse(paths);
        nint menu = CreatePopupMenu(), name = Marshal.StringToHGlobalAnsi(verb);
        try
        {
            var context = (IContextMenu)ForItems(0, items, paths);
            Marshal.ThrowExceptionForHR(context.QueryContextMenu(menu, 0, FirstId, LastId, 0));
            const uint noUi = 0x400;
            var info = new InvokeInfo { Size = Marshal.SizeOf<InvokeInfo>(), Mask = noUi, Verb = name, Show = 1 };
            Marshal.ThrowExceptionForHR(context.InvokeCommand(ref info));
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            DestroyMenu(menu);
            foreach (nint item in items) Marshal.FreeCoTaskMem(item);
        }
    }

    /// <summary>Tests put their own menu here. On their desktop, which nobody sees, the menus that other programs add wait for many seconds.</summary>
    internal static Action<IReadOnlyList<string>, Func<string, bool>>? Instead { private get; set; }

    /// <param name="background">Menu of the directory itself (New, Paste, ...) instead of the items.</param>
    /// <param name="verb">Receives "rename" and "delete", which the caller performs itself. Return true when handled.</param>
    public static void Show(Window owner, IReadOnlyList<string> paths, Point screen, bool background, Func<string, bool> verb, bool mayRename = true)
    {
        if (Instead is not null) { Instead(paths, verb); return; }
        nint window = new WindowInteropHelper(owner).Handle;
        List<nint> items = [];
        nint menu = 0;
        object? menuObject = null;
        HwndSource source = HwndSource.FromHwnd(window);
        HwndSourceHook? hook = null;
        try
        {
            items = Parse(paths);
            if (items.Count == 0) return;

            if (background)
            {
                Marshal.ThrowExceptionForHR(SHBindToObject(0, items[0], 0, ShellFolderId, out object folder));
                Marshal.ThrowExceptionForHR(((IShellFolder)folder).CreateViewObject(window, ContextMenuId, out menuObject));
            }
            else
            {
                menuObject = ForItems(window, items, paths);
            }

            var context = (IContextMenu)menuObject;
            menu = CreatePopupMenu();
            const uint canRename = 0x10, explore = 0x4;
            Marshal.ThrowExceptionForHR(context.QueryContextMenu(menu, 0, FirstId, LastId, background || !mayRename ? explore : canRename | explore));

            // Submenus such as "Send to" and owner drawn entries get their messages through the window.
            if (menuObject is IContextMenu3 advanced)
            {
                hook = (nint _, int message, nint w, nint l, ref bool handled) =>
                {
                    if (message is not (InitMenuPopup or DrawItem or MeasureItem or MenuChar)) return 0;
                    handled = advanced.HandleMenuMsg2(message, w, l, out nint result) == 0;
                    return result;
                };
                source.AddHook(hook);
            }
            SetForegroundWindow(window);
            const uint returnCommand = 0x100, rightButton = 0x2;
            int id = TrackPopupMenuEx(menu, returnCommand | rightButton, (int)screen.X, (int)screen.Y, window, 0);
            if (id < FirstId) return;

            byte[] name = new byte[512];
            const uint verbW = 4;
            string command = context.GetCommandString((nint)(id - FirstId), verbW, 0, name, name.Length / 2) == 0
                ? Encoding.Unicode.GetString(name).Split('\0')[0] : "";
            if (verb(command.ToLowerInvariant())) return;

            nint directory = Marshal.StringToHGlobalUni(background ? paths[0] : System.IO.Path.GetDirectoryName(paths[0]));
            try
            {
                const uint unicode = 0x4000, pointInvoke = 0x20000000;
                var info = new InvokeInfo
                {
                    Size = Marshal.SizeOf<InvokeInfo>(), Mask = unicode | pointInvoke, Window = window,
                    Verb = (nint)(id - FirstId), VerbW = (nint)(id - FirstId), DirectoryW = directory, Show = 1, X = (int)screen.X, Y = (int)screen.Y,
                };
                context.InvokeCommand(ref info); // failures are reported by the shell extension itself
            }
            finally
            {
                Marshal.FreeHGlobal(directory);
            }
        }
        finally
        {
            if (hook is not null) source.RemoveHook(hook);
            if (menu != 0) DestroyMenu(menu);
            if (menuObject is not null) Marshal.ReleaseComObject(menuObject);
            foreach (nint item in items) Marshal.FreeCoTaskMem(item);
        }
    }
}
