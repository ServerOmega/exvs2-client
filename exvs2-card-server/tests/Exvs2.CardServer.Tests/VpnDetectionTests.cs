using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

// [2026-12-20 VPN tag / filter] VPN detection from the adapter the game's routes go out of (before virtual adapters are
// followed to the real NIC), the Players list / Current room vpn flag, and the "Exclude VPN users" preference store.
public sealed class VpnDetectionTests
{
    private static NicFacts Win(string desc, int ifType, int medium, bool hardware, NetworkInterfaceType type = NetworkInterfaceType.Unknown) =>
        new(type, desc, IfType: ifType, Medium: medium, Hardware: hardware);

    private static readonly AdapterInfo Realtek = new("4", Win("Realtek PCIe 2.5GbE Family Controller", 6, 14, true), HasIp: true, HasGateway: true);
    private static readonly AdapterInfo WifiCard = new("9", Win("Intel(R) Wi-Fi 6 AX201", 71, 9, true), HasIp: true, HasGateway: true);
    private static readonly AdapterInfo Docker = new("20", Win("Docker Desktop vEthernet", 6, 14, false), HasIp: true);
    private static readonly AdapterInfo HyperV = new("21", Win("Hyper-V Virtual Ethernet Adapter", 6, 14, false), HasIp: true);
    private static readonly AdapterInfo Vmware = new("22", Win("VMware Virtual Ethernet Adapter for VMnet8", 6, 14, false), HasIp: true);
    private static readonly AdapterInfo Wsl = new("23", Win("Hyper-V Virtual Ethernet Adapter #2 (WSL)", 6, 14, false), HasIp: true);
    private static readonly AdapterInfo Teredo = new("11", Win("Microsoft Teredo Tunneling Adapter", 131, 0, false), HasIp: true);
    private static readonly AdapterInfo Loop = new("1", Win("Software Loopback Interface 1", 24, 0, false));

    [Theory]
    [InlineData("WireGuard Tunnel", 53, "5")]
    [InlineData("TAP-Windows Adapter V9", 53, "6")]
    [InlineData("Wintun Userspace Tunnel", 53, "7")]
    [InlineData("OpenVPN Data Channel Offload", 53, "8")]
    [InlineData("Tailscale Tunnel", 53, "10")]
    [InlineData("ZeroTier Virtual Port", 53, "12")]
    [InlineData("Radmin VPN Adapter", 6, "13")]
    [InlineData("LogMeIn Hamachi Virtual Ethernet Adapter", 6, "14")]
    [InlineData("NordLynx Tunnel", 53, "15")]
    [InlineData("ProtonVPN Tunnel", 53, "16")]
    [InlineData("Cloudflare WARP Interface Tunnel", 53, "17")]
    [InlineData("Cisco AnyConnect Secure Mobility Client Virtual Miniport Adapter", 6, "18")]
    [InlineData("PANGP Virtual Ethernet Adapter", 6, "19")]
    [InlineData("Mullvad Tunnel", 53, "24")]
    [InlineData("WAN Miniport (IKEv2)", 23, "25")]
    public void Active_vpn_adapters_are_detected(string desc, int ifType, string id)
    {
        var vpn = new AdapterInfo(id, Win(desc, ifType, 0, false), HasIp: true);
        var all = new[] { Realtek, WifiCard, Docker, Vmware, Wsl, Teredo, Loop, vpn };
        using var link = new GameLink(resolve: _ => null, watch: false, routeFor: _ => id, nics: () => all);
        Assert.True(link.DetectVpn(new (string, string?)[] { ("internet", "192.0.2.1") }));
        // the wired / Wi-Fi word is still decided as before (the VPN is followed to the real NICs under it: worst of Ethernet and Wi-Fi)
        Assert.Equal("wifi", link.Detect(new[] { ("internet", (string?)"192.0.2.1") }, out _));
        using var ethOnly = new GameLink(resolve: _ => null, watch: false, routeFor: _ => id, nics: () => new[] { Realtek, vpn });
        Assert.Equal("wired", ethOnly.Detect(new[] { ("internet", (string?)"192.0.2.1") }, out _));
        Assert.True(ethOnly.DetectVpn(new (string, string?)[] { ("internet", "192.0.2.1") }));
    }

    [Fact]
    public void Ppp_and_linux_tunnel_routes_are_detected()
    {
        var ppp = new AdapterInfo("30", Win("", 23, 0, false, NetworkInterfaceType.Ppp), HasIp: true);
        Assert.True(VpnDetect.IsVpnAdapter(ppp));
        foreach (var name in new[] { "wg0", "tun0", "tap0", "utun3", "tailscale0", "zt5u4abc", "nordlynx", "proton0" })
            Assert.True(VpnDetect.IsVpnAdapter(new AdapterInfo(name, Win("", 0, -1, false))), name);
        // a Linux wired / Wi-Fi name is not a tunnel
        foreach (var name in new[] { "eth0", "enp3s0", "wlan0", "wlp2s0", "br0" })
            Assert.False(VpnDetect.IsVpnAdapter(new AdapterInfo(name, Win("", 6, 14, true))), name);
    }

