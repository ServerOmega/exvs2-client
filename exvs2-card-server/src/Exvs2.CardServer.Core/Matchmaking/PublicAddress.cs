using System.Net;
using System.Net.Sockets;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// [2026-11-27 security] Addresses a master server may list. A row from someone else's master list must not point the
/// Client at this PC, the LAN or the router (loopback, private, link-local, CGNAT, unspecified, multicast, and names
/// like localhost / *.local). Addresses the user types in by hand are not checked here, so a LAN-only setup keeps working.
/// </summary>
public static class PublicAddress
{
    public static bool IsPublicHost(string? host)
    {
        host = (host ?? "").Trim().TrimEnd('.').Trim('[', ']');
        if (host.Length == 0) return false;
        if (!IPAddress.TryParse(host, out var ip))
        {
            var h = host.ToLowerInvariant();
            return !(h == "localhost" || h.EndsWith(".localhost") || h.EndsWith(".local") || h.EndsWith(".lan") || h.EndsWith(".internal")
                     || h.EndsWith(".home.arpa") || !h.Contains('.'));
        }
        return IsPublic(ip);
    }

    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] is 0 or 10 or 127 || b[0] >= 224                    // this-network, private, loopback, multicast/reserved
                     || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)             // CGNAT 100.64/10
                     || (b[0] == 169 && b[1] == 254)                           // link-local
                     || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)              // private
                     || (b[0] == 192 && b[1] == 168));                         // private
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return false;
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return false;                            // unique local fc00::/7
            return true;
        }
        return false;
    }

    /// <summary>The URL when its host is public, else null.</summary>
    public static string? PublicUrlOrNull(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        return IsPublicHost(u.Host) ? url : null;
    }
}
