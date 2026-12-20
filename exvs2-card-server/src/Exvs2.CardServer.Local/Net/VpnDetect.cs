using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Exvs2.CardServer.Local.Net;

/// <summary>
/// [2026-12-20 VPN tag] Whether the game's traffic leaves this PC through a VPN. <see cref="GameLink"/> follows a VPN /
/// tunnel adapter down to the real network card under it (so a VPN user can still be reported as "wired"); this looks at
/// the adapter the route goes out of BEFORE that step, for the route to the matchmaker, the relay hub and the default
/// internet route. Only a yes / no is reported: never an adapter name or address.
/// Only adapters on those routes count. A VPN, Docker, Hyper-V, VMware, VirtualBox or WSL adapter that is installed but
/// not carrying the route is ignored.
/// </summary>
public static class VpnDetect
{
    // Words in an adapter's description (Windows) or interface name (Linux / Wine) that name a VPN.
    private static readonly string[] VpnWords =
    {
        "vpn", "wintun", "wireguard", "openvpn", "tap-windows", "tap-win", "nordlynx", "nordvpn", "protonvpn", "proton vpn", "proton",
        "mullvad", "surfshark", "expressvpn", "radmin", "hamachi", "tailscale", "zerotier", "anyconnect", "fortinet", "forticlient",
        "globalprotect", "pangp", "pulse secure", "cloudflare warp", "warp", "windscribe", "privateinternetaccess", "softether", "ivpn",
        "n2n", "wan miniport (pptp", "wan miniport (l2tp", "wan miniport (sstp", "wan miniport (ikev", "outline", "amnezia", "tunsafe",
    };

    // Built-in tunnels and virtual switches that are not a VPN, even though they are virtual or tunnels.
    private static readonly string[] NotVpnWords =
    {
        "teredo", "isatap", "6to4", "ip-https", "hyper-v", "vethernet", "vmware", "virtualbox", "vbox", "docker", "wsl", "loopback",
        "network bridge", "mac bridge", "npcap", "kernel debug", "multiplexor", "pppoe", "wan miniport (pppoe", "wan miniport (ip",
        "wan miniport (ipv6", "wan miniport (network monitor",
    };

    /// <summary>Linux / Wine interface names that are tunnels: wg0, tun0, tap0, tailscale0, zt..., utun..., nordlynx, proton0.</summary>
    private static bool LinuxTunnelName(string id)
    {
        var n = id.Trim().ToLowerInvariant();
        if (n.Length == 0 || n.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))) return false;   // Windows ids are numbers
        static bool Numbered(string n, string prefix) => n.StartsWith(prefix, StringComparison.Ordinal) && n.Length > prefix.Length && char.IsAsciiDigit(n[prefix.Length]);
        return Numbered(n, "wg") || Numbered(n, "tun") || Numbered(n, "tap") || Numbered(n, "utun") || Numbered(n, "proton") || Numbered(n, "gpd")
            || n.StartsWith("tailscale", StringComparison.Ordinal) || n.StartsWith("zt", StringComparison.Ordinal) || n.StartsWith("nordlynx", StringComparison.Ordinal)
            || n.StartsWith("wireguard", StringComparison.Ordinal) || n == "mullvad" || n.StartsWith("warp", StringComparison.Ordinal);
    }

    /// <summary>An address a VPN program hands out: 25/8 (Hamachi) and 26/8 (Radmin VPN). 100.64/10 is left out on purpose: home
    /// internet behind carrier-grade NAT uses it too.</summary>
    public static bool VpnAddress(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b.Length == 4 && (b[0] == 25 || b[0] == 26);
    }

    /// <summary>True when this adapter is a VPN / tunnel (pure).</summary>
    public static bool IsVpnAdapter(AdapterInfo n)
    {
        var d = ((n.Facts.Description ?? "") + " " + (n.Id ?? "")).ToLowerInvariant();
        if (n.Facts.Type == NetworkInterfaceType.Loopback || n.Facts.IfType == 24) return false;
        if (NotVpnWords.Any(d.Contains)) return false;
        if (GameLink.IsBridge(n) && !VpnWords.Any(d.Contains)) return false;
        if (VpnWords.Any(d.Contains)) return true;
        if (LinuxTunnelName(n.Id ?? "")) return true;
        if (n.Addresses is { } addrs && addrs.Any(VpnAddress)) return true;
        // a PPP link or an IP tunnel that is not one of the built-in ones above
        if (n.Facts.Type is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel) return true;
        if (n.Facts.IfType is 23 or 131) return true;
        return false;
    }

    /// <summary>The adapter one route goes out of is a VPN.</summary>
    public static bool RouteIsVpn(string? routeId, IReadOnlyList<AdapterInfo> all)
    {
        if (routeId is null) return false;
        var nic = all.FirstOrDefault(n => n.Id == routeId);
        return nic is not null && IsVpnAdapter(nic);
    }
}
