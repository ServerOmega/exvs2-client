using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// [2026-11-25 server package] The STUN server a matchmaker advertises in its public /status ("stun": "host:port").
/// A matchmaker on a home PC behind NAT advertises one outside that NAT: a STUN on the same LAN would tell the cabs
/// their private address, and players elsewhere could not reach them. Used only when this card server reaches its
/// matchmaker on a private address and has no StunHost of its own (see GameService RegisterPcb).
/// </summary>
public static class AdvertisedStun
{
    private static readonly ConcurrentDictionary<string, (string Host, int Port)> Known = new(StringComparer.OrdinalIgnoreCase);

    private static string? Base(string? matchUrl) =>
        Uri.TryCreate((matchUrl ?? "").Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? $"{u.Scheme}://{u.Authority}" : null;

    /// <summary>Remember (or with null/invalid, forget) what the matchmaker at <paramref name="matchUrl"/> advertises.</summary>
    public static void Note(string? matchUrl, string? stun)
    {
        if (Base(matchUrl) is not { } b) return;
        if (Parse(stun) is { } hp) Known[b] = hp;
        else Known.TryRemove(b, out _);
    }

    public static (string Host, int Port)? For(string? matchUrl) =>
        Base(matchUrl) is { } b && Known.TryGetValue(b, out var hp) ? hp : null;

    /// <summary>[2026-12-09] The STUN server the cabs get at boot for this matchmaker (SRV_STUN): the one a matchmaker behind NAT advertises when it is
    /// reached on a private address and no StunHost is set, else the configured / MatchUrl host. Null when there is none.</summary>
    public static (string Host, int Port)? CabStun(Exvs2.CardServer.Core.Config.MatchmakingConfig mm)
    {
        if (string.IsNullOrWhiteSpace(mm.StunHost) && Uri.TryCreate(mm.MatchUrl ?? "", UriKind.Absolute, out var mu)
            && IsPrivateHost(mu.Host) && For(mm.MatchUrl) is { } adv)
            return adv;
        return mm.EffectiveStunHost() is { Length: > 0 } stun ? (stun, mm.StunPort is > 0 and <= 65535 ? mm.StunPort : 3478) : null;
    }

    /// <summary>"host:port" or "[v6]:port" → (host, port); null when malformed. The host must not be private itself.</summary>
    public static (string Host, int Port)? Parse(string? s)
    {
        s = (s ?? "").Trim();
        if (s.Length is 0 or > 260 || s.Any(char.IsWhiteSpace) || s.Contains('/')) return null;
        string host; string port;
        if (s.StartsWith('['))
        {
            var end = s.IndexOf("]:", StringComparison.Ordinal);
            if (end < 0) return null;
            host = s[1..end]; port = s[(end + 2)..];
        }
        else
        {
            var i = s.LastIndexOf(':');
            if (i <= 0 || s.IndexOf(':') != i) return null;
            host = s[..i]; port = s[(i + 1)..];
        }
        if (!int.TryParse(port, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) || p is < 1 or > 65535) return null;
        if (host.Length == 0 || IsPrivateHost(host)) return null;
        return (host, p);
    }

    /// <summary>True for loopback, RFC 1918, link-local, CGNAT (100.64/10), IPv6 ULA / link-local, "localhost" and *.local /
    /// *.lan names. Other names are treated as public.</summary>
    public static bool IsPrivateHost(string? host)
    {
        host = (host ?? "").Trim().Trim('[', ']');
        if (host.Length == 0) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(host, out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127) || b[0] == 0;
        }
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (ip.GetAddressBytes()[0] & 0xFE) == 0xFC;
    }

    /// <summary>For tests.</summary>
    public static void Clear() => Known.Clear();
}
