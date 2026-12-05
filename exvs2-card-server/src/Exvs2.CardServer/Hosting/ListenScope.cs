using System.Net;

namespace Exvs2.CardServer.Hosting;

/// <summary>
/// [2026-11-24 security audit M8] Where the game listener (cab protocol + web UI) answers. cardserver.json keeps its
/// 0.0.0.0 address; at start the desktop Client narrows an any-address game listener to 127.0.0.1 when every cab's
/// config.ini Server= is loopback (or not set yet) and Settings › "Allow other devices on the LAN" is off. A cab on
/// another PC, or on this PC's LAN address (multi-cab netip aliases), keeps the LAN listener open. A specific address
/// in cardserver.json is always used as written.
/// </summary>
public static class ListenScope
{
    /// <summary>Server= host is 127.x, ::1 or localhost. Blank (no address written yet) counts as loopback: the Client
    /// writes 127.0.0.1 when it sets one.</summary>
    public static bool IsLoopbackServer(string? server)
    {
        if (string.IsNullOrWhiteSpace(server)) return true;
        var s = server.Trim();
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        var slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        string host;
        if (s.StartsWith('['))
        {
            var end = s.IndexOf(']');
            host = end > 0 ? s[1..end] : s.Trim('[');
        }
        else
        {
            var colon = s.IndexOf(':');
            // one colon: host:port; several: a bare IPv6 address
            host = colon >= 0 && s.IndexOf(':', colon + 1) < 0 ? s[..colon] : s;
        }
        if (host.Length == 0) return true;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    /// <summary>Every cab points at this PC through loopback.</summary>
    public static bool AllCabsLocal(IEnumerable<string?> servers) => servers.All(IsLoopbackServer);

    /// <summary>Loopback only when LAN access is off and every cab is local.</summary>
    public static bool LoopbackOnly(bool lanAccess, IEnumerable<string?> servers) => !lanAccess && AllCabsLocal(servers);

    /// <summary>An any-address endpoint becomes 127.0.0.1 (same port) when loopbackOnly; anything else is kept.</summary>
    public static IPEndPoint Narrow(IPEndPoint ep, bool loopbackOnly) =>
        loopbackOnly && (ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.IPv6Any))
            ? new IPEndPoint(IPAddress.Loopback, ep.Port)
            : ep;
}
