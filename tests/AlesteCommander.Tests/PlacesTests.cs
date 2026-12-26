using System.IO;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AlesteCommander.Core.Files;
using AlesteCommander.Dialogs;
using AlesteCommander.Native;
using AlesteCommander.Panels;
using Microsoft.Win32;

namespace AlesteCommander.Tests;

public class PlacesTests
{
    /// <summary>Puts a file into a recycle bin of the test, as Windows does.</summary>
    internal static string Deleted(TempDirectory temp, string id, string path, string text, DateTime when, int version = 2)
    {
        string bin = temp["bin"], stored = Path.Combine(bin, "$R" + id + Path.GetExtension(path));
        Directory.CreateDirectory(bin);
        File.WriteAllText(stored, text);
        File.WriteAllBytes(Path.Combine(bin, "$I" + id + Path.GetExtension(path)), Info(path, text.Length, when, version));
        return stored;
    }

    internal static byte[] Info(string path, long size, DateTime when, int version = 2)
    {
        byte[] name = Encoding.Unicode.GetBytes(path + "\0");
        if (version == 1) Array.Resize(ref name, 520);
        return [.. BitConverter.GetBytes((long)version), .. BitConverter.GetBytes(size), .. BitConverter.GetBytes(when.ToFileTimeUtc()), .. version == 1 ? [] : BitConverter.GetBytes(path.Length + 1), .. name];
    }

    [Fact]
    public void Places_have_paths_that_no_computer_can_have()
    {
        foreach (string place in new[] { Places.Network, Places.RecycleBin, Places.ThisPc, Places.Uninstaller })
        {
            Assert.Equal((place, @"\\"), (PathUtil.Normalize(place + "\\"), PathUtil.Parent(place)));
            Assert.Equal(place, PathUtil.FromInput($" \"{place}\" ", @"c:\x"));
            Assert.Equal(@"\\" + "<" + Places.NameOf(place) + ">", place);
            Assert.Equal(Places.NameOf(place), Places.EntryTo(place, @"\\"));
            Assert.False(NetworkPlaces.Remember([place]));
        }
        Assert.Null(Places.NameOf(@"\\"));
        Assert.Null(Places.NameOf(@"\\pc\<x>"));
        Assert.Equal((Places.Network, @"\\", Places.Linux), (PathUtil.Parent(@"\\pc"), PathUtil.Parent(Places.Linux), PathUtil.Parent(Places.Linux + @"\Debian")));
        Assert.Equal(("pc", "Network", "Linux"), (Places.EntryTo(@"\\pc\share\x", Places.Network), Places.EntryTo(@"\\pc\share", @"\\"), Places.EntryTo(@"\\wsl$\Debian", @"\\")));
        Assert.Null(Places.EntryTo(@"c:\x", @"\\") ?? Places.EntryTo(@"\\pc\share\x", @"\\pc\share") ?? Places.EntryTo(@"\\", Places.Network));
        Assert.False(NetworkPlaces.Remember([@"\\wsl.localhost\Debian"]));
    }

    [Fact]
    public void The_start_page_leads_to_all_places()
    {
        Listing start = ListingService.List(@"\\");
        Assert.Equal((@"\\", LocationKind.Server), (start.Path, start.Kind));
        Assert.Equal(["Network", "Recycle Bin", "This PC", "Uninstaller"], start.Items.Select(i => i.Name).Where(n => n != "Linux").Order());
        Assert.All(start.Items, i => Assert.True(i.IsDirectory && i.Icon!.StartsWith("shell:")));

        Listing pc = ListingService.List(Places.ThisPc);
        string system = Path.GetPathRoot(Environment.SystemDirectory)!;
        Assert.StartsWith(system[..2], pc.Items.Single(i => i.FullPath == system).Name);
        Assert.Equal(@"\\", pc.Items.Single(i => i.IsParent).FullPath);
        Assert.Throws<DirectoryNotFoundException>(() => ListingService.List(@"\\<Nothing>"));
    }

