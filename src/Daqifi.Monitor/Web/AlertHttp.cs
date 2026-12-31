using System.Net;
using System.Net.Sockets;

namespace Daqifi.Monitor.Web;

/// <summary>The way out for alerts. A redirect is an error: the message would not arrive, and nobody would know.</summary>
public static class AlertHttp
{
    /// <summary>For an address from the command line. Its owner may name a server in the own network.</summary>
    public static HttpClient Create() => new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// For an address from the page. It checks each address right when it connects, because a name can point to another
    /// one later.
    /// </summary>
    public static HttpClient CreateForPublic(Func<IPAddress, bool>? isAllowed = null) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectCallback = async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            var addresses = await Dns.GetHostAddressesAsync(host, ct);

            // With a proxy, the monitor connects to the proxy, which has rules of its own.
            if (context.InitialRequestMessage.RequestUri?.IdnHost.Trim('[', ']') == host.Trim('[', ']'))
            {
                addresses = addresses.Where(isAllowed ?? IsPublic).ToArray();
                if (addresses.Length == 0)
                {
                    throw new HttpRequestException(
                        $"{host} is in a private network. Only the command --alerts, on this computer, accepts such an address.");
                }
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    /// <summary>Whether an address is one of the internet, and not of this computer, its network or a VPN.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var b = address.GetAddressBytes();
        if (b.Length == 4)
        {
            return b[0] is not (0 or 10 or 127 or >= 224)
                   && !(b[0] == 100 && b[1] is >= 64 and < 128)
                   && !(b[0] == 169 && b[1] == 254)
                   && !(b[0] == 172 && b[1] is >= 16 and < 32)
                   && !(b[0] == 192 && b[1] == 168)
                   && !(b[0] == 192 && b[1] == 0 && b[2] == 0)
                   && !(b[0] == 198 && b[1] is (18 or 19));
        }

        // A network with IPv6 only reaches the IPv4 internet through 64:ff9b::/96.
        if (b.AsSpan(0, 12).SequenceEqual((ReadOnlySpan<byte>)[0, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0]))
        {
            return IsPublic(new IPAddress(b.AsSpan(12)));
        }

        // 2000::/3 is the internet. Two parts of it, Teredo and 6to4, lead to an IPv4 address inside.
        return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x02) && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0);
    }
}
