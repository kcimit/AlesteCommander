using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AlesteCommander.Core.Archives;
using AlesteCommander.Core.Files;
using Microsoft.Win32;

namespace AlesteCommander.Native;

/// <summary>Shell icons, loaded on a background thread. Until one arrives, a generic icon stands in.</summary>
public static partial class IconCache
{
    private const uint SysIconIndex = 0x4000, UseFileAttributes = 0x10;
    private const FileAttributes CloudOnly = (FileAttributes)0x400000 | FileAttributes.Offline;

    /// <summary>Files that carry their own icon; everything else shares one per extension.</summary>
    private static readonly HashSet<string> Individual = new(StringComparer.OrdinalIgnoreCase) { "exe", "ico", "lnk", "scr", "cur", "ani", "url", "msc", "cpl", "appref-ms" };

    private static readonly ConcurrentDictionary<string, ImageSource?> Icons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly BlockingCollection<(string Key, string Path, FileAttributes Attributes, bool Real, FileItem? Link)> Queue = new(new ConcurrentStack<(string, string, FileAttributes, bool, FileItem?)>());
    private static readonly Dispatcher Ui = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    private static int _notify;
    private static bool _started;
    private static ImageSource? _parent;

    /// <summary>New icons are available. Raised on the UI thread, at most once per batch.</summary>
    public static event Action? Changed;

    public static ImageSource? Get(FileItem item)
    {
        if (item.IsParent) return _parent ??= ParentArrow();
        if (item.Icon is { Length: > 0 } source) return GetSpecial(source) ?? Generic(item.IsDirectory);
        bool real = item.InnerPath is null && (item.Attributes & CloudOnly) == 0;
        string key;
        if (item.IsDirectory)
        {
            // Directories with their own icon are marked read-only or system by the shell.
            real &= item.IsReadOnly || item.IsSystem;
            key = real ? item.FullPath : "<dir>";
        }
        else
        {
            real &= Individual.Contains(item.Extension);
            key = real ? item.FullPath : "." + item.Extension;
        }
        if (Icons.TryGetValue(key, out ImageSource? icon)) return icon ?? Generic(item.IsDirectory);
        Icons[key] = null;
        Enqueue(key, real ? item.FullPath : TypeOf(item), item.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal, real, real && item.IsLink ? item : null);
        return Generic(item.IsDirectory);
    }

    /// <summary>A name for which Windows gives the icon that all of this type have.</summary>
    private static string TypeOf(FileItem item) => item.IsDirectory ? "folder" : "file." + item.Extension;

    private const string Special = "icon ";
    /// <summary>Before the number of one of the pictures that Windows has for kinds of things.</summary>
    private const string Stock = "stock:";

    private static ImageSource? GetSpecial(string source)
    {
        if (source is [_, ':', '\\']) return GetDrive(source);
        string key = Special + source;
        if (Icons.TryGetValue(key, out ImageSource? icon)) return icon;
        Icons[key] = null;
        Enqueue(key, source, FileAttributes.Normal, true);
        return null;
    }

    /// <summary>A name of the shell such as "shell:RecycleBinFolder", or what a program gives as its icon, such as "C:\x\x.exe,0".</summary>
    private static ImageSource? LoadSpecial(string source)
    {
        if (source.StartsWith(Stock, StringComparison.Ordinal))
        {
            var picture = new StockIconInfo { Size = Marshal.SizeOf<StockIconInfo>() };
            return SHGetStockIconInfo(int.Parse(source[Stock.Length..]), SysIconIndex, ref picture) == 0 ? FromSystemList(picture.Index) : null;
        }
        if (source.StartsWith("shell:", StringComparison.Ordinal) || source.StartsWith("::", StringComparison.Ordinal))
        {
            if (SHParseDisplayName(source, 0, out nint item, 0, out _) != 0) return null;
            try
            {
                const uint byItem = 0x8;
                var info = new ShFileInfo();
                return SHGetFileInfoByItem(item, 0, ref info, Marshal.SizeOf<ShFileInfo>(), SysIconIndex | byItem) == 0 ? null : FromSystemList(info.Index);
            }
            finally { Marshal.FreeCoTaskMem(item); }
        }
        string path = Environment.ExpandEnvironmentVariables(source).Replace("\"", "").Trim();
        return PathUtil.IsRemote(path) ? null : LoadFile(path); // the other computer could be switched off, and all icons would wait for it
    }