    [Fact]
    public void A_drive_tells_whether_it_can_be_opened()
    {
        var system = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
        Assert.Equal((DriveState.Ready, system.VolumeLabel), Drives.Look(system));
        char free = Enumerable.Range('A', 26).Select(c => (char)c).Last(c => Drives.Target(c) is null);
        Assert.Equal((DriveState.Away, ""), Drives.Look(new DriveInfo(free.ToString())));
        Assert.Equal("not available", Drives.Describe(DriveState.Away, ""));
        Assert.Equal("locked by BitLocker", Drives.Describe(DriveState.Locked, ""));
        Assert.True(Drives.IsLocked(NativeFind.IoError(unchecked((int)0x80310000), @"j:\")));
    }

    [Fact]
    public void The_recycle_bin_tells_the_old_paths()
    {
        using var temp = new TempDirectory();
        var when = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        string stored = Deleted(temp, "AAAAAA", @"c:\docs\Bücher и книги.txt", "hello", when);
        Deleted(temp, "BBBBBB", @"c:\old.txt", "x", when, version: 1);
        File.SetAttributes(stored, FileAttributes.Hidden);
        // A directory, whose size only Windows knows.
        Directory.CreateDirectory(temp[@"bin\$RCCCCCC"]);
        File.WriteAllBytes(temp[@"bin\$ICCCCCC"], Info(@"c:\docs\sub.dir", 5000, when));
        // Halves without each other, damaged ones, and other files.
        File.WriteAllBytes(temp[@"bin\$IDDDDDD.txt"], Info(@"c:\gone.txt", 1, when));
        File.WriteAllText(temp[@"bin\$REEEEEE.txt"], "no path");
        File.WriteAllText(temp[@"bin\$RFFFFFF.txt"], "x");
        File.WriteAllText(temp[@"bin\$IFFFFFF.txt"], "damaged, but long enough for the numbers at the beginning");
        File.WriteAllText(temp[@"bin\desktop.ini"], "");

        var items = RecycleBin.Read(temp["bin"], default).OrderBy(i => i.Name).ToList();
        Assert.Equal([@"c:\docs\Bücher и книги.txt", @"c:\docs\sub.dir", @"c:\old.txt"], items.Select(i => i.Name));
        Assert.Equal((stored, 5, when.Ticks, "txt", false), (items[0].FullPath, items[0].Length, items[0].ModifiedUtcTicks, items[0].Extension, items[0].IsHidden));
        Assert.Equal((true, 5000), (items[1].IsDirectory, items[1].CalculatedSize));
        Assert.Empty(RecycleBin.Read(temp["none"], default));

        // The letter of an external drive can be another one today. What lies in its bin goes back to it.
        Deleted(temp, "GGGGGG", @"1:\docs\moved.txt", "x", when);
        Assert.Contains(RecycleBin.Read(temp["bin"], default), i => i.Name == temp["bin"][..1] + @":\docs\moved.txt");

        // Only what is gone is forgotten.
        File.Delete(items[2].FullPath);
        RecycleBin.Forget(items);
        Assert.True(File.Exists(temp[@"bin\$IAAAAAA.txt"]) && File.Exists(temp[@"bin\$ICCCCCC"]));
        Assert.False(File.Exists(temp[@"bin\$IBBBBBB.txt"]));
    }

    /// <summary>A letter that stands for a directory of the drive leads to the same drive, as a directory in which it is mounted does.</summary>
    [Fact]
    public void An_old_path_that_still_leads_to_the_drive_stays()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp["docs"]);
        string? letter = Enumerable.Range('G', 20).Select(c => $"{(char)c}:").FirstOrDefault(d => !Environment.GetLogicalDrives().Contains(d + "\\"));
        if (letter is null) return;
        char drive = temp["docs"][0], elsewhere = drive is 'x' or 'X' ? 'Y' : 'X';
        string OnDrive(char bin, string path) => RecycleBin.OnDrive(bin, path, new());
        Assert.Equal($@"{drive}:\docs\a.txt", OnDrive(drive, letter + @"\docs\a.txt"));
        void Subst(string arguments) { using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("subst.exe", arguments) { CreateNoWindow = true })!; process.WaitForExit(); }
        Subst($"{letter} \"{temp["docs"]}\"");
        try
        {
            Assert.Equal(letter + @"\gone\a.txt", OnDrive(drive, letter + @"\gone\a.txt"));
            Assert.Equal(elsewhere + @":\gone\a.txt", OnDrive(elsewhere, letter + @"\gone\a.txt"));
        }
        finally { Subst($"{letter} /d"); }
        // A made-up entry on another drive cannot choose a directory of this one.
        Assert.Equal(elsewhere + temp["docs"][1..] + @"\a.txt", OnDrive(elsewhere, temp["docs"] + @"\a.txt"));
    }

