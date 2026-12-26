using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace AlesteLink.Core;

/// <summary>Finds phones in the own network, because a router can give them another address at any time. Who they are only the certificate tells.</summary>
public static class Finder
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1.5);

    /// <summary>All addresses where something listens on the port.</summary>
    public static async Task<List<string>> FindAsync(int port = LinkServer.DefaultPort, CancellationToken ct = default)
    {
        IEnumerable<IPAddress> own = NetworkInterface.GetAllNetworkInterfaces()
            // Networks of virtual computers have no gateway.
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork && LinkServer.IsNear(a));
        bool[] found = await Task.WhenAll(Around(own).Select(a => IsThereAsync(a, port, ct))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return [.. Around(own).Where((_, i) => found[i]).Select(a => a.ToString())];
    }

    /// <summary>The 254 addresses that begin like each of these, without those themselves.</summary>
    internal static List<IPAddress> Around(IEnumerable<IPAddress> own)
    {
        var all = own.ToHashSet();
        return [.. all.Select(a => a.GetAddressBytes()).DistinctBy(b => (b[0], b[1], b[2])).SelectMany(b => Enumerable.Range(1, 254).Select(i => new IPAddress([b[0], b[1], b[2], (byte)i]))).Where(a => !all.Contains(a))];
    }

    private static async Task<bool> IsThereAsync(IPAddress address, int port, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(Patience);
        try { await client.ConnectAsync(address, port, patience.Token).ConfigureAwait(false); return true; }
        catch (Exception e) when (e is SocketException or OperationCanceledException) { return false; }
    }
}
