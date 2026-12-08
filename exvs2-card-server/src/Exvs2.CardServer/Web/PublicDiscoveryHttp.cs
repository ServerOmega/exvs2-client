using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Core.Matchmaking;

namespace Exvs2.CardServer.Web;

internal static class PublicDiscoveryHttp
{
    internal static bool AllowedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (!PublicAddress.IsPublic(address) || address.Equals(IPAddress.Parse("168.63.129.16"))) return false;
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return true;
        var b = address.GetAddressBytes();
        return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x02)
            && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0);
    }

    internal static bool AllowedUrl(string url, bool allowHttp = false) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || allowHttp && u.Scheme == "http")
        && u.UserInfo.Length == 0 && u.Query.Length == 0 && u.Fragment.Length == 0
        && PublicAddress.IsPublicHost(u.Host)
        && (!IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip) || AllowedAddress(ip));

    internal static SocketsHttpHandler Handler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        MaxResponseHeadersLength = 16, MaxResponseDrainSize = 64 * 1024,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            if (!PublicAddress.IsPublicHost(host)) throw new HttpRequestException("Discovery requires a public address.");
            var addresses = await Dns.GetHostAddressesAsync(host, ct);
            ValidateAddresses(addresses);
            SocketException? last = null;
            foreach (var address in addresses)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    // Connect to the checked IP, not a second DNS lookup that could rebind to the LAN.
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException ex) { socket.Dispose(); last = ex; }
                catch { socket.Dispose(); throw; }
            }
            throw new HttpRequestException("Discovery connection failed.", last);
        },
    };

    internal static void ValidateAddresses(IReadOnlyCollection<IPAddress> addresses)
    {
        if (addresses.Count == 0 || addresses.Any(a => !AllowedAddress(a)))
            throw new HttpRequestException("Discovery DNS returned a non-public address.");
    }
}
