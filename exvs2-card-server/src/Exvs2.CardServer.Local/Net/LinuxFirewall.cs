using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Local.Net;

/// <summary>One suggested allow-command the operator can copy. The Client never runs it.</summary>
public sealed record FirewallAllowCommand(string Tool, string Command);

/// <summary>
/// [2026-11-27] Read-only look at ufw / firewalld config (no root). When the default input policy drops packets and
/// UDP 48000 plus 49000–49015 aren't allowed from the cab subnet, the cab can start and reach the card server but
/// never find the LM (21-31). Tests pass a snapshot; production reads the usual files and, for firewalld, a pid file.
/// </summary>
public sealed record LinuxFirewallSnapshot(
    bool UfwEnabled,
    string? UfwDefaultInput,
    string? UfwUserRules,
    bool FirewalldRunning,
    string? FirewalldZoneXml);

public sealed record LinuxFirewallHint(bool LikelyBlocked, string? Tool, IReadOnlyList<string> Commands, string Message)
{
    public static readonly LinuxFirewallHint None = new(false, null, Array.Empty<string>(), "");
}

public static class LinuxFirewall
{
    public const int SessionPort = 48000, DiscoveryPort = 49000, DiscoverySeats = 16;

    /// <summary>Load a snapshot from this machine. Never throws; missing or unreadable files count as unknown (not blocked).</summary>
    public static LinuxFirewallSnapshot ReadHost()
    {
        var ufwOn = EnabledYes(ReadText("/etc/ufw/ufw.conf"));
        var input = DefaultInput(ReadText("/etc/default/ufw"));
        var rules = ReadText("/etc/ufw/user.rules") ?? ReadText("/etc/ufw/user6.rules");
        var fdRun = File.Exists("/run/firewalld/firewalld.pid") || File.Exists("/var/run/firewalld/firewalld.pid");
        var zone = "public";
        var conf = ReadText("/etc/firewalld/firewalld.conf");
        if (conf is not null)
        {
            var m = Regex.Match(conf, @"(?im)^\s*DefaultZone\s*=\s*([A-Za-z0-9_.-]+)\s*$");
            if (m.Success) zone = m.Groups[1].Value;
        }
        var xml = ReadText($"/etc/firewalld/zones/{zone}.xml") ?? ReadText("/etc/firewalld/zones/public.xml");
        return new(ufwOn, input, rules, fdRun, xml);
    }

    public static LinuxFirewallHint Inspect(LinuxFirewallSnapshot snap, string? cabCidr, int sessionPort = SessionPort, int discoveryPort = DiscoveryPort, int seats = DiscoverySeats)
    {
        seats = seats is < 1 or > 16 ? DiscoverySeats : seats;
        var discLast = discoveryPort + seats - 1;
        if (snap.UfwEnabled && IsDrop(snap.UfwDefaultInput))
        {
            if (!UdpAllowed(snap.UfwUserRules ?? "", cabCidr, sessionPort) || !UdpRangeAllowed(snap.UfwUserRules ?? "", cabCidr, discoveryPort, discLast))
                return new(true, "ufw", UfwCommands(cabCidr, sessionPort, discoveryPort, discLast),
                    "This PC's firewall (ufw) looks set to block the LM's UDP ports from the cab's network. That can show as 21-31 after the cab starts. Run these commands, then press Start LM (the Client never runs them):");
        }
        if (snap.FirewalldRunning)
        {
            if (!FirewalldAllows(snap.FirewalldZoneXml ?? "", cabCidr, sessionPort, discoveryPort, discLast))
                return new(true, "firewalld", FirewalldCommands(cabCidr, sessionPort, discoveryPort, discLast),
                    "This PC's firewall (firewalld) looks set to block the LM's UDP ports from the cab's network. That can show as 21-31 after the cab starts. Run these commands, then press Start LM (the Client never runs them):");
        }
        return LinuxFirewallHint.None;
    }

