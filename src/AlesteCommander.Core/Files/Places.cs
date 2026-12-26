using System.IO;
using AlesteCommander.Core.Devices;
using Microsoft.Win32;

namespace AlesteCommander.Core.Files;

/// <summary>
/// The start page behind "\\" and the lists that open from it. Their paths look like those of computers, but with "&lt;" and "&gt;",
/// which no computer can have in its name. So they can be typed, saved with the tabs and put into the history like others.
/// </summary>
public static class Places
{
    public const string Network = @"\\<Network>", RecycleBin = @"\\<Recycle Bin>", ThisPc = @"\\<This PC>", Uninstaller = @"\\<Uninstaller>";

    /// <summary>
    /// Here Windows shows the files of the Linux distributions, but it does not list these like the shares of a computer. Windows 10 knows only the older name.
    /// </summary>
    public static readonly string Linux = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? @"\\wsl.localhost" : @"\\wsl$";

    private const int ThisPcFolder = 17;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    /// <summary>"Recycle Bin" for its path, and null for all paths that are none of these lists.</summary>
    public static string? NameOf(string path) => path.StartsWith(@"\\<", StringComparison.Ordinal) && path.EndsWith('>') && path.IndexOf('\\', 2) < 0 ? path[3..^1] : null;

    /// <summary>True where the entries only lead to other places, so that there are no files to work with, and none can be put there.</summary>
    public static bool IsPlace(string path) => PathUtil.IsNetwork(path) || NameOf(path) is not null || IsLinux(path);

    public static bool IsLinux(string path) => PathUtil.Same(path, @"\\wsl.localhost") || PathUtil.Same(path, @"\\wsl$");

    /// <summary>The entry that leads to where a panel was, so that it gets the cursor on the way up.</summary>
    public static string? EntryTo(string from, string path)
    {
        if (!PathUtil.IsUnc(from) || PathUtil.IsNetwork(from)) return null;
        string computer = from.Split('\\')[2];
        string? name = NameOf(@"\\" + computer) ?? (IsLinux(@"\\" + computer) ? "Linux" : null);
        if (PathUtil.IsNetwork(path)) return name ?? "Network";
        return name is null && PathUtil.Same(path, Network) ? computer : null;
    }

    /// <summary>Null for paths of real directories.</summary>
    internal static Listing? List(string path, CancellationToken ct)
    {
        if (PathUtil.IsNetwork(path)) return Start();
        if (IsLinux(path)) return Page(Linux, LocationKind.Server, Distributions().Select(name => Entry(name, PathUtil.Combine(Linux, name), LinuxIcon)));
        if (!path.StartsWith(@"\\<", StringComparison.Ordinal)) return null;
        if (PathUtil.Same(path, Network)) return NetworkPlaces.List();
        if (PathUtil.Same(path, RecycleBin)) return Files.RecycleBin.List(ct);
        if (PathUtil.Same(path, ThisPc)) return Page(ThisPc, LocationKind.Server, Drives().Concat(Devices()));
        if (PathUtil.Same(path, Uninstaller)) return InstalledPrograms.List(ct);
        if (DeviceFiles.IsPath(path)) return DeviceFiles.List(path, ct);
        throw new DirectoryNotFoundException("Not found: " + path);
    }

    internal static Listing Page(string path, LocationKind kind, IEnumerable<FileItem> items) => new(path, kind, [.. items, FileItem.Parent(PathUtil.NetworkRoot, 0, 0)]);

    private const string LinuxIcon = "shell:::{B2B4A4D1-2754-4140-A2EB-9A76D9D7CDC6}";

    private static Listing Start()
    {
        var items = new List<FileItem>
        {
            Entry("Network", Network, "shell:NetworkPlacesFolder"),
            Entry("Recycle Bin", RecycleBin, "shell:RecycleBinFolder"),
            Entry("This PC", ThisPc, "shell:MyComputerFolder"),
            Entry("Uninstaller", Uninstaller, "shell:::{7B81BE6A-CE2B-4676-A29E-EB907A5126C5}"),
        };
        if (Distributions().Count > 0) items.Add(Entry("Linux", Linux, LinuxIcon));
        return new Listing(PathUtil.NetworkRoot, LocationKind.Server, items);
    }

    private static FileItem Entry(string name, string path, string icon) => new() { Name = name, FullPath = path, Attributes = FileAttributes.Directory, Icon = icon };

    private static List<string> Distributions()
    {
        using RegistryKey? all = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
        var names = new List<string>();
        foreach (string id in all?.GetSubKeyNames() ?? [])
        {
            using RegistryKey? one = all!.OpenSubKey(id);
            if (one?.GetValue("DistributionName") is string { Length: > 0 } name) names.Add(name);
        }
        return names;
    }

    private static IEnumerable<FileItem> Drives()
    {
        // A drive that has to wake up first keeps its letter without a name.
        var asked = Files.Drives.All().Select(d => (Drive: d, Label: Task.Run(() => Label(d)))).ToList();
        Task.WaitAll([.. asked.Select(a => a.Label)], Patience);
        return asked.Select(a =>
        {
            var (label, isAway) = a.Label.IsCompletedSuccessfully ? a.Label.Result : ("", false);
            return new FileItem { Name = $"{a.Drive.Name[..2]}  {label}".TrimEnd(), FullPath = a.Drive.Name, Attributes = FileAttributes.Directory, Icon = a.Drive.Name, IsAway = isAway };
        });
    }

    private static (string Label, bool IsAway) Label(DriveInfo drive)
    {
        // The name of a network drive would have to come from the other computer.
        if (drive.DriveType == DriveType.Network) return (NetworkPlaces.TargetOf(drive.Name[..2]) ?? "Network drive", false);
        var (state, label) = Files.Drives.Look(drive);
        string kind = drive.DriveType switch { DriveType.CDRom => "CD or DVD", DriveType.Removable => "Removable drive", _ => "Local drive" };
        return state == DriveState.Ready ? (label.Length > 0 ? label : kind, false) : ($"{kind}, {Files.Drives.Describe(state, label)}", state == DriveState.Away);
    }

    /// <summary>The number that Windows gives its picture of a phone.</summary>
    private const string PhoneIcon = "stock:99";

    /// <summary>Phones and cameras, and what else programs have put there, which only the Explorer can open.</summary>
    private static IEnumerable<FileItem> Devices()
    {
        Task<List<ShellFolder.Item>> asked = ThisPcItems();
        var paired = DeviceList.Of(LinkPhones.Items()).Select(d => Entry(d.Name, PathUtil.Combine(ThisPc, d.Name), PhoneIcon));
        if (!asked.Wait(Patience)) return paired;
        return paired.Concat(DeviceList.Of(asked.Result).Select(d => Entry(d.Name, PathUtil.Combine(ThisPc, d.Name), d.ShellPath)))
            .Concat(asked.Result.Where(i => !i.IsFile && !DeviceList.IsOne(i)).Select(i => new FileItem { Name = i.Name, FullPath = i.Path, Icon = i.Path }));
    }

    /// <summary>What Windows shows under "This PC". Tests put their own phones here.</summary>
    internal static Func<Task<List<ShellFolder.Item>>> ThisPcItems { get; set; } = () => ShellFolder.ItemsAsync(ThisPcFolder);

    /// <summary>True for entries that have no path here.</summary>
    public static bool IsForExplorer(FileItem item) => item.FullPath.StartsWith("::", StringComparison.Ordinal);
}