    [Fact]
    public void A_made_up_entry_of_the_bin_does_no_harm()
    {
        byte[] good = Info(@"c:\a.txt", 1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(@"c:\a.txt", RecycleBin.Parse(good)?.Path);
        for (int length = 0; length < good.Length; length++) _ = RecycleBin.Parse(good.AsSpan(0, length));
        Assert.Null(RecycleBin.Parse(Info(@"..\a.txt", 1, DateTime.UtcNow)));
        Assert.Null(RecycleBin.Parse(Info(@"c:\a.txt", 1, DateTime.UtcNow, version: 3)));
        byte[] late = [.. good];
        BitConverter.GetBytes(long.MaxValue).CopyTo(late, 16);
        Assert.Equal(DateTime.MaxValue.Ticks, RecycleBin.Parse(late)?.DeletedUtcTicks);
    }

    [Fact]
    public void Programs_are_listed_as_in_the_settings_of_windows()
    {
        string name = @"Software\AlesteCommander.Tests." + Guid.NewGuid().ToString("N");
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(name);
        try
        {
            FileItem? Read() => InstalledPrograms.Read(key, @"\\<Uninstaller>\x");
            key.SetValue("DisplayName", "Tool 3.12");
            Assert.Null(Read()); // it cannot be uninstalled
            key.SetValue("UninstallString", @"C:\Tool\un.exe /x");
            Assert.Equal(DateTime.Today, Read()!.Modified.Date);
            key.SetValue("EstimatedSize", unchecked((int)3_000_000_000));
            key.SetValue("InstallDate", "20260506");
            key.SetValue("DisplayVersion", "3.12.1");
            FileItem item = Read()!;
            Assert.Equal(("Tool 3.12", "Tool 3.12", "", 3_000_000_000L * 1024, new DateTime(2026, 5, 6)), (item.Name, item.BaseName, item.Extension, item.Length, item.Modified));
            Assert.Equal("Version: 3.12.1\nUninstaller: C:\\Tool\\un.exe /x", item.Program!.Details);
            key.SetValue("SystemComponent", 1);
            Assert.Null(Read());

            // An entry that may not be read does not hide the others.
            using RegistryKey first = key.CreateSubKey("1"), locked = key.CreateSubKey("2"), last = key.CreateSubKey("3");
            foreach (RegistryKey one in new[] { first, locked, last }) { one.SetValue("DisplayName", one.Name[^1..]); one.SetValue("UninstallString", "MsiExec.exe /I{01234567-89AB-CDEF-0123-456789ABCDEF}"); }
            RegistrySecurity open = locked.GetAccessControl(), closed = locked.GetAccessControl();
            closed.AddAccessRule(new RegistryAccessRule(WindowsIdentity.GetCurrent().User!, RegistryRights.QueryValues, AccessControlType.Deny));
            locked.SetAccessControl(closed);
            try
            {
                Assert.Throws<System.Security.SecurityException>(() => key.OpenSubKey("2"));
                Assert.Equal(["1", "3"], InstalledPrograms.Of(key, "x", default).Select(i => i.Name));
                Assert.All(InstalledPrograms.Of(key, "x", default), i => Assert.Equal("MsiExec.exe /X{01234567-89AB-CDEF-0123-456789ABCDEF}", i.Program!.Command));
            }
            finally { locked.SetAccessControl(open); }
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(name); }
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\T\\un.exe\" /a \"b c\"", @"C:\Program Files\T\un.exe", "/a \"b c\"")]
    [InlineData(@"C:\Program Files\T\un.exe /a b", @"C:\Program Files\T\un.exe", "/a b")]
    [InlineData(@"C:\Program Files\T\un.exe", @"C:\Program Files\T\un.exe", "")]
    [InlineData(@"MsiExec.exe /X{0123}", "MsiExec.exe", "/X{0123}")]
    [InlineData(@"C:\gone\un.exe /a", @"C:\gone\un.exe", "/a")]
    [InlineData(@"C:\Program Files\Old Tool\un.exe /a b.exe", @"C:\Program Files\Old Tool\un.exe", "/a b.exe")]
    [InlineData(@"C:\Program Files\Old Tool\un", @"C:\Program Files\Old Tool\un", "")]
    [InlineData(@"rundll32.exe C:\Program Files\x.dll,Remove", "rundll32.exe", @"C:\Program Files\x.dll,Remove")]
    public void Uninstall_commands_are_divided(string command, string file, string arguments) =>
        Assert.Equal((file, arguments), InstalledPrograms.Split(command, p => p is @"C:\Program Files\T\un.exe" or "MsiExec.exe /X{0123}"));

    [Theory]
    [InlineData("MsiExec.exe /I{01234567-89AB-cdef-0123-456789ABCDEF}", "MsiExec.exe /X{01234567-89AB-cdef-0123-456789ABCDEF}")]
    [InlineData("\"C:\\Windows\\System32\\msiexec\" -i \"{01234567-89AB-CDEF-0123-456789ABCDEF}\" /qb", "\"C:\\Windows\\System32\\msiexec\" /X\"{01234567-89AB-CDEF-0123-456789ABCDEF}\" /qb")]
    [InlineData("MsiExec.exe /package {01234567-89AB-CDEF-0123-456789ABCDEF}", "MsiExec.exe /X{01234567-89AB-CDEF-0123-456789ABCDEF}")]
    [InlineData("MsiExec.exe /X{01234567-89AB-CDEF-0123-456789ABCDEF}", null)]
    [InlineData(@"msiexec /i C:\setup\x.msi REMOVE=ALL", null)]
    [InlineData(@"C:\Tool\un.exe /I{01234567-89AB-CDEF-0123-456789ABCDEF}", null)]
    public void Packages_of_windows_installer_are_removed_and_not_repaired(string command, string? expected) => Assert.Equal(expected ?? command, InstalledPrograms.Removing(command));

    [Fact]
    public void Archives_get_the_icon_of_a_registered_program()
    {
        string name = @"Software\AlesteCommander.Tests." + Guid.NewGuid().ToString("N");
        using RegistryKey classes = Registry.CurrentUser.CreateSubKey(name);
        try
        {
            void Set(string key, string value) { using RegistryKey made = classes.CreateSubKey(key); made.SetValue("", value); }
            Assert.Empty(IconCache.RegisteredIcons(classes, ".x"));
            Set(".x", "Packer");
            Set(@"Packer\DefaultIcon", @"C:\Packer\p.exe,-3");
            foreach (string other in new[] { "Folder", "Own", "None" }) using (RegistryKey others = classes.CreateSubKey(@".x\OpenWithProgids")) others.SetValue(other, "");
            Set(@"Folder\DefaultIcon", @"C:\a,b\folder.dll");
            Set(@"Own\DefaultIcon", "%1");
            Assert.Equal([@"C:\Packer\p.exe,-3", @"C:\a,b\folder.dll,0"], IconCache.RegisteredIcons(classes, ".x"));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(name); }
    }

