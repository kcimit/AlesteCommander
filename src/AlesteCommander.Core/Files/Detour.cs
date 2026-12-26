using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace AlesteCommander.Core.Files;

/// <param name="Vpn">The name of the network adapter that the files come through.</param>
/// <param name="Direct">Where the same name is found in the own network.</param>
public sealed record DetourFinding(string Server, string Vpn, IPAddress Direct);

/// <summary>
/// Notices when the files of a computer in the own network come through a VPN: some, such as Tailscale, take over its name, and then everything
/// is encrypted and can be many times slower although the computer stands next to this one.
/// </summary>
public static class Detour
{
    internal sealed record Adapter(string Name, bool IsTunnel, IReadOnlyList<(IPAddress Address, int Prefix)> Addresses)
    {
        public bool Has(IPAddress address) => Addresses.Any(a => Same(a.Address, address));

        /// <summary>True when the address needs no router. A single address, as VPNs have it, is no network.</summary>
        public bool Reaches(IPAddress address) => Addresses.Any(a => a.Prefix > 0 && a.Prefix < a.Address.GetAddressBytes().Length * 8 && SamePrefix(a.Address, address, a.Prefix));
    }

    private const int FilePort = 445, VirtualAdapter = 53; // the number that Windows has for adapters such as those of Tailscale and WireGuard
    private const long KnownFor = 60_000;

    private static readonly ConcurrentDictionary<string, (long Until, IPAddress[] Addresses)> Known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tests give their own.</summary>
    internal static Func<string, DetourFinding?> Source { get; set; } = OfServer;

    /// <summary>Call this in the background: looking for a name can take seconds. Null when all is well, or nothing can be told.</summary>
    public static DetourFinding? Of(string path)
    {
        string? share = PathUtil.IsUnc(path) ? path : path.Length >= 2 && path[1] == ':' ? NetworkPlaces.TargetOf(path[..2]) : null;
        // Other names are not the ones by which a computer calls itself in the own network.
        return share?.Split('\\') is [_, _, { Length: > 0 } server, ..] && server.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') ? Source(server) : null;
    }

    private static DetourFinding? OfServer(string server)
    {
        try
        {
            var (adapters, connections) = Now();
            return Find(server, adapters, connections, Resolve);
        }
        catch (NetworkInformationException) { return null; }
    }

    /// <summary>The network as it is at this moment. This asks nobody.</summary>
    internal static (List<Adapter> Adapters, List<(IPAddress Local, IPAddress Remote)> Connections) Now() =>
        (NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .Select(n => new Adapter(n.Name, IsTunnel(n), n.GetIPProperties().UnicastAddresses.Select(a => (a.Address, a.PrefixLength)).ToList())).ToList(),
         IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Where(c => c.State == TcpState.Established && c.RemoteEndPoint.Port == FilePort)
            .Select(c => (c.LocalEndPoint.Address, c.RemoteEndPoint.Address)).ToList());

    /// <summary>Asks the network for names only when files do come through a VPN at this moment.</summary>
    internal static DetourFinding? Find(string server, IReadOnlyList<Adapter> adapters, IReadOnlyList<(IPAddress Local, IPAddress Remote)> connections, Func<string, IPAddress[]> resolve)
    {
        Adapter? Tunnel((IPAddress Local, IPAddress Remote) c) => adapters.FirstOrDefault(a => a.IsTunnel && a.Has(c.Local));
        var detours = connections.Where(c => Tunnel(c) is not null).ToList();
        if (detours.Count == 0) return null;
        IPAddress[] named = resolve(server);
        detours.RemoveAll(c => !named.Any(n => Same(n, c.Remote)));
        if (detours.Count == 0) return null;
        // By this name computers answer in the own network themselves, whatever a VPN says.
        IPAddress[] near = resolve(server + ".local");
        // Windows keeps an older direct connection, even when the name leads elsewhere by now.
        if (connections.Any(c => Tunnel(c) is null && near.Any(n => Same(n, c.Remote)))) return null;
        IPAddress? direct = near.Where(n => adapters.Any(a => !a.IsTunnel && a.Reaches(n))).OrderBy(n => n.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault();
        return direct is null ? null : new DetourFinding(server, Tunnel(detours[0])!.Name, direct);
    }

    private static bool IsTunnel(NetworkInterface adapter) =>
        adapter.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp or (NetworkInterfaceType)VirtualAdapter
        || adapter.Description.Contains("TAP-", StringComparison.OrdinalIgnoreCase) || adapter.Description.Contains("VPN", StringComparison.OrdinalIgnoreCase);

    internal static IPAddress[] Resolve(string name)
    {
        long now = Environment.TickCount64;
        if (Known.TryGetValue(name, out var known) && now < known.Until) return known.Addresses;
        IPAddress[] addresses = [];
        try { addresses = Dns.GetHostAddresses(name); }
        catch (Exception e) when (e is SocketException or ArgumentException) { } // nobody has this name
        Known[name] = (now + KnownFor, addresses);
        return addresses;
    }

    /// <summary>The same address can come with and without the number of an adapter.</summary>
    private static bool Same(IPAddress a, IPAddress b) => a.GetAddressBytes().AsSpan().SequenceEqual(b.GetAddressBytes());

    private static bool SamePrefix(IPAddress a, IPAddress b, int bits)
    {
        byte[] x = a.GetAddressBytes(), y = b.GetAddressBytes();
        if (x.Length != y.Length) return false;
        for (int i = 0; i < bits; i++)
            if (((x[i / 8] ^ y[i / 8]) >> (7 - i % 8) & 1) != 0) return false;
        return true;
    }
}
