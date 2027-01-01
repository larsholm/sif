using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace sif.hub;

/// <summary>Addresses other machines can reach this one on.</summary>
internal static class HubAddresses
{
    /// <summary>LAN addresses first, then VPN addresses such as Tailscale's, then the machine name.</summary>
    public static IReadOnlyList<string> Urls(int port) =>
        List().Select(address => address.ToString())
            .Append(Environment.MachineName.ToLowerInvariant())
            .Distinct()
            .Select(host => $"https://{host}:{port}")
            .ToList();

    private static IEnumerable<IPAddress> List() =>
        Networks()
            .Where(network => network.HasGateway || IsCarrierGradeNat(network.Address.Address))
            .OrderByDescending(network => network.HasGateway)
            .Select(network => network.Address.Address);

    /// <summary>
    /// This machine's IPv4 networks. A gateway tells a real network from the bridges of
    /// Docker and virtual machines.
    /// </summary>
    public static IReadOnlyList<(UnicastIPAddressInformation Address, bool HasGateway)> Networks()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(network => network.OperationalStatus is OperationalStatus.Up or OperationalStatus.Unknown &&
                                  network.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(network => network.GetIPProperties())
                .SelectMany(properties => properties.UnicastAddresses
                    .Where(unicast => unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(unicast => (unicast, properties.GatewayAddresses.Any(gateway =>
                        gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any)))))
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    /// <summary>True for 100.64.0.0/10, which Tailscale assigns from.</summary>
    private static bool IsCarrierGradeNat(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] == 100 && (bytes[1] & 0xC0) == 64;
    }

    /// <summary>True for addresses that are not reachable from the internet.</summary>
    public static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return true;
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;

        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 ||
               (bytes[0] == 172 && (bytes[1] & 0xF0) == 16) ||
               (bytes[0] == 192 && bytes[1] == 168) ||
               (bytes[0] == 169 && bytes[1] == 254) ||
               IsCarrierGradeNat(address);
    }
}