    [Theory]
    [InlineData("10.9.0.2>100.90.0.1", "Tunnel 192.168.1.9")] // through the VPN
    [InlineData("10.9.0.2>100.90.0.1 fd00::5>fd00::9", "")] // an older direct connection is still there
    [InlineData("192.168.1.5>192.168.1.9", "")] // direct
    [InlineData("10.9.0.2>100.90.0.7", "")] // that is another computer
    [InlineData("", "")]
    public void Files_that_come_through_a_VPN_from_the_own_network_are_noticed(string connections, string expected)
    {
        Detour.Adapter[] adapters = [new("Tunnel", true, [(IPAddress.Parse("10.9.0.2"), 32)]), new("Ethernet", false, [(IPAddress.Parse("fd00::5"), 64), (IPAddress.Parse("192.168.1.5"), 24)])];
        var open = connections.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(c => c.Split('>')).Select(c => (IPAddress.Parse(c[0]), IPAddress.Parse(c[1]))).ToList();
        var asked = new List<string>();
        string Find(params string[] near)
        {
            DetourFinding? found = Detour.Find("nas", adapters, open, name => { asked.Add(name); return [.. (name == "nas" ? ["100.90.0.1"] : near).Select(IPAddress.Parse)]; });
            return found is null ? "" : $"{found.Vpn} {found.Direct}";
        }
        Assert.Equal(expected, Find("fd00::9", "192.168.1.9"));
        Assert.Equal(connections.Contains("10.9.0.2"), asked.Count > 0); // without a VPN nobody is asked
        Assert.Equal("", Find()); // not in the own network
        Assert.Equal("", Find("192.168.7.9")); // nor there
    }

