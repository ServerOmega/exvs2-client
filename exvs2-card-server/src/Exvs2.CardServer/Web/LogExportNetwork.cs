using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-14] The network facts a "the cab can't reach the LM" report needs, for the log export's system-info file: the Windows Firewall
/// state per profile, which network profile (Public or Private) the connection is on, the adapters that are up and any VPN adapter among them.
/// Reading only, best effort: a miss becomes "unknown" and a throw never fails the export. IPs are masked here (only the range is named, never
/// the address); no MACs, no names of networks you joined, no user names.
/// </summary>
public static class LogExportNetwork
{
    public const string Unknown = "unknown";

    public sealed record AdapterInfo(string Name, string Kind, string Description, IReadOnlyList<string> Addresses, bool HasGateway, bool Ipv6, bool IsVpn, string? VpnWhy);
    public sealed record FirewallInfo(string? Domain, string? Private, string? Public);
    public sealed record NetworkSnapshot(FirewallInfo? Firewall, IReadOnlyList<(string Adapter, string Category)> Profiles, IReadOnlyList<AdapterInfo> Adapters, bool IsWindows);

    /// <summary>Test seam: returns this snapshot instead of probing the machine.</summary>
    public static Func<NetworkSnapshot>? SnapshotOverride { get; set; }
    /// <summary>Test seam: the PowerShell output for the connection profiles.</summary>
    public static Func<string, IReadOnlyList<string>, int, string?>? RunOverride { get; set; }
    /// <summary>Test seam: a registry reader (subkey, value name) for the firewall policy.</summary>
    public static Func<string, string, int?>? RegistryOverride { get; set; }

    public const int CommandTimeoutMs = 6000;

    public static NetworkSnapshot Collect()
    {
        if (SnapshotOverride is { } o)
        {
            try { return o(); } catch { return Blank(); }
        }
        try { return Probe(); } catch { return Blank(); }
    }

    public static NetworkSnapshot Blank() => new(null, Array.Empty<(string, string)>(), Array.Empty<AdapterInfo>(), OperatingSystem.IsWindows());

    static NetworkSnapshot Probe()
    {
        var win = OperatingSystem.IsWindows();
        FirewallInfo? fw = null;
        var profiles = new List<(string, string)>();
        if (win)
        {
            try { fw = Firewall(); } catch { }
            try { profiles.AddRange(Profiles()); } catch { }
        }
        IReadOnlyList<AdapterInfo> adapters;
        try { adapters = Adapters(); } catch { adapters = Array.Empty<AdapterInfo>(); }
        return new NetworkSnapshot(fw, profiles, adapters, win);
    }

    public static void Append(StringBuilder sb, NetworkSnapshot n)
    {
        sb.AppendLine("Network (for firewall and VPN problems):");
        if (n.IsWindows)
        {
            var f = n.Firewall;
            sb.AppendLine("  Windows Firewall: Domain " + OnOff(f?.Domain) + ", Private " + OnOff(f?.Private) + ", Public " + OnOff(f?.Public));
            if (n.Profiles.Count == 0) sb.AppendLine("  Network profile in use: " + Unknown);
            else foreach (var (adapter, cat) in n.Profiles)
                sb.AppendLine("  Network profile in use: " + (string.IsNullOrWhiteSpace(adapter) ? "" : adapter.Trim() + " = ") + cat);
        }
        else sb.AppendLine("  Windows Firewall: not applicable on this system");
        sb.AppendLine("  Adapters that are up:");
        var real = n.Adapters.Where(a => !a.IsVpn).ToList();
        if (real.Count == 0) sb.AppendLine("    " + Unknown);
        else foreach (var a in real) sb.AppendLine("    " + AdapterLine(a));
        var vpn = n.Adapters.Where(a => a.IsVpn).ToList();
        sb.AppendLine("  VPN adapters that are up: " + (vpn.Count == 0 ? "none" : ""));
        foreach (var a in vpn) sb.AppendLine("    " + AdapterLine(a) + " (" + (a.VpnWhy ?? "VPN") + ")");
    }

    static string OnOff(string? s) => string.IsNullOrWhiteSpace(s) ? Unknown : s;

    static string AdapterLine(AdapterInfo a)
    {
        var desc = string.IsNullOrWhiteSpace(a.Description) || a.Description.Equals(a.Name, StringComparison.OrdinalIgnoreCase) ? "" : " [" + a.Description.Trim() + "]";
        var ips = a.Addresses.Count == 0 ? "no IPv4 address" : string.Join(", ", a.Addresses);
        return a.Name.Trim() + " (" + a.Kind + ")" + desc + ": " + ips + ", gateway " + (a.HasGateway ? "yes" : "no") + (a.Ipv6 ? ", IPv6 yes" : "");
    }

    // ---- masking -----------------------------------------------------------------------------------------------------------

    /// <summary>Names the range of an IPv4 address and hides the rest: "192.168.x.x/24 (private)". A public address is never shown.</summary>
    public static string MaskV4(IPAddress ip, int prefix)
    {
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return "IPv6 (hidden)";
        var p = prefix is > 0 and <= 32 ? "/" + prefix : "";
        if (b[0] == 10) return "10.x.x.x" + p + " (private)";
        if (b[0] == 172 && b[1] is >= 16 and <= 31) return "172." + b[1] + ".x.x" + p + " (private)";
        if (b[0] == 192 && b[1] == 168) return "192.168.x.x" + p + " (private)";
        if (b[0] == 169 && b[1] == 254) return "169.254.x.x (self-assigned: no router answered)";
        if (b[0] == 100 && b[1] is >= 64 and <= 127) return "100." + (b[1] & 0xC0) + "-127.x.x" + p + " (shared / Tailscale range)";
        if (b[0] == 26) return "26.x.x.x" + p + " (Radmin VPN range)";
        if (b[0] == 25) return "25.x.x.x" + p + " (Hamachi range)";
        return "public address (hidden)";
    }