    public static ImageSource? GetDrive(string root)
    {
        if (Icons.TryGetValue(root, out ImageSource? icon)) return icon;
        Icons[root] = null;
        // A drive that does not answer must not hold up the icons of the files.
        if (PathUtil.IsRemote(root)) _ = OnOwnThread(() => { Store(root, root, FileAttributes.Directory, true); return null; });
        else Enqueue(root, root, FileAttributes.Directory, true);
        return null;
    }

    /// <summary>The icon of a locked drive has a padlock.</summary>
    public static void ForgetDrive(string root) => Icons.TryRemove(root, out _);

    private static Task<ImageSource?> OnOwnThread(Func<ImageSource?> load)
    {
        var done = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            ImageSource? image = null;
            try { image = load(); }
            catch (Exception) { } // as in Store
            done.SetResult(image);
        }) { IsBackground = true, Name = "Network icon" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static ImageSource? Generic(bool directory) => Icons.GetValueOrDefault(directory ? "<dir>" : ".");

    private static void Enqueue(string key, string path, FileAttributes attributes, bool real, FileItem? link = null)
    {
        if (!_started)
        {
            _started = true;
            var thread = new Thread(Work) { IsBackground = true, Name = "Icons", Priority = ThreadPriority.BelowNormal };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Queue.Add((".", "file", FileAttributes.Normal, false, null));
            Icons.TryAdd("<dir>", null);
            Queue.Add(("<dir>", "folder", FileAttributes.Directory, false, null));
        }
        Queue.Add((key, path, attributes, real, link));
    }

    private static void Work()
    {
        foreach (var (key, path, attributes, real, link) in Queue.GetConsumingEnumerable())
        {
            Store(key, path, attributes, real, link);
            if (Icons.Count > 20_000)
                foreach (string old in Icons.Keys.Where(k => k.Length > 3 && k[1] == ':')) Icons.TryRemove(old, out _);
        }
    }

    /// <summary>
    /// The first question for an icon makes the shell set up its list of icons. When the drives ask at the same time, each on its own thread,
    /// some of them get no icon at all. So one question, which reads nothing from any drive, goes first.
    /// </summary>
    private static readonly Lazy<bool> IconListReady = new(() =>
    {
        try { return Load("folder", FileAttributes.Directory, false) is not null; }
        catch (Exception) { return false; }
    });

    /// <param name="link">When what has the icon is a link. Nobody has chosen it, and Windows would sign in on the computer that it leads to, so it then looks like others of its type.</param>
    private static void Store(string key, string path, FileAttributes attributes, bool real, FileItem? link = null)
    {
        _ = IconListReady.Value;
        try
        {
            if (link is not null && Links.WhyClosed(link) is not null) (path, real) = (TypeOf(link), false);
            Icons[key] = key.StartsWith(Special, StringComparison.Ordinal) ? LoadSpecial(path) : Load(path, attributes, real);
        }
        catch (Exception) { } // shell extensions of other programs run here, and an icon is never worth a crash
        if (Interlocked.Exchange(ref _notify, 1) == 0)
            Ui.BeginInvoke(DispatcherPriority.Background, () => { Volatile.Write(ref _notify, 0); Changed?.Invoke(); });
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public nint Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StockIconInfo
    {
        public int Size;
        public nint Icon;
        public int Index, Number;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Path;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetStockIconInfo(int id, uint flags, ref StockIconInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfoW(string path, uint attributes, ref ShFileInfo info, int size, uint flags);

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfoByItem(nint item, uint attributes, ref ShFileInfo info, int size, uint flags);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHParseDisplayName(string name, nint context, out nint item, uint attributesIn, out uint attributesOut);

    [DllImport("shell32.dll")]
    private static extern int SHGetImageList(int list, in Guid id, out nint result);

    /// <summary>
    /// IImageList.GetIcon, called through the method table. The shell hands out the same object on every thread, and a .NET wrapper
    /// would belong to the thread that saw it first: the interface cannot be marshaled, so the other thread gets an InvalidCastException.
    /// </summary>
    private static unsafe nint GetIcon(nint list, int index)
    {
        const int getIconSlot = 10; // after the 3 methods of IUnknown and 7 others
        var getIcon = (delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)(*(void***)list)[getIconSlot];
        nint icon = 0;
        return getIcon(list, index, 1, &icon) == 0 ? icon : 0;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int ExtractIconExW(string file, int index, out nint large, nint small, int count);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    private static ImageSource? Load(string path, FileAttributes attributes, bool real)
    {
        if (IndexOf(path, attributes, real) is not { } index) return null;
        return !real && ArchivePath.IsArchive(path) && index == IndexOf("file", FileAttributes.Normal, false) && ArchiveIcon(Path.GetExtension(path)) is { } icon ? icon : FromSystemList(index);
    }

    private static int? IndexOf(string path, FileAttributes attributes, bool real)
    {
        var info = new ShFileInfo();
        return SHGetFileInfoW(path, (uint)attributes, ref info, Marshal.SizeOf<ShFileInfo>(), SysIconIndex | (real ? 0 : UseFileAttributes)) == 0 ? null : info.Index;
    }

    /// <summary>
    /// As long as no default program is chosen for a type, Windows gives a blank sheet, also when it knows a program for it. For .rar and .7z that is
    /// common since Windows 11 opens them as well. An archive is still to be seen as one, in the last resort with the icon of zip files.
    /// </summary>
    private static ImageSource? ArchiveIcon(string extension) =>
        RegisteredIcons(Registry.ClassesRoot, extension).Select(LoadSpecial).FirstOrDefault(i => i is not null) ?? (extension == ".zip" ? null : Load("file.zip", FileAttributes.Normal, false));

    /// <summary>The icons of the programs that are registered for a type, as "file,number".</summary>
    internal static List<string> RegisteredIcons(RegistryKey classes, string extension)
    {
        using RegistryKey? type = classes.OpenSubKey(extension), others = type?.OpenSubKey("OpenWithProgids");
        var icons = new List<string>();
        foreach (string program in new[] { type?.GetValue("") as string ?? "" }.Concat(others?.GetValueNames() ?? []).Where(p => p.Length > 0))
        {
            using RegistryKey? key = classes.OpenSubKey(program + @"\DefaultIcon");
            if (key?.GetValue("") is not string { Length: > 0 } icon || icon.Contains("%1")) continue; // "%1": every file has its own
            icons.Add(int.TryParse(icon[(icon.LastIndexOf(',') + 1)..], out _) ? icon : icon + ",0");
        }
        return icons;
    }

    private static ImageSource? FromSystemList(int index)
    {
        const int extraLarge = 2; // 48 pixels, sharp up to 300 % scaling at the default size
        if (SHGetImageList(extraLarge, new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), out nint list) != 0) return null;
        try { return ToImage(GetIcon(list, index)); }
        finally { Marshal.Release(list); }
    }

    private static ImageSource? ToImage(nint icon)
    {
        if (icon == 0) return null;
        try
        {
            BitmapSource image = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally
        {
            DestroyIcon(icon);
        }
    }

    /// <summary>The same as LoadFile for a file in the network, which may come late or never.</summary>
    public static Task<ImageSource?> LoadFileAsync(string path) => OnOwnThread(() => LoadFile(path));

    /// <summary>Icon for a toolbar button: an image file, the icon of a program, or "file.dll,index".</summary>
    public static ImageSource? LoadFile(string path)
    {
        try
        {
            int comma = path.LastIndexOf(',');
            if (comma > 0 && int.TryParse(path[(comma + 1)..], out int index))
                return ExtractIconExW(path[..comma], index, out nint large, 0, 1) > 0 ? ToImage(large) : null;
            if (!File.Exists(path)) return null;
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is ".png" or ".jpg" or ".bmp" or ".gif" or ".ico")
            {
                using FileStream stream = File.OpenRead(path);
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                BitmapFrame best = decoder.Frames.OrderBy(f => Math.Abs(f.PixelWidth - 64)).ThenByDescending(f => f.Format.BitsPerPixel).First();
                best.Freeze();
                return best;
            }
            return Load(path, FileAttributes.Normal, true);
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException or COMException or FileFormatException or ArgumentException)
        {
            return null;
        }
    }

    private static ImageSource ParentArrow()
    {
        var fill = new SolidColorBrush(Color.FromRgb(0x6C, 0xD0, 0x4A));
        var drawing = new GeometryDrawing(fill, new Pen(new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x1E)), 0.6),
            Geometry.Parse("M 8,1 L 14,8 L 10.5,8 L 10.5,14 L 5.5,14 L 5.5,8 L 2,8 Z"));
        var image = new DrawingImage(new DrawingGroup { Children = { new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 16, 16))), drawing } });
        image.Freeze();
        return image;
    }
}
