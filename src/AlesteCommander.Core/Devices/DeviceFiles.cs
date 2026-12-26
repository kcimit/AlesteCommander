using System.Diagnostics;
using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Devices;

/// <summary>
/// A phone or camera whose files are found by paths such as \\&lt;This PC>\Pixel\Internal shared storage\DCIM. Every listing and every operation opens the device for itself and looks for
/// its files by their names: their ids only count for one connection, and an old one could be that of another file.
/// </summary>
public sealed class DeviceFiles : IDisposable
{
    /// <summary>A device can tell anything, also directories without end.</summary>
    internal const int MaxDepth = 100;
    private const string Root = Places.ThisPc + @"\";

    private readonly string _path;

    private DeviceFiles(string path, bool isBrief, CancellationToken ct)
    {
        Token = ct;
        (string name, DeviceInTurn connection) = DeviceList.Open(NamesOf(path)[0], ct);
        if (!isBrief) connection.LetOthers();
        (_path, Connection, IsWireless) = (Root + name, connection, connection.IsWireless);
    }

    internal IDeviceConnection Connection { get; }
    internal string Path => _path;
    private CancellationToken Token { get; }

    /// <summary>True for a phone in the network. When its connection breaks, that is often over in a moment.</summary>
    internal bool IsWireless { get; }