    [Fact]
    public void Only_simple_names_of_computers_are_looked_for_in_the_own_network()
    {
        var asked = new List<string>();
        Func<string, DetourFinding?> before = Detour.Source;
        try
        {
            Detour.Source = name => { asked.Add(name); return null; };
            foreach (string path in new[] { @"\\nas\media\x", @"\\server.example.com\x", @"\\192.168.1.9\x", @"\\<Recycle Bin>", @"\\", @"C:\", "" }) Detour.Of(path);
        }
        finally { Detour.Source = before; }
        Assert.Equal(["nas"], asked);
    }
}

[Collection("ui")]
public sealed class PlacesWindowTests(UiThread ui) : IDisposable
{
    private readonly Func<IEnumerable<string>> _folders = RecycleBin.Folders;
    private readonly Func<CancellationToken, IEnumerable<FileItem>> _source = InstalledPrograms.Source;

    private readonly Func<string, DetourFinding?> _detours = Detour.Source;

    public void Dispose() => (RecycleBin.Folders, InstalledPrograms.Source, Detour.Source) = (_folders, _source, _detours);

    private static async Task Open(TestWindow test, string path) => Assert.True(await test.Main.Left_.NavigateAsync(path));

    private static async Task Answer(string button, string expected)
    {
        MessageDialog dialog = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(dialog), t => t.Text.Contains(expected));
        await Ui.Click(dialog, button);
        await Ui.Until(() => !System.Windows.Application.Current.Windows.OfType<MessageDialog>().Any(), "the closed question");
    }

    [Fact]
    public Task The_panel_says_that_files_come_through_a_VPN() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        if (test.Temp.Network("") is not { } share) return; // no administrative share
        DetourFinding? found = new("localhost", "Tailscale", IPAddress.Parse("192.168.1.9"));
        Detour.Source = _ => found;
        TextBlock hint = test.Main.Left_.DetourText;
        Assert.False(hint.IsVisible);
        await Open(test, share);
        await Ui.Until(() => hint.IsVisible, "the hint");
        Assert.Equal("localhost comes through Tailscale, which can be slow", hint.Text.Trim());
        Assert.Contains("192.168.1.9", (string)hint.ToolTip);
        Assert.False(test.Main.Right_.DetourText.IsVisible);
        await Ui.Shot(test.Main, "detour");
        found = null; // the user has disconnected it
        await test.Press("Ctrl+R");
        await Ui.Until(() => !hint.IsVisible, "the end of the hint");
        found = new("localhost", "Tailscale", IPAddress.Parse("192.168.1.9"));
        await test.Press("Ctrl+R");
        await Ui.Until(() => hint.IsVisible, "the hint again");
        await Open(test, test.Temp["left"]);
        await Ui.Until(() => !hint.IsVisible, "no hint on a local drive");
    });

    [Fact]
    public Task The_start_page_opens_places_and_the_way_back_ends_on_them() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        RecycleBin.Folders = () => [];
        FilePanel panel = test.Main.Left_;
        Assert.Equal(test.Temp["left"], test.Main.Title);
        panel.OpenDrive(PathUtil.NetworkRoot);
        await Ui.Until(() => panel.Tab.Path == @"\\", "the start page");
        Assert.Equal((@"\\", @"\\"), (test.Main.Title, panel.Tab.Title));
        await Task.Delay(300); // the icons
        await Ui.Shot(test.Main, "start-page");
        foreach (string name in new[] { "Network", "This PC", "Recycle Bin" })
        {
            panel.SelectName(name);
            test.Key(Key.Enter);
            await Ui.Until(() => panel.Tab.Shown == name, name);
            Assert.Equal((name, name), (test.Main.Title, panel.Tab.Title));
            Assert.Contains(name, Ui.All<TextBlock>(panel.PathSegments).Select(t => t.Text));
            if (name == "This PC") await Ui.Shot(test.Main, "this-pc");
            test.Key(Key.Back);
            await Ui.Until(() => panel.Tab.Path == @"\\", "the start page again");
            Assert.Equal(name, panel.Current?.Name);
        }
        // Its entries are no files.
        foreach (string command in new[] { "cm_MakeDir", "cm_Delete", "cm_MultiRename", "cm_View", "cm_FileProperties", "cm_FlatView" })
        {
            await Ui.Post(() => _ = test.Main.RunCommandAsync(command));
            await Answer("OK", "Open one of the entries first");
        }
        // Nor is it a directory: a command that is typed here would run in another one.
        Assert.Null(panel.Context().Directory);
        await Open(test, Places.RecycleBin);
        TextBox line = test.Main.CommandLine;
        line.Text = "echo x>made.txt";
        await Ui.Post(() => test.Key(Key.Enter));
        await Answer("OK", "\"Recycle Bin\" is no directory in which a command could run");
        Assert.Equal(("echo x>made.txt", ""), (line.Text, test.Main.ConsoleText.Text));
        line.Text = "cd ..";
        test.Key(Key.Enter);
        await Ui.Until(() => panel.Tab.Path == @"\\", "cd in a list");
        line.Text = "cd " + test.Temp["left"];
        test.Key(Key.Enter);
        await Ui.Until(() => panel.Tab.Path == test.Temp["left"], "cd out of a list");
        await Open(test, Places.ThisPc);
        await Ui.Until(() => Environment.GetLogicalDrives().All(d => AlesteCommander.Native.IconCache.GetDrive(d) is not null), "the icons of all drives");
        // Files cannot be copied there.
        test.Main.SetActive(test.Main.Right_);
        test.Temp.File(@"right\a.txt", "a");
        await test.Main.Right_.RefreshAsync();
        test.Main.Right_.SelectName("a.txt");
        await test.Press("F5");
        await Answer("OK", "cannot be put into the other panel: This PC");
    });

    [Fact]
    public Task Drives_that_are_not_available_are_faded() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        MainWindow main = test.Main;
        string root = Drives.All()[0].Name;
        var (state, label) = (DriveState.Away, "");
        main.LookAtDrive = d => d.Name == root ? (state, label) : (DriveState.Ready, "Data");
        Button First(FilePanel panel) => panel.DriveBar.Children.OfType<Button>().First();
        bool IsFaded(FilePanel panel) => ((StackPanel)First(panel).Content).Opacity < 1;
        string letter = root.ToLowerInvariant();

        main.RefreshDrives();
        await Ui.Until(() => IsFaded(main.Left_) && IsFaded(main.Right_), "the faded drive");
        Assert.Equal(letter + "  not available", First(main.Left_).ToolTip);
        Assert.Equal(1, main.Left_.DriveBar.Children.OfType<Button>().Select(b => b.Content).OfType<StackPanel>().Count(c => c.Opacity < 1));
        await Ui.Shot(main, "drives");

        // The list of drives has it as well.
        await test.Press("Alt+F1");
        PickerDialog list = await Ui.Window<PickerDialog>();
        await Ui.Until(() => Ui.All<TextBlock>(list).Any(t => t.Inlines.OfType<System.Windows.Documents.Run>().Any(r => r.Text.Trim() == "not available")), "the drive in the list");
        Assert.Equal(1, Ui.All<Image>(list).Count(i => i.Opacity < 1));
        list.Close();

        // Opening it shows that there is a card by now, although nothing has told so.
        (state, label) = (DriveState.Ready, "Card");
        main.Left_.ListPlace = (path, _, _) => new Listing(path, LocationKind.Disk, []);
        main.Left_.OpenDrive(root);
        await Ui.Until(() => !IsFaded(main.Left_) && !IsFaded(main.Right_), "the drive with a card");
        await Ui.Until(() => First(main.Left_).ToolTip as string == letter + "  Card", "its name");

        // And the other way round.
        state = DriveState.Away;
        main.Left_.ListPlace = (_, _, _) => throw new IOException("There is no card.");
        main.Left_.OpenDrive(root);
        await Answer("There is no card.");
        await Ui.Until(() => IsFaded(main.Left_), "the drive without a card");

        // A locked one can be opened.
        state = DriveState.Locked;
        await test.Press("Ctrl+R");
        await Ui.Until(() => First(main.Left_).ToolTip as string == letter + "  locked by BitLocker", "the locked drive");
        Assert.False(IsFaded(main.Left_));

        static async Task Answer(string expected)
        {
            MessageDialog dialog = await Ui.Window<MessageDialog>();
            Assert.Contains(Ui.All<TextBlock>(dialog), t => t.Text.Contains(expected));
            await Ui.Click(dialog, "OK");
        }
    });

    [Fact]
    public Task The_right_button_opens_the_menu_of_a_drive() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        string root = Path.GetPathRoot(Environment.SystemDirectory)!;
        FilePanel left = test.Main.Left_, right = test.Main.Right_;
        var shown = new List<string>();
        string chosen = "";
        bool isHandled = false;
        ShellMenu.Instead = (paths, verb) => { shown.AddRange(paths); if (chosen.Length > 0) isHandled = verb(chosen); };
        try
        {
            await Ui.Until(() => right.DriveBar.Children.Count > 1, "the drives");
            void Click()
            {
                Button drive = right.DriveBar.Children.OfType<Button>().First(b => (b.ToolTip as string)?.StartsWith(root, StringComparison.OrdinalIgnoreCase) == true);
                drive.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right) { RoutedEvent = UIElement.MouseRightButtonUpEvent });
            }
            Assert.True(left.IsActive);
            Click();
            Assert.True(right.IsActive);
            Assert.Equal([root], shown);
            Assert.Equal(test.Temp["right"], right.Tab.Path);

            // Windows does what was chosen, but "Open" stays in this window.
            chosen = "properties";
            Click();
            Assert.False(isHandled);
            chosen = "open";
            Click();
            Assert.True(isHandled);
            await Ui.Until(() => PathUtil.Same(right.Tab.Path, root), "the opened drive");

            // The page with the drives has the same menu.
            chosen = "";
            shown.Clear();
            test.Main.SetActive(left);
            await Open(test, Places.ThisPc);
            left.SelectName(left.Tab.View.Single(i => i.FullPath == root).Name);
            await test.Main.RunCommandAsync("cm_ContextMenu");
            Assert.Equal([root], shown);
            Assert.Empty(System.Windows.Application.Current.Windows.OfType<MessageDialog>());
        }
        finally { ShellMenu.Instead = null; }
    });

    [Fact]
    public Task Deleted_files_are_restored_viewed_and_deleted_for_good() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        TempDirectory temp = test.Temp;
        RecycleBin.Folders = () => [temp["bin"]];
        var when = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        string one = temp[@"left\gone\one.txt"], two = temp[@"left\two.txt"], three = temp[@"left\three.txt"], four = temp[@"left\four.txt"];
        PlacesTests.Deleted(temp, "111111", one, "1", when);
        PlacesTests.Deleted(temp, "222222", two, "2", when);
        PlacesTests.Deleted(temp, "333333", three, "3", when);
        string stored = PlacesTests.Deleted(temp, "444444", four, "4", when);
        FilePanel panel = test.Main.Left_;
        await Open(test, Places.RecycleBin);
        Assert.Equal(new[] { one, two, three, four }.Order(), test.LeftNames.Order());
        Assert.Contains("Enter: restore", panel.Status.Text);
        await Ui.Shot(test.Main, "recycle-bin");

        // No other command may touch what lies in the bin.
        panel.SelectName(four);
        Assert.Empty(panel.SelectedOrCurrent());
        Assert.Null(panel.Context().Current);
        Assert.Empty(panel.Context().Files);
        foreach (string command in new[] { "cm_Copy", "cm_Rename", "cm_RenameOnly", "cm_Edit", "cm_CutToClipboard", "cm_CopyToClipboard", "cm_PackFiles", "cm_Wipe", "cm_MultiRename", "cm_SetFileProperties", "cm_CheckSumCalc", "cm_CheckSumVerify", "cm_EditComment", "cm_ShellExecute", "cm_FlatView" })
        {
            await Ui.Post(() => _ = test.Main.RunCommandAsync(command));
            await Answer("OK", "does not work here");
        }
        panel.BeginRename();
        Assert.NotEqual(System.Windows.Visibility.Visible, panel.RenameEdit.Visibility);
        Assert.True(File.Exists(stored));

        await test.Press("F3");
        ViewerWindow viewer = await Ui.Window<ViewerWindow>();
        Assert.Null(viewer.Delete);
        await Ui.Until(() => viewer.Title.StartsWith("four.txt"), "the old name in the title");
        viewer.Close();

        // Two are restored, one of them into a directory that is gone as well.
        panel.SelectName(one);
        panel.Mark(i => i.Name == one || i.Name == two, true);
        await Ui.Post(() => test.Key(Key.Enter));
        await Answer("Cancel", "Restore 2 items");
        Assert.False(File.Exists(two));
        await Ui.Post(() => test.Key(Key.Enter));
        await Answer("Restore", one);
        await Ui.Until(() => test.LeftNames.Length == 2, "the shorter list");
        Assert.Equal(("1", "2"), (File.ReadAllText(one), File.ReadAllText(two)));

        // Something else has the name now: that is a question like when moving.
        File.WriteAllText(three, "new");
        panel.SelectName(three);
        await Ui.Post(() => test.Key(Key.Enter));
        await Answer("Restore", three);
        await Ui.Click(await Ui.Window<ConflictDialog>(), "Skip");
        await Ui.Until(() => test.Main.Operations.Active.Count == 0, "the end");
        await Task.Delay(200);
        Assert.Equal(("new", 2), (File.ReadAllText(three), test.LeftNames.Length));

        panel.SelectName(four);
        await test.Press("F8");
        await Answer("Delete", "for good");
        await Ui.Until(() => test.LeftNames.Length == 1, "the deleted entry");
        Assert.Equal(["$I333333.txt", "$R333333.txt"], Directory.GetFiles(temp["bin"]).Select(Path.GetFileName).Order());
    });

    [Fact]
    public Task The_cursor_stays_on_one_of_several_versions_of_a_deleted_file() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        TempDirectory temp = test.Temp;
        RecycleBin.Folders = () => [temp["bin"]];
        string path = temp[@"left\report.txt"], monday = PlacesTests.Deleted(temp, "111111", path, "monday", new DateTime(2026, 5, 4, 12, 0, 0, DateTimeKind.Utc));
        string friday = PlacesTests.Deleted(temp, "222222", path, "on friday", new DateTime(2026, 5, 8, 12, 0, 0, DateTimeKind.Utc));
        FilePanel panel = test.Main.Left_;
        await Open(test, Places.RecycleBin);
        foreach (string stored in new[] { monday, friday })
        {
            panel.List.MoveCursor(panel.Tab.View.FindIndex(i => i.FullPath == stored));
            foreach (SortField field in new[] { SortField.Date, SortField.Date, SortField.Size, SortField.Size, SortField.Name })
            {
                panel.SortBy(field);
                Assert.Equal(stored, panel.Current?.FullPath);
            }
            await panel.RefreshAsync();
            Assert.Equal(stored, panel.Current?.FullPath);
        }
        // The question tells which one it is. When it is gone, the cursor goes to its neighbor and not in search of the name.
        Assert.Equal((path, path), (test.Main.NamesAsText(withPath: true), test.Main.NamesAsText(withPath: false)));
        await test.Press("F8");
        await Answer("Delete", "deleted " + Theme.Current.Settings.Behavior.DateText(panel.Current!));
        await Ui.Until(() => test.LeftNames.Length == 1, "the deleted version");
        Assert.Equal((true, false), (File.Exists(monday), File.Exists(friday)));
    });

    [Fact]
    public Task The_title_and_the_prompt_follow_the_tab() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(t => t.File(@"left\sub\a.txt", "a"));
        FilePanel panel = test.Main.Left_;
        string left = test.Temp["left"], sub = test.Temp[@"left\sub"];
        void Shows(string path) => Assert.Equal((path, path + ">"), (test.Main.Title, test.Main.CommandPrompt.Text));
        panel.NewTab(sub);
        Shows(sub);
        await Ui.Until(() => panel.Tab.Listing is not null, "the new tab");
        await test.Main.RunCommandAsync("cm_PrevTab");
        Shows(left);
        await test.Main.RunCommandAsync("cm_NextTab");
        Shows(sub);
        await panel.ShowResultsAsync([new FileItem { Name = "a.txt", FullPath = sub + @"\a.txt" }], left);
        Shows(left);
        // The other panel changes nothing.
        test.Main.Right_.NewTab(sub);
        Shows(left);
    });

    [Fact]
    public Task Phones_come_and_go_by_themselves() => ui.Run(async () =>
    {
        const int deviceChange = 0x219, somethingChanged = 7;
        using var phone = new FakePhone { IsConnected = false };
        phone.Add("DCIM/a.jpg", "a");
        await using TestWindow test = await TestWindow.OpenAsync();
        FilePanel panel = test.Main.Left_;
        void Tell() { for (int i = 0; i < 3; i++) SendMessageW(new System.Windows.Interop.WindowInteropHelper(test.Main).Handle, deviceChange, somethingChanged, 0); }
        await Open(test, Places.ThisPc);
        Assert.DoesNotContain(phone.Own, test.LeftNames);
        phone.IsConnected = true;
        Tell();
        await Ui.Until(() => test.LeftNames.Contains(phone.Own), "the phone");

        // Another use of the cable gives it another address.
        await Open(test, phone["DCIM"]);
        phone.Mode = "4ee5";
        phone.Add("DCIM/b.jpg", "b");
        Tell();
        await Ui.Until(() => test.LeftNames.Length == 2, "the same directory at the new address");
        phone.IsConnected = false;
        Tell();
        await Ui.Until(() => panel.Tab.Path == Places.ThisPc && !test.LeftNames.Contains(phone.Own), "the way back when it is gone");

        // Windows has not told yet that it is gone.
        phone.IsConnected = true;
        await panel.RefreshAsync();
        Assert.True(panel.SelectName(phone.Own!));
        phone.IsConnected = false;
        await Ui.Post(() => test.Key(Key.Enter));
        await Answer("OK", $"{phone.Own} is not connected.");
        await Ui.Until(() => !test.LeftNames.Contains(phone.Own), "the list without it");
    });

    [Fact]
    public void Other_entries_of_This_PC_stay_with_the_Explorer()
    {
        var usual = Places.ThisPcItems;
        Places.ThisPcItems = () => Task.FromResult<List<ShellFolder.Item>>([new("Cloud", "::{11111111-2222-3333-4444-555555555555}", false), new("c", @"C:\", true)]);
        try { Assert.Equal(["Cloud"], ListingService.List(Places.ThisPc).Items.Where(Places.IsForExplorer).Select(i => i.Name)); }
        finally { Places.ThisPcItems = usual; }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint w, nint l);

    [Fact]
    public Task Shares_are_measured_but_not_whole_drives() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        FilePanel panel = test.Main.Left_;
        var measured = new List<string>();
        panel.MeasureDirectory = (path, _) => { lock (measured) measured.Add(path); return (1234, 1, 0); };
        panel.ListPlace = (path, _, _) => new Listing(path, LocationKind.Server, [new FileItem { Name = "entry", FullPath = path == @"\\pc" ? @"\\pc\share" : @"C:\", Attributes = FileAttributes.Directory }, FileItem.Parent(@"\\", 0, 0)]);
        foreach (string place in new[] { Places.ThisPc, @"\\pc" })
        {
            await Open(test, place);
            panel.SelectName("entry");
            await panel.ToggleWithSizeAsync(false);
        }
        Assert.Equal([@"\\pc\share"], measured);
        Assert.Equal(1234, panel.Current?.CalculatedSize);
    });

    /// <summary>Whatever is installed on the PC, and also when Windows has no default program for the type.</summary>
    [Fact]
    public Task Archives_do_not_look_like_unknown_files() => ui.Run(async () =>
    {
        static byte[]? Pixels(string name)
        {
            if (IconCache.Get(new FileItem { Name = name, FullPath = @"c:\" + name }) is not BitmapSource icon) return null;
            var image = new FormatConvertedBitmap(icon, PixelFormats.Bgra32, null, 0);
            byte[] pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            return pixels;
        }
        string[] types = ["zip", "rar", "7z", "tar", "bz2", "xz", "zst", "cpio"];
        await using TestWindow test = await TestWindow.OpenAsync(t => { foreach (string type in types.Append("unknown")) t.File(@"left\a." + type); });
        await Ui.Until(() => Pixels("x") is not null, "the icon of unknown files");
        byte[] unknown = Pixels("x")!;
        foreach (string type in types) await Ui.Until(() => Pixels("a." + type) is { } icon && !icon.SequenceEqual(unknown), "the icon of ." + type);
        await Ui.Shot(test.Main, "archive-icons");
    });

    [Fact]
    public Task A_long_path_keeps_its_name() => ui.Run(() =>
    {
        var text = Theme.Current.ListText;
        const string path = @"C:\Users\somebody\Documents\2026\Bücher\one 😀 two";
        for (double width = text.Measure(path) + 1; width > 20; width -= 7)
        {
            string fit = text.FitPath(path, width);
            Assert.EndsWith("one 😀 two", fit);
            Assert.True(fit == "one 😀 two" || text.Measure(fit) <= width, fit);
        }
        Assert.Equal(path, text.FitPath(path, text.Measure(path)));
        Assert.StartsWith(@"C:\Users\", text.FitPath(path, text.Measure(path) - 20));
        Assert.Equal("a long name without directories", text.FitPath("a long name without directories", 20));
        string emoji = @"C:\😀😀😀😀😀😀\x";
        for (double width = text.Measure(emoji); width > 20; width -= 3) Assert.DoesNotContain("\uFFFD", System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(text.FitPath(emoji, width))));
        return Task.CompletedTask;
    });

    [Fact]
    public Task Programs_are_uninstalled_after_a_question() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        // Without parameters it does nothing and ends at once.
        string command = Path.Combine(Environment.SystemDirectory, "rundll32.exe");
        var programs = new List<string> { "Tool 1.5", "Other" };
        InstalledPrograms.Source = _ => programs.Select(n => new FileItem { Name = n, FullPath = Places.Uninstaller + "\\" + n, Icon = command, Program = new InstalledProgram(n, "1.5", "Somebody", "", command) }).ToList();
        FilePanel panel = test.Main.Left_;
        await Open(test, Places.Uninstaller);
        panel.SelectName("Tool 1.5");
        Assert.Equal("Tool 1.5", test.Main.NamesAsText(withPath: true));
        await test.Press("F3");
        await Answer("OK", "Publisher: Somebody");
        await test.Press("F5");
        await Answer("OK", "installed programs, not files");
        await Ui.Post(() => test.Key(Key.Enter));
        await Answer("Cancel", "Start the uninstaller of \"Tool 1.5\"?");
        Assert.Equal(2, test.LeftNames.Length);
        programs.RemoveAt(0);
        await test.Press("F8");
        await Answer("Uninstall", "Tool 1.5");
        await Ui.Until(() => test.LeftNames is ["Other"], "the list after the uninstaller has ended");
    });
}