    public static IReadOnlyList<string> UfwCommands(string? cabCidr, int sessionPort, int discoveryPort, int discLast)
    {
        var from = string.IsNullOrWhiteSpace(cabCidr) ? "any" : cabCidr;
        return new[]
        {
            $"sudo ufw allow proto udp from {from} to any port {sessionPort}",
            $"sudo ufw allow proto udp from {from} to any port {discoveryPort}:{discLast}",
            "sudo ufw reload",
        };
    }

    public static IReadOnlyList<string> FirewalldCommands(string? cabCidr, int sessionPort, int discoveryPort, int discLast)
    {
        if (string.IsNullOrWhiteSpace(cabCidr))
        {
            return new[]
            {
                $"sudo firewall-cmd --permanent --add-port={sessionPort}/udp",
                $"sudo firewall-cmd --permanent --add-port={discoveryPort}-{discLast}/udp",
                "sudo firewall-cmd --reload",
            };
        }
        return new[]
        {
            $"sudo firewall-cmd --permanent --add-rich-rule='rule family=ipv4 source address={cabCidr} port port={sessionPort} protocol=udp accept'",
            $"sudo firewall-cmd --permanent --add-rich-rule='rule family=ipv4 source address={cabCidr} port port={discoveryPort}-{discLast} protocol=udp accept'",
            "sudo firewall-cmd --reload",
        };
    }

    internal static bool UdpAllowed(string rules, string? cabCidr, int port) => UdpRangeAllowed(rules, cabCidr, port, port);

