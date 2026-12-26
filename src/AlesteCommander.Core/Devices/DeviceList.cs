using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Devices;

/// <summary>
/// The phones and cameras that are connected. A phone gets another address whenever another use of the cable is chosen on it, and Windows changes its name as well.
/// So the names here belong to the serial number and stay the same as long as the program runs: a path never leads to another phone of the same kind.
/// </summary>
internal static class DeviceList
{
    /// <summary>What Windows puts at the end of the addresses of such devices. Other entries under "This PC" are only for the Explorer.</summary>
    internal const string Kind = "{6ac27878-a6fa-4155-ba85-f98f491d4f33}";
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The serial numbers for all names that were given so far, those from Windows as well. No other device gets one of them.</summary>
    private static readonly Dictionary<string, string> Owners = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>By address, what devices have told whose address has no serial number.</summary>
    private static readonly Dictionary<string, string> Serials = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>By serial number, where a device was last.</summary>
    private static readonly Dictionary<string, string> LastPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>By address, until when a device that has not answered is left in peace, because all others have to wait for it.</summary>
    private static readonly Dictionary<string, long> Silent = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long is waited for the names of devices, and for the list of them when it can be done without.</summary>
    internal static TimeSpan Patience { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Opens the device with an address. Tests give their own devices.</summary>
    internal static Func<string, CancellationToken, IDeviceConnection> Connect { get; set; } = (address, ct) => new PortableDevice(address, ct);

    private static IDeviceConnection Reach(string address, CancellationToken ct) => LinkPhones.IsOne(address) ? LinkPhones.Connect(address, ct) : Connect(address, ct);

    /// <param name="ShellPath">Its address with the beginning that only the Explorer knows.</param>
    internal sealed record Device(string Name, string ShellPath);

    // ::{…}\\\?\usb#vid_18d1&pid_4ee1#<serial number>#{…}
    private static string AddressOf(string shellPath) => shellPath[(shellPath.LastIndexOf(@"\\?\", StringComparison.Ordinal) is >= 0 and var start ? start : 0)..];

    internal static bool IsOne(ShellFolder.Item item) => !item.IsFile && item.Path.EndsWith(Kind, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// With "&amp;" in it, this is no serial number but one that Windows has made up, for example for a phone with USB debugging. It changes with the use of the cable, so the device is asked instead.
    /// </summary>
    private static string NumberIn(string shellPath) => shellPath.Split('#') is { Length: 4 } parts ? parts[2] : shellPath;
    private static bool HasSerial(string shellPath) => !NumberIn(shellPath).Contains('&');
    private static string Key(string shellPath) => !HasSerial(shellPath) && Serials.TryGetValue(shellPath, out string? serial) ? serial : NumberIn(shellPath);

    /// <summary>All among these entries of "This PC". New ones are asked for their name, and what does not answer keeps the one from Windows for now.</summary>
    internal static List<Device> Of(IEnumerable<ShellFolder.Item> items)
    {
        var devices = items.Where(IsOne).ToList();
        long now = Environment.TickCount64;
        List<ShellFolder.Item> unknown;
        // The names of paired phones are known, and one that is turned off would only be waited for.
        lock (Gate)
            foreach (ShellFolder.Item phone in devices.Where(d => LinkPhones.IsOne(d.Path) && !Names.ContainsKey(Key(d.Path)))) Names[Key(phone.Path)] = Give(DeviceFiles.Shown(phone.Name), Key(phone.Path));
        lock (Gate) unknown = devices.FindAll(d => !Names.ContainsKey(Key(d.Path)) && !(Silent.TryGetValue(d.Path, out long until) && now < until));
        var asked = unknown.Select(d => (d.Path, Answer: Task.Run(() => Ask(d.Path)))).ToList();
        Task.WaitAll([.. asked.Select(a => a.Answer)], Patience);
        lock (Gate)
        {
            foreach (var (path, answer) in asked)
            {
                const int peace = 30_000;
                var (own, serial, isSilent) = answer.IsCompletedSuccessfully ? answer.Result : (null, null, true);
                if (isSilent) Silent[path] = Environment.TickCount64 + peace;
                if (serial is not null) Serials[path] = serial;
                if (own is not null && !Names.ContainsKey(Key(path))) Names[Key(path)] = Give(own, Key(path));
            }
            return devices.ConvertAll(d =>
            {
                string key = Key(d.Path);
                LastPaths[key] = d.Path;
                return new Device(Names.GetValueOrDefault(key) ?? Give(DeviceFiles.Shown(d.Name), key), d.Path);
            });
        }
    }

    /// <summary>The name, or one with a number when it belongs to another device.</summary>
    private static string Give(string name, string key)
    {
        name = PathUtil.UniqueName(name, n => Owners.TryGetValue(n, out string? owner) && !owner.Equals(key, StringComparison.OrdinalIgnoreCase));
        Owners[name] = key;
        return name;
    }

    private static (string? Name, string? Serial, bool IsSilent) Ask(string shellPath)
    {
        using var cancel = new CancellationTokenSource(Patience);
        try
        {
            using IDeviceConnection device = Connect(AddressOf(shellPath), cancel.Token);
            return (device.Name is { } name ? DeviceFiles.Shown(name) : null, HasSerial(shellPath) ? null : device.Serial, false);
        }
        catch (IOException) { return default; }
        catch (OperationCanceledException) { return (null, null, true); }
    }

    /// <summary>Opens a device by the name that it has in paths, as soon as no file is sent to it. No file is sent then either, until <see cref="DeviceInTurn.LetOthers"/>.</summary>
    internal static (string Name, DeviceInTurn Connection) Open(string name, CancellationToken ct)
    {
        List<ShellFolder.Item> paired = LinkPhones.Items();
        Of(paired);
        if (Find(paired, name) is [var wireless]) return Open(name, wireless, ct);
        Task<List<ShellFolder.Item>> asked = Places.ThisPcItems();
        // Windows looks at all drives for this list, and one of them may have to wake up first.
        if (!asked.Wait((int)Patience.TotalMilliseconds, ct))
        {
            string? last;
            lock (Gate) last = Owners.TryGetValue(name, out string? owner) ? LastPaths.GetValueOrDefault(owner) : null;
            try { if (last is not null) return Open(name, last, ct); }
            catch (IOException) { } // it can have another address by now
            if (!asked.Wait(TimeSpan.FromMinutes(1), ct)) throw new IOException("Windows has not told for a minute which devices are connected. Try again later.");
        }
        // Devices with other names are not asked for anything, because one that does not answer would hold up all others.
        List<string> found = Find(asked.Result, name);
        if (found.Count == 0) { Of(asked.Result); found = Find(asked.Result, name); }
        if (found.Count > 1) throw new IOException($"Several devices tell the same serial number, and nobody can tell which one is {name}. Connect only one of them.");
        return found.Count == 1 ? Open(name, found[0], ct) : throw NotConnected(name);
    }

    private static List<string> Find(List<ShellFolder.Item> items, string name)
    {
        lock (Gate) return !Owners.TryGetValue(name, out string? owner) ? [] : [.. items.Where(i => IsOne(i) && Key(i.Path).Equals(owner, StringComparison.OrdinalIgnoreCase)).Select(i => i.Path)];
    }

    private static DirectoryNotFoundException NotConnected(string name) =>
        new($"{name} is not connected.\n\nIf it is a phone, unlock it and choose \"File transfer\" as the use of the USB cable.");

    private static (string Name, DeviceInTurn Connection) Open(string name, string shellPath, CancellationToken ct)
    {
        string? serial;
        lock (Gate)
        {
            string key = Key(shellPath);
            LastPaths[key] = shellPath;
            name = Names.GetValueOrDefault(key) ?? Owners.Keys.First(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            serial = HasSerial(shellPath) ? null : Serials.GetValueOrDefault(shellPath);
        }
        var connection = new DeviceInTurn(AddressOf(shellPath), Reach, ct);
        try
        {
            // Such an address can also be that of another device by now.
            if (serial is null || serial.Equals(connection.Serial, StringComparison.OrdinalIgnoreCase)) return (name, connection);
            lock (Gate) Serials.Remove(shellPath);
            throw NotConnected(name);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