    static readonly string[] VpnWords =
    {
        "vpn", "tap-windows", "tap-", "wintun", "wireguard", "openvpn", "nordlynx", "nordvpn", "proton", "mullvad", "surfshark", "expressvpn",
        "radmin", "hamachi", "tailscale", "zerotier", "anyconnect", "fortinet", "forticlient", "globalprotect", "pulse secure", "cloudflare warp",
        "warp", "windscribe", "privateinternetaccess", "pia ", "softether", "ivpn", "wan miniport (pptp", "wan miniport (l2tp", "wan miniport (sstp",
    };

    /// <summary>Why this adapter looks like a VPN, or null: its description / name, its address range (Radmin, Hamachi, Tailscale), or a PPP link.</summary>
    public static string? VpnWhy(string name, string description, NetworkInterfaceType type, IEnumerable<IPAddress> addresses)
    {
        var hay = (name + " " + description).ToLowerInvariant();
        foreach (var w in VpnWords) if (hay.Contains(w, StringComparison.Ordinal)) return "name looks like a VPN";
        foreach (var a in addresses)
            if (a.AddressFamily == AddressFamily.InterNetwork && Exvs2.CardServer.Local.Net.CabIpRepair.IsVpnAddress(a.ToString())) return "address in a VPN range";
        if (type == NetworkInterfaceType.Ppp) return "PPP link";
        return null;
    }

    static string KindOf(NetworkInterfaceType t) => t switch
    {
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.GigabitEthernet => "Ethernet",
        NetworkInterfaceType.Wireless80211 => "Wi-Fi",
        NetworkInterfaceType.Ppp => "PPP",
        NetworkInterfaceType.Tunnel => "Tunnel",
        _ => t.ToString(),
    };

    static IReadOnlyList<AdapterInfo> Adapters()
    {
        var list = new List<AdapterInfo>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); } catch { continue; }
            var v4 = props.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork).ToList();
            var v6 = props.UnicastAddresses.Any(u => u.Address.AddressFamily == AddressFamily.InterNetworkV6 && !u.Address.IsIPv6LinkLocal);
            var gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            string desc = ""; try { desc = nic.Description ?? ""; } catch { }
            var why = VpnWhy(nic.Name, desc, nic.NetworkInterfaceType, v4.Select(u => u.Address));
            // Teredo / ISATAP / 6to4 are Windows' own IPv6 tunnels, not a player's VPN.
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel && v4.Count == 0 && why is null) continue;
            list.Add(new AdapterInfo(nic.Name, KindOf(nic.NetworkInterfaceType), desc,
                v4.Select(u => MaskV4(u.Address, u.PrefixLength)).ToList(), gw, v6, why is not null, why));
        }
        return list;
    }

    // ---- Windows ------------------------------------------------------------------------------------------------------------

    const string PolicyKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\";

    [SupportedOSPlatform("windows")]
    static FirewallInfo Firewall() => new(
        Profile("DomainProfile"), Profile("StandardProfile"), Profile("PublicProfile"));

    [SupportedOSPlatform("windows")]
    static string? Profile(string name)
    {
        int? v;
        if (RegistryOverride is { } o) v = o(PolicyKey + name, "EnableFirewall");
        else
        {
            try { using var k = Registry.LocalMachine.OpenSubKey(PolicyKey + name); v = k?.GetValue("EnableFirewall") is int i ? i : null; }
            catch { v = null; }
        }
        return v is null ? null : v != 0 ? "on" : "off";
    }

    [SupportedOSPlatform("windows")]
    static IReadOnlyList<(string, string)> Profiles()
    {
        const string script =
            "Get-NetConnectionProfile | ForEach-Object { [pscustomobject]@{ n = [string]$_.InterfaceAlias; c = [string]$_.NetworkCategory } } | ConvertTo-Json -Compress";
        var args = new[] { "-NoProfile", "-NonInteractive", "-Command", script };
        var text = RunOverride is { } o ? o("powershell", args, CommandTimeoutMs) : HostProcess.Run("powershell", args, CommandTimeoutMs);
        return ParseProfiles(text);
    }

    /// <summary>Parses the PowerShell output (one object or an array) into (adapter, category). DomainAuthenticated reads as "Domain".</summary>
    public static IReadOnlyList<(string Adapter, string Category)> ParseProfiles(string? text)
    {
        var list = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        try
        {
            using var doc = JsonDocument.Parse(text.Trim());
            void One(JsonElement e)
            {
                if (e.ValueKind != JsonValueKind.Object) return;
                var n = e.TryGetProperty("n", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString() ?? "" : "";
                var c = e.TryGetProperty("c", out var cp) && cp.ValueKind == JsonValueKind.String ? cp.GetString() ?? "" : "";
                if (c.Length == 0) return;
                list.Add((n, c.StartsWith("Domain", StringComparison.OrdinalIgnoreCase) ? "Domain" : c));
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Array) foreach (var e in doc.RootElement.EnumerateArray()) One(e);
            else One(doc.RootElement);
        }
        catch (JsonException) { }
        return list;
    }
}