    internal static bool UdpRangeAllowed(string rules, string? cabCidr, int first, int last)
    {
        foreach (var raw in rules.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || !line.StartsWith("-A ufw-user-input", StringComparison.Ordinal)) continue;
            if (!line.Contains("-j ACCEPT", StringComparison.OrdinalIgnoreCase)) continue;
            if (!ProtoOk(line)) continue;
            if (!SourceOk(line, cabCidr)) continue;
            if (!PortCovers(line, first, last)) continue;
            return true;
        }
        return false;
    }

    internal static bool FirewalldAllows(string xml, string? cabCidr, int sessionPort, int discFirst, int discLast)
    {
        if (string.IsNullOrWhiteSpace(xml)) return false;
        try
        {
            var doc = XDocument.Parse(xml, LoadOptions.None);
            var root = doc.Root;
            if (root is null) return false;
            bool portOpen(int a, int b)
            {
                foreach (var p in root.Elements().Where(e => e.Name.LocalName == "port"))
                {
                    if (!string.Equals((string?)p.Attribute("protocol"), "udp", StringComparison.OrdinalIgnoreCase)) continue;
                    if (ParsePortSpan((string?)p.Attribute("port"), out var x, out var y) && x <= a && y >= b) return true;
                }
                foreach (var rule in root.Elements().Where(e => e.Name.LocalName == "rule"))
                {
                    if (rule.Elements().All(e => e.Name.LocalName != "accept")) continue;
                    var fam = (string?)rule.Attribute("family");
                    if (fam is { Length: > 0 } && !fam.Equals("ipv4", StringComparison.OrdinalIgnoreCase)) continue;
                    var src = rule.Elements().FirstOrDefault(e => e.Name.LocalName == "source");
                    var addr = (string?)src?.Attribute("address");
                    if (src is not null && !SourceContains(addr, cabCidr)) continue;
                    foreach (var p in rule.Elements().Where(e => e.Name.LocalName == "port"))
                    {
                        if (!string.Equals((string?)p.Attribute("protocol"), "udp", StringComparison.OrdinalIgnoreCase)) continue;
                        if (ParsePortSpan((string?)p.Attribute("port"), out var x, out var y) && x <= a && y >= b) return true;
                    }
                }
                return false;
            }
            return portOpen(sessionPort, sessionPort) && portOpen(discFirst, discLast);
        }
        catch (Exception) { return false; }
    }

    private static bool ProtoOk(string line)
    {
        var m = Regex.Match(line, @"\s-p\s+(\w+)");
        return !m.Success || m.Groups[1].Value.Equals("udp", StringComparison.OrdinalIgnoreCase) || m.Groups[1].Value.Equals("any", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SourceOk(string line, string? cabCidr)
    {
        var m = Regex.Match(line, @"\s-s\s+(\S+)");
        return !m.Success || SourceContains(m.Groups[1].Value, cabCidr);
    }

    private static bool PortCovers(string line, int first, int last)
    {
        var m = Regex.Match(line, @"--dport\s+(\d+)(?::(\d+))?");
        if (!m.Success) return true; // no port = all ports
        var a = int.Parse(m.Groups[1].Value);
        var b = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : a;
        return a <= first && b >= last;
    }

    private static bool ParsePortSpan(string? s, out int a, out int b)
    {
        a = b = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var parts = s.Split('-', 2);
        if (!int.TryParse(parts[0], out a)) return false;
        b = parts.Length == 2 && int.TryParse(parts[1], out var y) ? y : a;
        return true;
    }

    /// <summary>True when the rule's source includes the whole cab subnet (or any source, or the cab CIDR is unknown and the source is any).</summary>
    internal static bool SourceContains(string? ruleCidr, string? cabCidr)
    {
        if (string.IsNullOrWhiteSpace(ruleCidr) || ruleCidr is "0.0.0.0/0" or "any") return true;
        if (string.IsNullOrWhiteSpace(cabCidr)) return false;
        if (!TryCidr(ruleCidr, out var rNet, out var rPrefix) || !TryCidr(cabCidr, out var cNet, out var cPrefix)) return false;
        if (cPrefix < rPrefix) return false;
        return LmLanPick.OnSubnet(cNet, rNet, rPrefix);
    }

    internal static bool TryCidr(string s, out IPAddress network, out int prefix)
    {
        network = IPAddress.None; prefix = 0;
        var p = s.Trim().Split('/', 2);
        if (!IPAddress.TryParse(p[0], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        prefix = p.Length == 2 && int.TryParse(p[1], out var n) && n is >= 0 and <= 32 ? n : 32;
        var b = ip.GetAddressBytes();
        uint v = (uint)((b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]);
        uint mask = prefix == 0 ? 0u : prefix == 32 ? uint.MaxValue : uint.MaxValue << (32 - prefix);
        v &= mask;
        network = new IPAddress(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
        return true;
    }

    public static string? CidrOf(IPAddress address, int prefix)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return null;
        var p = prefix is > 0 and <= 32 ? prefix : 24;
        if (!TryCidr($"{address}/{p}", out var net, out var n)) return null;
        return $"{net}/{n}";
    }

    private static bool IsDrop(string? policy) =>
        policy is not null && (policy.Equals("DROP", StringComparison.OrdinalIgnoreCase) || policy.Equals("REJECT", StringComparison.OrdinalIgnoreCase));

    private static bool EnabledYes(string? conf) =>
        conf is not null && Regex.IsMatch(conf, @"(?im)^\s*ENABLED\s*=\s*yes\s*$");

    private static string? DefaultInput(string? conf)
    {
        if (conf is null) return null;
        var m = Regex.Match(conf, @"(?im)^\s*DEFAULT_INPUT_POLICY\s*=\s*""?([A-Za-z]+)""?\s*$");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string? ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    /// <summary>[2026-11-30] pkexec lines for the operator-confirmed apply. The Client never runs sudo itself.</summary>
    public static IReadOnlyList<string> PkexecCommands(LinuxFirewallHint hint)
    {
        if (!hint.LikelyBlocked || hint.Commands.Count == 0) return Array.Empty<string>();
        return hint.Commands
            .Select(c => c.StartsWith("sudo ", StringComparison.Ordinal) ? "pkexec " + c["sudo ".Length..] : c)
            .ToList();
    }
}
