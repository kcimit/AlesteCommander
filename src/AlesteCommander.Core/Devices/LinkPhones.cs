using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using AlesteCommander.Core.Files;
using AlesteLink.Core;

namespace AlesteCommander.Core.Devices;

/// <summary>A phone with the app Aleste Link that this PC is paired with.</summary>
public sealed class LinkPhone
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public int Port { get; set; } = LinkServer.DefaultPort;
    /// <summary>The hash of its certificate. The phone is known by this and not by its address, which the router can give to another device.</summary>
    public string Certificate { get; set; } = "";
}

/// <summary>
/// The phones that are reached through the network. They stand beside those with a cable, with addresses of the same form, so that everything that knows devices can work with them.
/// </summary>
public static class LinkPhones
{
    private const string Start = "alink#wifi#";
    private static readonly Lock Gate = new();
    private static long _nextSearch;

    /// <summary>Those from the settings.</summary>
    public static List<LinkPhone> All { get; set; } = [];

    /// <summary>A phone was found at another address, which should be saved.</summary>
    public static event Action? AddressChanged;

    /// <summary>
    /// The key of this PC. Windows keeps it for the user and does not give it away, so it does not go along when the folder of the program is carried to another PC. That one has to be paired itself.
    /// </summary>
    public static Func<ECDsa> Key { get; internal set; } = () =>
    {
        const string name = "Aleste Link";
        lock (Gate)
        {
            using CngKey key = CngKey.Exists(name) ? CngKey.Open(name) : CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.None });
            return new ECDsaCng(key);
        }
    };

    /// <summary>Gives the addresses in the network where a phone could be. Tests give their own.</summary>
    internal static Func<int, CancellationToken, Task<List<string>>> Search { get; set; } = Finder.FindAsync;

    public static Task<List<string>> FindAsync(CancellationToken ct) => Search(LinkServer.DefaultPort, ct);

    internal static bool IsOne(string address) => address.StartsWith(Start, StringComparison.Ordinal);

    internal static List<ShellFolder.Item> Items() => [.. All.ToArray().Select(p => new ShellFolder.Item($"{p.Name} (Wi-Fi)", $"{Start}{p.Id}#{DeviceList.Kind}", false))];

    internal static IDeviceConnection Connect(string address, CancellationToken ct)
    {
        string id = address.Split('#')[2];
        LinkPhone phone = All.Find(p => p.Id == id) ?? throw new IOException("This phone is not paired any more.");
        return new LinkConnection(() => Open(phone, ct), $"{phone.Name} (Wi-Fi)", ct);
    }

    private static LinkClient Open(LinkPhone phone, CancellationToken ct, int attempt = 1)
    {
        const int most = 4;
        try { return Open(phone, phone.Address, ct); }
        catch (LostException) when (attempt < most && !ct.IsCancellationRequested)
        {
            // The phone was there, but the connection broke at once.
            ct.WaitHandle.WaitOne(attempt * 300);
            return Open(phone, ct, attempt + 1);
        }
        catch (Exception e) when (IsAway(e))
        {
            ct.ThrowIfCancellationRequested();
            if (Look(phone, ct) is { } found) return found;
            throw LinkConnection.Lost($"{phone.Name} does not answer in the network.\n\nTurn on Aleste Link on the phone, and see that it is in the same Wi-Fi.\n\n({e.Message})", e);
        }
        catch (LinkException e) when (e.Problem == Problem.Denied) { throw new IOException($"{phone.Name} does not know this PC any more. Pair them again with cm_PairPhone.", e); }
    }

    private static LinkClient Open(LinkPhone phone, string address, CancellationToken ct)
    {
        using ECDsa key = Key();
        return new LinkClient(address, phone.Port, key, Convert.FromHexString(phone.Certificate), ct);
    }

    /// <summary>With another certificate, some other device has the address now.</summary>
    private static bool IsAway(Exception e) => e is not LinkException && e is IOException or SocketException or AuthenticationException;

    /// <summary>Looks for the phone at other addresses, but not each time while it is turned off.</summary>
    private static LinkClient? Look(LinkPhone phone, CancellationToken ct)
    {
        lock (Gate)
        {
            const int peace = 30_000;
            if (Environment.TickCount64 < _nextSearch) return null;
            _nextSearch = Environment.TickCount64 + peace;
        }
        foreach (string address in Search(phone.Port, ct).GetAwaiter().GetResult())
            try
            {
                if (address == phone.Address) continue;
                LinkClient client = Open(phone, address, ct);
                phone.Address = address;
                AddressChanged?.Invoke();
                return client;
            }
            catch (Exception e) when (IsAway(e) || e is LinkException) { }
        return null;
    }

    /// <summary>For tests: the next failure looks for the phone at once.</summary>
    internal static void SearchAgain() { lock (Gate) _nextSearch = 0; }
}