    public static bool IsPath(string path) => path.Length > Root.Length && path.StartsWith(Root, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a listing may have to wait until a file has arrived on a device.</summary>
    public static bool IsReceiving => DeviceInTurn.IsSending;

    /// <summary>True for the device itself, which only has its storages: nothing can be put beside these.</summary>
    public static bool IsDevice(string path) => IsPath(path) && NamesOf(path).Length == 1;

    /// <summary>The device, the storage, and then the directories.</summary>
    private static string[] NamesOf(string path) => path[Root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);

    internal static bool IsSameDevice(string a, string b) => NamesOf(a)[0].Equals(NamesOf(b)[0], StringComparison.OrdinalIgnoreCase);

    /// <summary>With the name of the device as it is written.</summary>
    internal string Full(string path) => string.Join('\\', [_path, .. NamesOf(path).Skip(1)]);

    /// <summary>A name as it stands in paths.</summary>
    internal static string Shown(string name) => name.Replace('\\', '_').Replace('/', '_');

    /// <param name="path">Of the device or of anything on it.</param>
    internal static DeviceFiles Open(string path, CancellationToken ct) => new(path, isBrief: false, ct);

    /// <summary>For a few questions, one after the other. While files are copied to the device, each would have to wait for another file otherwise.</summary>
    private static DeviceFiles OpenBriefly(string path, CancellationToken ct) => new(path, isBrief: true, ct);

    public void Dispose() => Connection.Dispose();

    internal List<DeviceEntry> List(string? directory)
    {
        var entries = new List<DeviceEntry>();
        foreach (DeviceEntry entry in Connection.List(directory))
        {
            Token.ThrowIfCancellationRequested();
            entries.Add(entry);
        }
        return directory is null ? Numbered(entries) : entries;
    }

    /// <summary>
    /// A camera can call both of its cards the same. Then all of these get a number, also the first one: when a card is taken out, its path must not lead to the other one.
    /// </summary>
    private static List<DeviceEntry> Numbered(List<DeviceEntry> storages)
    {
        var taken = storages.Select(s => Shown(s.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var several = storages.GroupBy(s => Shown(s.Name), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return storages.ConvertAll(s =>
        {
            string name = Shown(s.Name);
            if (!several.Contains(name)) return s;
            int number = 1;
            while (!taken.Add($"{name} ({number})")) number++;
            return s with { Name = $"{name} ({number})" };
        });
    }

    /// <summary>The contents of a directory by its path, or the storages of the device itself.</summary>
    internal List<DeviceEntry> ListAt(string path)
    {
        DeviceEntry? directory = Find(path);
        if (!IsDevice(path) && directory is not { IsDirectory: true }) throw new DirectoryNotFoundException("Not found: " + path);
        List<DeviceEntry> entries = List(directory?.Id);
        return IsDevice(path) && entries.Count == 0 ? throw ShowsNothing(path) : entries;
    }

    private static DirectoryNotFoundException ShowsNothing(string path) =>
        new($"{NamesOf(path)[0]} shows no files.\n\nIf it is a phone, unlock it and choose \"File transfer\" as the use of the USB cable.");

    /// <summary>What has a name among these entries, or null. Upper and lower case decide when there are several.</summary>
    internal static DeviceEntry? Pick(IReadOnlyCollection<DeviceEntry> entries, string name)
    {
        var same = entries.Where(e => Shown(e.Name).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (same.Count > 1 && same.FindAll(e => Shown(e.Name) == name) is [var exact]) return exact;
        return same.Count > 1 ? throw new IOException($"The device has this name several times, and nobody can tell which one is meant: {name}") : same.FirstOrDefault();
    }

    /// <summary>Null when it is not there.</summary>
    internal DeviceEntry? Find(string path) => Find(path, List);

    private DeviceEntry? Find(string path, Func<string?, List<DeviceEntry>> list)
    {
        DeviceEntry? entry = null;
        foreach (string name in NamesOf(path).Skip(1))
            if (entry is { IsDirectory: false } || (entry = Pick(list(entry?.Id), name)) is null) return null;
        return entry;
    }

    /// <summary>By id, the directories that lead to files that were looked for.</summary>
    private readonly Dictionary<string, List<DeviceEntry>> _read = [];

    /// <summary>For many files in one directory, which takes long to read. It is only read again when something is missing there, so what is found can have changed since.</summary>
    internal DeviceEntry? FindAmongRead(string path)
    {
        DeviceEntry? entry = null;
        try { return entry = Find(path, id => _read.TryGetValue(id ?? "", out List<DeviceEntry>? known) ? known : _read[id ?? ""] = List(id)); }
        finally { if (entry is null) _read.Clear(); }
    }

    /// <summary>Null only when its directory is there without it. A phone that is still locked shows nothing at all, which does not mean that something is gone.</summary>
    internal DeviceEntry? FindUnlessGone(string path)
    {
        string directory = PathUtil.Parent(path)!;
        return FindAmongRead(path) ?? (FindAmongRead(directory) is null ? throw new DirectoryNotFoundException("Not found: " + directory) : null);
    }

    /// <summary>False when nothing can be done over this connection any more, for example because the cable was pulled out. That stays so when the device comes back.</summary>
    internal bool IsAlive
    {
        get
        {
            try { _ = Connection.Name; }
            catch (IOException) { return false; }
            return true;
        }
    }

    /// <summary>Makes a directory and those above it, as far as they are missing.</summary>
    /// <returns>The id of the directory.</returns>
    internal string MakeDirectories(string path)
    {
        string[] names = NamesOf(path);
        string? id = null;
        for (int i = 1; i < names.Length; i++)
        {
            DeviceEntry? entry = Pick(List(id), names[i]);
            if (entry is { IsDirectory: false }) throw new IOException($"A file with the name of the directory exists: {path}");
            if (entry is null && i == 1) throw new DirectoryNotFoundException($"The device has no storage of this name: {names[i]}");
            id = entry?.Id ?? Connection.MakeDirectory(id!, names[i]);
        }
        return id ?? throw new IOException("Nothing can be put beside the storages of a device. Open one of them first.");
    }

    internal static FileItem ItemOf(DeviceEntry entry, string directory) => new()
    {
        Name = Shown(entry.Name),
        FullPath = PathUtil.Combine(directory, Shown(entry.Name)),
        InnerPath = PathUtil.Combine(directory, Shown(entry.Name))[Root.Length..],
        Length = entry.Size,
        ModifiedUtcTicks = entry.Modified?.Ticks ?? 0,
        Attributes = (entry.IsDirectory ? FileAttributes.Directory : 0) | (entry.IsHidden ? FileAttributes.Hidden : 0) | (entry.IsProtected ? FileAttributes.ReadOnly : 0),
    };

    internal static Listing List(string path, CancellationToken ct)
    {
        using DeviceFiles device = OpenBriefly(path, ct);
        var clock = Stopwatch.StartNew();
        string[] names = NamesOf(path);
        path = device.Full(path);
        DeviceEntry? directory = device.Find(path);
        if (names.Length > 1 && directory is not { IsDirectory: true }) throw new DirectoryNotFoundException("Not found: " + path);
        var items = device.List(directory?.Id).ConvertAll(e => ItemOf(e, path));
        if (names.Length == 1 && items.Count == 0) throw ShowsNothing(path);
        items.Add(FileItem.Parent(PathUtil.Parent(path)!, directory?.Modified?.Ticks ?? 0, 0));
        return new Listing(path, LocationKind.Device, items) { FreeSpace = names.Length > 1 ? device.FreeSpace(path) : null, Took = clock.ElapsedMilliseconds };
    }

    /// <summary>Something that a search has found. The name says where it is, from the device on.</summary>
    public static FileItem Found(FileItem item) => new()
    {
        Name = item.InnerPath!, FullPath = item.FullPath, InnerPath = item.InnerPath, Length = item.Length, ModifiedUtcTicks = item.ModifiedUtcTicks, Attributes = item.Attributes,
    };

    /// <summary>Looks at what a search has found once more, and leaves out what is gone. Every directory is read once.</summary>
    public static List<FileItem> Renew(IReadOnlyList<FileItem> found, CancellationToken ct)
    {
        if (found.Count == 0) return [];
        using DeviceFiles device = Open(found[0].FullPath, ct);
        var read = new Dictionary<string, List<DeviceEntry>>();
        var items = new List<FileItem>();
        foreach (FileItem item in found)
        {
            ct.ThrowIfCancellationRequested();
            if (device.Find(item.FullPath, Known) is { } entry) items.Add(Found(ItemOf(entry, PathUtil.Parent(item.FullPath)!)));
            // A phone that is locked shows nothing at all, which does not mean that everything is gone.
            else if (Pick(Known(null), NamesOf(item.FullPath)[1]) is null) throw new IOException($"The storage is not there at the moment: {item.FullPath}");
        }
        return items;

        List<DeviceEntry> Known(string? id) => read.TryGetValue(id ?? "", out List<DeviceEntry>? known) ? known : read[id ?? ""] = device.List(id);
    }

    /// <summary>Free bytes on the storage of a path. Null when that is not known, which stops nothing.</summary>
    internal long? FreeSpace(string path)
    {
        try { return Find(string.Join('\\', [_path, NamesOf(path)[1]])) is { } storage ? Connection.FreeSpace(storage.Id) : null; }
        catch (IOException) { return null; }
    }

    /// <summary>A device without storages, such as a locked phone, counts as none.</summary>
    public static bool IsDirectory(string path, CancellationToken ct)
    {
        try
        {
            using DeviceFiles device = OpenBriefly(path, ct);
            return IsDevice(path) ? device.List(null).Count > 0 : device.Find(path) is { IsDirectory: true };
        }
        catch (IOException) { return false; }
    }

    /// <summary>Total size and counts of what is below a directory.</summary>
    internal static (long Bytes, int Files, int Directories) Measure(string path, CancellationToken ct)
    {
        using DeviceFiles device = Open(path, ct);
        DeviceEntry? top = device.Find(path);
        if (!IsDevice(path) && top is not { IsDirectory: true }) throw new DirectoryNotFoundException("Not found: " + path);
        var sum = (Bytes: 0L, Files: 0, Directories: 0);
        var pending = new Stack<(string? Id, int Depth)>([(top?.Id, 0)]);
        while (pending.TryPop(out var next))
            foreach (DeviceEntry entry in device.List(next.Id))
            {
                if (!entry.IsDirectory) { sum = (sum.Bytes + entry.Size, sum.Files + 1, sum.Directories); continue; }
                sum.Directories++;
                if (next.Depth < MaxDepth) pending.Push((entry.Id, next.Depth + 1));
            }
        return sum;
    }

    /// <summary>Makes new directories in one that is there. A name can hold several, one below the other.</summary>
    public static void MakeDirectories(string directory, IReadOnlyList<string> names, CancellationToken ct = default)
    {
        using DeviceFiles device = OpenBriefly(directory, ct);
        foreach (string name in names)
        {
            if (!name.Split('\\').All(PathUtil.IsValidName)) throw new IOException($"\"{name}\" is not a valid name.");
            string path = PathUtil.Combine(directory, name);
            if (device.Find(path) is not null) throw new IOException($"\"{name}\" already exists.");
            device.MakeDirectories(path);
        }
    }
}
