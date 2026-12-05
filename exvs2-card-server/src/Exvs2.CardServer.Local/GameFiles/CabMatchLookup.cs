using System.Net;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-11-21] Which game folder a cab request came from: the remote address compared with each folder's PCB IP
/// (config.ini, or the address Multi-cab IPs added). A match counts only when exactly one folder uses that address.
/// </summary>
public static class CabMatchLookup
{
    public static string? Normalize(IPAddress? ip)
    {
        if (ip is null) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var s = ip.ToString();
        return s.Length == 0 ? null : s;
    }

    public static string? Normalize(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return null;
        return IPAddress.TryParse(ip.Trim(), out var a) ? Normalize(a) : ip.Trim();
    }

    /// <summary>The folder id that uniquely uses this address, or null when none or more than one does.</summary>
    public static string? FolderIdForIp(IEnumerable<(string Id, string? PcbIp)> folders, IPAddress? ip)
    {
        var want = Normalize(ip);
        if (want is null) return null;
        string? hit = null;
        foreach (var f in folders)
        {
            if (string.IsNullOrWhiteSpace(f.Id)) continue;
            if (!string.Equals(Normalize(f.PcbIp), want, StringComparison.OrdinalIgnoreCase)) continue;
            if (hit is not null) return null;
            hit = f.Id;
        }
        return hit;
    }

    public static bool IpIsUnique(IEnumerable<string?> pcbIps, string? ip)
    {
        var want = Normalize(ip);
        if (want is null) return false;
        var n = 0;
        foreach (var x in pcbIps)
        {
            if (string.Equals(Normalize(x), want, StringComparison.OrdinalIgnoreCase)) n++;
            if (n > 1) return false;
        }
        return n == 1;
    }
}
