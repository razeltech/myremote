using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MyRemote.Network.Reverse;

/// <summary>What a controller advertises in its OFFER so the host can dial back.</summary>
/// <param name="Endpoints">"1.2.3.4:5000" / "[2001:db8::1]:5000" (max <see cref="ReverseEndpointPolicy.MaxEndpoints"/>).</param>
/// <param name="CertSha256">Hex SHA-256 of the listener's one-time TLS certificate (pinned by the dialer).</param>
/// <param name="Ticket">One-time secret the dialer must present first.</param>
public sealed record ReverseOfferInfo(string[] Endpoints, string CertSha256, string Ticket);

/// <summary>
/// Decides which dial-back addresses a host may connect to. A malicious "controller" must not be able to make a
/// victim's PC connect to arbitrary internal machines (router admin pages, other LAN devices, localhost services).
/// </summary>
public static class ReverseEndpointPolicy
{
    public const int MaxEndpoints = 4;

    /// <summary>Parses and filters advertised endpoints. Allowed: public unicast addresses, or a private IPv4 inside one of this PC's own subnets.</summary>
    public static List<IPEndPoint> FilterAllowed(IEnumerable<string>? endpoints, IReadOnlyList<(IPAddress Address, int PrefixLength)> localSubnets)
    {
        var result = new List<IPEndPoint>();
        if (endpoints is null) return result;

        foreach (var raw in endpoints.Take(MaxEndpoints))
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Length > 64 || !IPEndPoint.TryParse(raw, out var ep)) continue;
            if (ep.Port is < 1024 or > 65535) continue;
            var ip = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
            if (!IsAllowedTarget(ip, localSubnets)) continue;
            result.Add(new IPEndPoint(ip, ep.Port));
        }

        return result;
    }

    /// <summary>True when the offer contains a private IPv4 inside one of our own subnets: the peers share a LAN.</summary>
    public static bool HasSameLanTarget(ReverseOfferInfo? offer, IReadOnlyList<(IPAddress Address, int PrefixLength)> localSubnets) =>
        offer is not null && FilterAllowed(offer.Endpoints, localSubnets).Any(ep =>
            ep.AddressFamily == AddressFamily.InterNetwork &&
            UpnpPortMapper.IsPrivateV4(ep.Address) &&
            localSubnets.Any(s => s.Address.AddressFamily == AddressFamily.InterNetwork && InSubnet(ep.Address, s.Address, s.PrefixLength)));

    public static bool IsAllowedTarget(IPAddress ip, IReadOnlyList<(IPAddress Address, int PrefixLength)> localSubnets)
    {
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            bool reserved =
                b[0] == 0 ||                                   // 0.0.0.0/8
                b[0] == 127 ||                                 // loopback
                (b[0] == 169 && b[1] == 254) ||                // link-local
                (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||  // carrier-grade NAT
                b[0] >= 224 ||                                 // multicast + reserved
                (b[0] == 192 && b[1] == 0 && b[2] == 2) ||     // documentation (TEST-NET-1)
                (b[0] == 198 && b[1] == 51 && b[2] == 100) ||  // documentation (TEST-NET-2)
                (b[0] == 203 && b[1] == 0 && b[2] == 113) ||   // documentation (TEST-NET-3)
                (b[0] == 198 && (b[1] == 18 || b[1] == 19));   // benchmarking
            if (reserved) return false;

            bool isPrivate = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
            return !isPrivate || localSubnets.Any(s => s.Address.AddressFamily == AddressFamily.InterNetwork && InSubnet(ip, s.Address, s.PrefixLength));
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return false;
            var first = ip.GetAddressBytes()[0];
            bool globalUnicast = (first & 0xE0) == 0x20; // 2000::/3
            return globalUnicast;
        }

        return false;
    }

    public static bool InSubnet(IPAddress ip, IPAddress network, int prefixLength)
    {
        var a = ip.GetAddressBytes();
        var n = network.GetAddressBytes();
        if (a.Length != n.Length || prefixLength < 0 || prefixLength > a.Length * 8) return false;
        int full = prefixLength / 8, rem = prefixLength % 8;
        for (int i = 0; i < full; i++) if (a[i] != n[i]) return false;
        if (rem == 0) return true;
        int mask = 0xFF << (8 - rem) & 0xFF;
        return (a[full] & mask) == (n[full] & mask);
    }

    /// <summary>This PC's own unicast subnets (for the "same LAN" rule).</summary>
    public static List<(IPAddress Address, int PrefixLength)> LocalSubnets()
    {
        var list = new List<(IPAddress, int)>();
        foreach (var nic in SafeInterfaces())
        {
            foreach (var u in nic.GetIPProperties().UnicastAddresses)
            {
                list.Add((u.Address, u.PrefixLength));
            }
        }
        return list;
    }

    /// <summary>Addresses this PC can advertise for dial-back: LAN IPv4 (same-LAN peers) and global IPv6.</summary>
    /// <remarks>Order: global IPv6 first, then IPv4 on adapters with a default gateway (the real LAN), virtual adapters last.</remarks>
    public static List<IPAddress> AdvertisableLocalAddresses()
    {
        var ranked = new List<(int Rank, IPAddress Ip)>();
        foreach (var nic in SafeInterfaces())
        {
            var props = nic.GetIPProperties();
            bool hasGateway = props.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
            bool isVirtual = nic.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                             nic.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                             nic.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase);

            foreach (var u in props.UnicastAddresses)
            {
                var ip = u.Address;
                if (ip.AddressFamily == AddressFamily.InterNetworkV6 && IsAllowedTarget(ip, []))
                {
                    ranked.Add((0, ip));
                }
                else if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip) && !(ip.GetAddressBytes() is [169, 254, ..]))
                {
                    ranked.Add((isVirtual ? 3 : hasGateway ? 1 : 2, ip));
                }
            }
        }
        return ranked.OrderBy(r => r.Rank).Select(r => r.Ip).ToList();
    }

    private static IEnumerable<NetworkInterface> SafeInterfaces()
    {
        NetworkInterface[] all;
        try { all = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { yield break; }

        foreach (var nic in all)
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            yield return nic;
        }
    }
}