    [Fact]
    public void Unused_docker_vmware_wsl_hyperv_and_teredo_adapters_do_not_count()
    {
        var wg = new AdapterInfo("31", Win("WireGuard Tunnel", 53, 0, false), HasIp: true, Up: false);   // installed, not carrying the route
        var all = new[] { Realtek, Docker, Vmware, Wsl, HyperV, Teredo, Loop, wg };
        using var link = new GameLink(resolve: _ => null, watch: false, routeFor: _ => "4", nics: () => all);
        Assert.False(link.DetectVpn(new (string, string?)[] { ("matchmaker", "mm.example"), ("internet", "192.0.2.1") }));
        foreach (var n in new[] { Docker, Vmware, Wsl, HyperV, Teredo, Loop, Realtek, WifiCard })
            Assert.False(VpnDetect.IsVpnAdapter(n), n.Facts.Description);
        // a route out of the Hyper-V switch itself is still not a VPN
        using var hv = new GameLink(resolve: _ => null, watch: false, routeFor: _ => "21", nics: () => all);
        Assert.False(hv.DetectVpn(new (string, string?)[] { ("internet", "192.0.2.1") }));
    }

    [Fact]
    public void Only_the_routes_the_game_uses_count_and_a_radmin_address_on_the_route_counts()
    {
        var wg = new AdapterInfo("31", Win("WireGuard Tunnel", 53, 0, false), HasIp: true);
        var all = new[] { Realtek, wg };
        // split tunnel: the matchmaker goes through the VPN, the default route stays on Ethernet
        using var split = new GameLink(resolve: h => IPAddress.Parse(h == "mm" ? "198.51.100.9" : "192.0.2.1"), watch: false,
            routeFor: ip => ip.ToString() == "198.51.100.9" ? "31" : "4", nics: () => all);
        Assert.True(split.DetectVpn(new (string, string?)[] { ("matchmaker", "mm"), ("internet", "192.0.2.1") }));

        var radmin = Realtek with { Addresses = new[] { IPAddress.Parse("26.4.5.6") } };
        Assert.True(VpnDetect.IsVpnAdapter(radmin));
        // carrier-grade NAT (100.64/10) on a home connection is not a VPN
        Assert.False(VpnDetect.IsVpnAdapter(Realtek with { Addresses = new[] { IPAddress.Parse("100.70.1.2") } }));
        // PPPoE home internet is not a VPN
        Assert.False(VpnDetect.IsVpnAdapter(new AdapterInfo("40", Win("WAN Miniport (PPPOE)", 23, 0, false, NetworkInterfaceType.Ppp))));
    }

    [Fact]
    public void Player_list_rows_read_vpn_only_when_the_server_says_true()
    {
        Assert.True(PlayerListClient.Clean(new JsonObject { ["name"] = "A", ["state"] = "idle", ["vpn"] = true }).Vpn);
        Assert.False(PlayerListClient.Clean(new JsonObject { ["name"] = "A", ["state"] = "idle" }).Vpn);
        Assert.False(PlayerListClient.Clean(new JsonObject { ["name"] = "A", ["state"] = "idle", ["vpn"] = "yes" }).Vpn);
    }

    [Fact]
    public void Exclude_vpn_is_saved_in_connection_filter_json_and_survives_a_reload()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vpn-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var s = new ConnFilterStore(dir);
            Assert.False(s.Prefs(1).ExcludeVpn);
            s.Set(1, ConnPrefs.Default with { ExcludeVpn = true });   // kept even though every other choice is the default
            Assert.True(new ConnFilterStore(dir).Prefs(1).ExcludeVpn);
            Assert.Contains("excludeVpn", File.ReadAllText(Path.Combine(dir, "connection-filter.json")), StringComparison.OrdinalIgnoreCase);
            s.Set(1, s.Prefs(1) with { ExcludeVpn = false });
            Assert.False(new ConnFilterStore(dir).Prefs(1).ExcludeVpn);
            // an older file without the key reads as off
            File.WriteAllText(Path.Combine(dir, "connection-filter.json"), "{\"2\":{\"filter\":\"wired-only\",\"strictWired\":true}}");
            var p = new ConnFilterStore(dir).Prefs(2);
            Assert.True(p.StrictWired);
            Assert.False(p.ExcludeVpn);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Presence_report_serializes_vpn_and_exclude_vpn()
    {
        var r = new PresenceReport(1, "A", false, "wired", "stable") { Vpn = true, ExcludeVpn = true };
        Assert.True(r.Vpn);
        Assert.True(r.ExcludeVpn);
        var json = JsonSerializer.Serialize(new { vpn = r.Vpn, excludeVpn = r.ExcludeVpn });
        Assert.Contains("\"vpn\":true", json);
    }

    [Fact]
    public void Ui_shows_the_vpn_tag_and_the_exclude_toggle_and_all_languages_have_the_words()
    {
        var root = FindWwwroot();
        var parity = File.ReadAllText(Path.Combine(root, "parity.js"));
        Assert.Contains("p.vpn", parity);
        Assert.Contains("data-pl-vpn", parity);
        var room = File.ReadAllText(Path.Combine(root, "room.js"));
        Assert.Contains("s.vpn", room);
        var card = File.ReadAllText(Path.Combine(root, "cardedit.js"));
        Assert.Contains("Exclude VPN users", card);
        Assert.Contains("excludeVpn: excludeVpn.get()", card);
        foreach (var loc in new[] { "en", "es", "ja", "ko", "pt", "zh-Hans", "zh-Hant" })
        {
            var o = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "i18n", loc + ".json")))!.AsObject();
            foreach (var k in new[] { "extra.pl_vpn", "extra.pl_vpn_tip", "extra.conn_exclude_vpn", "extra.conn_exclude_vpn_note", "extra.conn_this_pc_vpn" })
                Assert.False(string.IsNullOrWhiteSpace((string?)o[k]), loc + " " + k);
        }
    }

    private static string FindWwwroot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null)
        {
            var p = Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Web", "wwwroot");
            if (Directory.Exists(p)) return p;
            d = d.Parent;
        }
        throw new DirectoryNotFoundException("wwwroot");
    }
}
