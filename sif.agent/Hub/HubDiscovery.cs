using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using sif.hub;

namespace sif.agent;

internal sealed record DiscoveredHub(string Name, string Url, string Fingerprint);

/// <summary>
/// Finds hubs on the local network. What answers is only a candidate: joining it takes a
/// pairing code, and a hub that was joined before has to show its certificate.
/// </summary>
internal static class HubDiscovery
{
    private static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(1.5);

    /// <param name="everyAddress">
    /// Also ask each address of the local /24. A firewall that drops answers to a broadcast
    /// lets these through.
    /// </param>
    public static Task<IReadOnlyList<DiscoveredHub>> FindAsync(bool everyAddress, CancellationToken cancellationToken = default) =>
        FindAsync(Destinations(everyAddress), HubProtocol.DefaultPort, cancellationToken);

    internal static async Task<IReadOnlyList<DiscoveredHub>> FindAsync(IEnumerable<IPAddress> destinations, int port, CancellationToken cancellationToken = default)
    {
        var found = new Dictionary<string, DiscoveredHub>();
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            var query = Encoding.ASCII.GetBytes(HubProtocol.DiscoveryQuery);
            foreach (var destination in destinations)
            {
                try
                {
                    await udp.SendAsync(query, new IPEndPoint(destination, port), cancellationToken);
                }
                catch (SocketException)
                {
                    // Some networks refuse broadcasts; the other destinations may still work.
                }
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AnswerTime);
            while (true)
            {
                try
                {
                    var answer = await udp.ReceiveAsync(timeout.Token);
                    if (Parse(answer.Buffer, answer.RemoteEndPoint.Address) is { } hub)
                        found.TryAdd(hub.Fingerprint, hub);
                }
                catch (SocketException)
                {
                    // Reported for a destination without a hub.
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        catch (SocketException)
        {
        }

        return [.. found.Values];
    }

    private static DiscoveredHub? Parse(byte[] answer, IPAddress address)
    {
        try
        {
            return JsonSerializer.Deserialize<HubAnnouncement>(answer, HubProtocol.Json) is
                { Service: HubAnnouncement.ServiceName, Name: not null, Fingerprint: not null, Port: > 0 and <= 65535 } hub
                ? new DiscoveredHub(hub.Name, $"https://{address}:{hub.Port}", hub.Fingerprint)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<IPAddress> Destinations(bool everyAddress)
    {
        yield return IPAddress.Loopback;
        yield return IPAddress.Broadcast;
        foreach (var (network, _) in HubAddresses.Networks().Where(network => network.HasGateway))
        {
            var address = network.Address.GetAddressBytes();
            var mask = network.IPv4Mask.GetAddressBytes();
            yield return new IPAddress(address.Select((part, i) => (byte)(part | ~mask[i])).ToArray());
            if (!everyAddress)
                continue;

            for (var host = 1; host < 255; host++)
                yield return new IPAddress([address[0], address[1], address[2], (byte)host]);
        }
    }
}
