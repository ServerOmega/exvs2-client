using System.Net;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-02 auto network] The pure planner: the cab and LM follow the network, the firewall is part of setup, the LM never
/// takes a cab's address, and what the Client added to a network that's gone is taken back.</summary>
public class AutoNetworkTests
{
    static IPAddress Ip(string s) => IPAddress.Parse(s);
    static LmLanCandidate Nic(string iface, string ip, int prefix = 24, int order = 0) => new(iface, Ip(ip), prefix, true, true, false, order, "Ethernet");
    static IReadOnlyDictionary<string, IPAddress> Gw(params (string, string)[] g) => g.ToDictionary(x => x.Item1, x => Ip(x.Item2));
    static readonly LinuxFirewallHint Blocked = new(true, "ufw", new[] { "sudo ufw allow from 192.168.43.0/24 to any port 48000 proto udp" }, "blocked");

    static NetSnapshot Hotspot() => new("wlan0", "192.168.43.20", 24, "192.168.43.1", "Pixel hotspot");
    static NetSnapshot Home() => new("wlan0", "192.168.1.69", 24, "192.168.1.1", "Home WiFi");

    static AutoNetworkInput Input(NetSnapshot? snap, IReadOnlyList<LmLanCandidate> adapters, AutoNetworkState? st = null, string saved = "auto", string? bound = null,
        string cab = "192.168.1.69", string lm = "192.168.1.245", LinuxFirewallHint? fw = null, bool windows = false) =>
        new(snap, adapters, st ?? new AutoNetworkState(), new[] { new QuickFolderIn("/cabs/V29", "V29", true, cab, lm, "127.0.0.1:28080", 1) },
            saved, bound, 28080, windows, fw ?? LinuxFirewallHint.None, WindowsFirewallHint.None);

    // ---- which network is this PC on ----

    [Fact]
    public void The_main_network_is_the_adapter_with_a_router_and_the_address_on_the_routers_subnet()
    {
        var adapters = new[] { Nic("wlan0", "192.168.1.245", order: 0), Nic("wlan0", "192.168.43.20", order: 1), Nic("tun0", "10.8.0.2", order: 2) };
        var snap = AutoNetwork.Take(adapters, Gw(("wlan0", "192.168.43.1")), _ => "Pixel hotspot")!;
        Assert.Equal("wlan0", snap.Interface);
        Assert.Equal("192.168.43.20", snap.Address);   // the stale 192.168.1.245 left on the adapter is not "the" address
        Assert.Equal("192.168.43.0/24", snap.Subnet);
        Assert.Equal("Pixel hotspot", snap.Profile);
        Assert.Equal(new[] { "192.168.1.245" }, AutoNetwork.StaleOnLink(adapters, snap).Select(c => c.Address.ToString()));
        Assert.DoesNotContain(AutoNetwork.Clean(adapters, snap), c => c.Address.ToString() == "192.168.1.245");
    }

    [Fact]
    public void A_hotspot_that_reuses_the_wifi_name_still_counts_as_another_network()
    {
        var a = new NetSnapshot("wlan0", "192.168.43.20", 24, "192.168.43.1", "Phone");
        var b = new NetSnapshot("wlan0", "172.20.10.4", 28, "172.20.10.1", "Phone");
        Assert.NotEqual(a.Key, b.Key);
        Assert.Null(AutoNetwork.Take(Array.Empty<LmLanCandidate>(), Gw(), _ => null));
    }

    // ---- moving to another network ----

    [Theory]
    [InlineData("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter")]
    [InlineData("Wi-Fi", "Wi-Fi")]
    public void A_shared_address_on_an_unrouted_adapter_is_replanned_even_when_it_still_exists(string oldInterface, string description)
    {
        var snap = new NetSnapshot("Ethernet", "192.168.4.33", 24, "192.168.4.1", "");
        var old = Nic(oldInterface, "192.168.144.1") with { Description = description };
        var d = AutoNetwork.Decide(Input(snap, new[] { old, Nic("Ethernet", snap.Address, order: 1) },
            saved: "192.168.144.1", bound: "192.168.144.1", cab: "192.168.144.1", lm: "192.168.144.1", windows: true));
        Assert.False(d.Consistent);
        Assert.True(d.NeedsFolderWrite);
        Assert.True(d.NeedsLmRebind);
        Assert.True(d.ResetLanIp);
        Assert.Equal(snap.Address, d.Plan!.Folders.Single().PcbIp);
        Assert.Equal(snap.Address, d.Plan.LmIp);
        Assert.Empty(d.Plan.AddressesToAdd);
    }

    [Fact]
    public void The_OS_route_wins_over_another_adapters_gateway_and_listing_order()
    {
        var adapters = new[] { Nic("Ethernet", "192.168.4.33"), Nic("Wi-Fi", "192.168.1.20", order: 1), Nic("Wi-Fi", "192.168.1.21", order: 2) };
        var routed = AutoNetwork.RoutedAdapters(adapters, Ip("192.168.1.20"));
        var snap = AutoNetwork.Take(routed, Gw(("Ethernet", "192.168.4.1"), ("Wi-Fi", "192.168.1.1")), _ => null)!;
        Assert.Equal("Wi-Fi", snap.Interface);
        Assert.Equal("192.168.1.20", snap.Address);
        Assert.Equal(2, routed.Count);
    }

    [Theory]
    [InlineData("Tailscale", "Tailscale Tunnel", "100.64.0.2")]
    [InlineData("VPN", "WireGuard Tunnel", "10.8.0.2")]
    public void A_VPN_default_route_uses_the_physical_adapter_that_has_a_gateway(string iface, string description, string address)
    {
        var adapters = new[] { Nic(iface, address) with { Description = description }, Nic("Ethernet", "192.168.4.33", order: 1) };
        var gws = Gw(("Ethernet", "192.168.4.1"), (iface, address));
        var routed = AutoNetwork.RoutedAdapters(adapters, Ip(address), gws);
        Assert.Equal(new[] { "192.168.4.33" }, routed.Select(c => c.Address.ToString()));
        Assert.Equal("Ethernet", AutoNetwork.Take(routed, gws, _ => null)!.Interface);
        Assert.NotEmpty(AutoNetwork.RoutedAdapters(adapters, null, gws));
    }

    [Fact]
    public void A_Hyper_V_external_switch_is_used_when_it_is_the_hosts_working_connection()
    {
        var host = Nic("vEthernet (External)", "192.168.4.33") with { Description = "Hyper-V Virtual Ethernet Adapter" };
        var adapters = new[] { host };
        var gws = Gw(("vEthernet (External)", "192.168.4.1"));
        var routed = AutoNetwork.RoutedAdapters(adapters, host.Address, gws);
        Assert.Equal(new[] { "192.168.4.33" }, routed.Select(c => c.Address.ToString()));
        var snap = AutoNetwork.Take(adapters, gws, _ => null);
        Assert.NotNull(snap);
        Assert.Equal("vEthernet (External)", snap!.Interface);
        Assert.Equal("192.168.4.33", snap.Address);
        Assert.Equal("192.168.4.33", AutoNetwork.Clean(adapters, snap).Single().Address.ToString());
    }

    [Fact]
    public void A_VPN_route_does_not_hide_Ethernet_when_Hyper_V_is_also_present()
    {
        var adapters = new[]
        {
            Nic("vEthernet (Default Switch)", "192.168.144.1") with { Description = "Hyper-V Virtual Ethernet Adapter" },
            Nic("Tailscale", "100.64.0.2", order: 1) with { Description = "Tailscale Tunnel" },
            Nic("Ethernet", "192.168.4.33", order: 2),
        };
        var routed = AutoNetwork.RoutedAdapters(adapters, Ip("100.64.0.2"), Gw(("Ethernet", "192.168.4.1")));
        Assert.Equal(new[] { "192.168.4.33" }, routed.Select(c => c.Address.ToString()));
    }

    [Theory]
    [InlineData("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", "192.168.144.1")]
    [InlineData("Ethernet 2", "VMware Virtual Ethernet Adapter", "192.168.80.10")]
    [InlineData("Ethernet 3", "VirtualBox Host-Only Ethernet Adapter", "192.168.56.10")]
    public void Only_a_virtual_adapter_still_counts_as_this_pcs_network(string iface, string description, string address)
    {
        var adapters = new[] { Nic(iface, address) with { Description = description } };
        var gws = Gw((iface, "192.168.144.1"));
        var routed = AutoNetwork.RoutedAdapters(adapters, Ip(address), gws);
        Assert.Single(routed);
        Assert.Equal(address, routed[0].Address.ToString());
        var snap = AutoNetwork.Take(adapters, gws, _ => null);
        Assert.NotNull(snap);
        Assert.Equal(iface, snap!.Interface);
        Assert.Equal(address, snap.Address);
    }

    [Fact]
    public void Moving_to_a_hotspot_replans_cab_to_the_current_address_and_lm_to_a_free_one_on_that_subnet()
    {
        var st = new AutoNetworkState { Key = Home().Key, Added = { new AddedAddress("192.168.1.245", "wlan0", "Home WiFi", "192.168.1.0/24", 24, DateTimeOffset.UtcNow) } };
        var adapters = new[] { Nic("wlan0", "192.168.1.245", order: 0), Nic("wlan0", "192.168.43.20", order: 1) };
        var d = AutoNetwork.Decide(Input(Hotspot(), adapters, st, saved: "192.168.1.245", bound: "192.168.1.245"));
        Assert.True(d.Applicable);
        Assert.True(d.NetworkChanged);
        Assert.NotNull(d.Plan);
        var f = d.Plan!.Folders.Single();
        Assert.Equal("192.168.43.20", f.PcbIp);                        // the cab: this PC's current address
        Assert.Equal("192.168.43.20", f.LmIp);                         // one cab: the stand-in shares that address
        Assert.Equal(f.LmIp, d.Plan.LmIp);
        Assert.Equal(LmNetworkMode.SingleIp, d.Plan.Mode);
        Assert.Empty(d.Plan.AddressesToAdd);                           // no extra address, no administrator prompt
        Assert.True(d.NeedsFolderWrite);
        Assert.False(d.NeedsAddresses);
        Assert.False(d.NeedsAdmin);
        Assert.True(d.NeedsLmRebind);                                  // the LM was bound to the old network's address
        Assert.True(d.ResetLanIp);                                     // the saved address is stale: back to Auto
        Assert.Equal(new[] { "192.168.1.245" }, d.StaleToRemove.Select(a => a.Ip));
    }

    [Fact]
    public void A_saved_lm_address_that_is_a_cabs_is_reset_and_the_lm_is_never_planned_on_a_cab_address()
    {
        var adapters = new[] { Nic("wlan0", "192.168.1.69"), Nic("wlan0", "192.168.1.245", order: 1) };
        var d = AutoNetwork.Decide(Input(Home(), adapters, saved: "192.168.1.69", bound: "192.168.1.69"));
        Assert.True(d.Applicable);
        Assert.NotEqual(d.Plan!.Folders[0].PcbIp, d.Plan.LmIp);
        Assert.True(d.ResetLanIp);
        Assert.True(d.NeedsLmRebind);
    }

    [Fact]
    public void Same_network_and_everything_right_changes_nothing()
    {
        var adapters = new[] { Nic("wlan0", "192.168.1.69"), Nic("wlan0", "192.168.1.245", order: 1) };
        var st = new AutoNetworkState { Key = Home().Key };
        var d = AutoNetwork.Decide(Input(Home(), adapters, st, bound: "192.168.1.245"));
        Assert.True(d.Applicable);
        Assert.False(d.NetworkChanged);
        Assert.False(d.Needed);
        Assert.Null(d.Line);
    }

    [Fact]
    public void Loopback_one_cab_moves_to_this_PCs_address_once_a_network_exists()
    {
        var d = AutoNetwork.Decide(Input(Hotspot(), new[] { Nic("wlan0", "192.168.43.20") }, cab: "127.0.0.3", lm: "127.0.0.2"));
        Assert.True(d.Applicable);
        Assert.False(d.Consistent);
        Assert.True(d.NeedsFolderWrite);
        Assert.False(d.NeedsAdmin);
        Assert.NotNull(d.Plan);
        Assert.Equal("192.168.43.20", d.Plan.Folders[0].PcbIp);
        Assert.Equal("192.168.43.20", d.Plan.Folders[0].LmIp);
    }

    [Fact]
    public void No_network_is_one_plain_line()
    {
        var d = AutoNetwork.Decide(Input(null, Array.Empty<LmLanCandidate>()));
        Assert.True(d.Applicable);
        Assert.Equal(AutoNetwork.NoNetwork, d.Line);
        Assert.DoesNotContain("\n", d.Line);
    }

    // ---- the firewall ----

    [Fact]
    public void A_blocking_firewall_is_part_of_the_decision_and_the_line_mentions_21_01()
    {
        var adapters = new[] { Nic("wlan0", "192.168.43.20"), Nic("wlan0", "192.168.43.21", order: 1) };
        var d = AutoNetwork.Decide(Input(Hotspot(), adapters, cab: "192.168.43.20", lm: "192.168.43.21", fw: Blocked));
        Assert.True(d.FirewallBlocked);
        Assert.Equal(AutoNetwork.FirewallBlockedLinux, d.Line);
        Assert.Contains("21-01", d.Line);
        Assert.Single(d.FirewallCommands);
        Assert.True(d.NeedsAdmin);
        // an unknown (not positively blocked) Windows firewall never blocks Play
        var w = AutoNetwork.Decide(Input(Hotspot(), adapters, cab: "192.168.43.20", lm: "192.168.43.21", windows: true));
        Assert.False(w.FirewallBlocked);
        Assert.Contains("21-01", AutoNetwork.FirewallLine(windows: true));
    }

    [Fact]
    public void Windows_address_changes_wait_for_the_player_instead_of_changing_the_adapter_silently()
    {
        var adapters = new[] { Nic("Wi-Fi", "192.168.43.20") };
        var d = AutoNetwork.Decide(Input(new NetSnapshot("Wi-Fi", "192.168.43.20", 24, "192.168.43.1", "Pixel"), adapters, windows: true));
        Assert.False(d.NeedsAddresses);                                 // one cab shares this PC's address
        Assert.False(d.NeedsAdmin);
        Assert.Null(d.Line);
        Assert.Equal("192.168.43.20", d.Plan!.LmIp);
        Assert.Equal("192.168.43.20", d.Plan.Folders[0].PcbIp);
        var moved = AutoNetwork.Decide(Input(new NetSnapshot("Wi-Fi", "192.168.43.20", 24, "192.168.43.1", "Pixel"), adapters, new AutoNetworkState { Key = "Wi-Fi|192.168.1.0/24|192.168.1.1|Home" }, windows: true));
        Assert.False(moved.NeedsAddresses);
        Assert.False(moved.NeedsAdmin);
        Assert.Null(moved.Line);
        Assert.True(moved.NetworkChanged);
    }

    // ---- what the Client added to a network that's gone ----

    [Fact]
    public void Added_addresses_are_stale_when_the_connection_or_the_subnet_changed_but_never_on_the_current_network()
    {
        var snap = Hotspot();
        var st = new AutoNetworkState
        {
            Added =
            {
                new AddedAddress("192.168.1.245", "wlan0", "Home WiFi", "192.168.1.0/24", 24, DateTimeOffset.UtcNow),      // other profile
                new AddedAddress("172.20.10.9", "wlan0", "Pixel hotspot", "172.20.10.0/28", 28, DateTimeOffset.UtcNow),   // same name, another range
                new AddedAddress("192.168.43.21", "wlan0", "Pixel hotspot", "192.168.43.0/24", 24, DateTimeOffset.UtcNow), // current
                new AddedAddress("10.0.0.5", "eth0", "", "10.0.0.0/24", 24, DateTimeOffset.UtcNow),                      // no profile: untouched
            },
        };
        var d = AutoNetwork.Decide(Input(snap, new[] { Nic("wlan0", "192.168.43.20"), Nic("wlan0", "192.168.43.21", order: 1) }, st, cab: "192.168.43.20", lm: "192.168.43.21"));
        Assert.Equal(new[] { "192.168.1.245", "172.20.10.9" }, d.StaleToRemove.Select(a => a.Ip).OrderByDescending(x => x));
    }

    [Fact]
    public void State_round_trips_and_a_broken_file_is_an_empty_state()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-an-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            Assert.Empty(AutoNetwork.LoadState(dir).Added);
            var st = new AutoNetworkState { Key = "k", Added = { new AddedAddress("1.2.3.4", "wlan0", "P", "1.2.3.0/24", 24, DateTimeOffset.UnixEpoch) } };
            AutoNetwork.SaveState(dir, st);
            var back = AutoNetwork.LoadState(dir);
            Assert.Equal("k", back.Key);
            Assert.Equal("1.2.3.4", back.Added.Single().Ip);
            File.WriteAllText(AutoNetwork.StatePath(dir), "{nope");
            Assert.Null(AutoNetwork.LoadState(dir).Key);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ---- probes ----

    [Fact]
    public void The_probes_read_the_connection_name_and_the_wifi_name()
    {
        Assert.Equal("Pixel 7 hotspot", AutoNetwork.ParseNmcliProfile("Wired:eth0\nPixel 7 hotspot:wlan0\nlo:lo\n", "wlan0"));
        Assert.Equal("My: Net", AutoNetwork.ParseNmcliProfile("My\\: Net:wlan0\n", "wlan0"));
        Assert.Null(AutoNetwork.ParseNmcliProfile("Wired:eth0\n", "wlan0"));
        Assert.Equal("Pixel", AutoNetwork.ParseNetshSsid("    Name : Wi-Fi\r\n    SSID                   : Pixel\r\n    BSSID                  : aa:bb\r\n"));
        Assert.Null(AutoNetwork.ParseNetshSsid("There is no wireless interface on the system."));
    }

    // ---- the LM never takes a cab's address ----

    static LmLanCandidate N(string ip, int order = 0) => Nic("eth", ip, order: order);
    static LmFolderLan Folder(string cab, string lm) => new(cab, lm);

    [Fact]
    public void A_saved_lm_address_equal_to_a_cabs_is_ignored_with_one_line_and_the_automatic_pick_is_used()
    {
        var r = LmLanPick.Choose("192.168.0.10", new[] { N("192.168.0.10"), N("192.168.0.21", 1) }, new[] { Folder("192.168.0.10", "192.168.0.21") });
        Assert.Equal(Ip("192.168.0.21"), r.Address);
        Assert.NotEqual(LmLanPickKind.Manual, r.Kind);
        Assert.Equal(LmLanPick.IgnoredCab, r.Ignored);
        Assert.False(r.WarnsCabCollision);
        Assert.Contains(LmLanPick.IgnoredCab, r.StatusWhy);
    }

    [Fact]
    public void With_no_second_address_the_lm_is_not_bound_to_the_cab_at_all()
    {
        var r = LmLanPick.Choose("192.168.0.10", new[] { N("192.168.0.10") }, new[] { Folder("192.168.0.10", "192.168.0.21") });
        Assert.NotEqual(Ip("192.168.0.10"), r.Address);
        Assert.NotNull(r.Ignored);
    }

    [Fact]
    public void The_one_cab_shared_address_setup_is_not_a_clash_and_a_normal_manual_address_is_untouched()
    {
        var shared = LmLanPick.Choose("192.168.0.10", new[] { N("192.168.0.10") }, new[] { Folder("192.168.0.10", "192.168.0.10") });
        Assert.Equal(LmLanPickKind.Manual, shared.Kind);
        Assert.Null(shared.Ignored);
        var normal = LmLanPick.Choose("192.168.0.21", new[] { N("192.168.0.10"), N("192.168.0.21", 1) }, new[] { Folder("192.168.0.10", "192.168.0.21") });
        Assert.Equal(LmLanPickKind.Manual, normal.Kind);
        Assert.Null(normal.Ignored);
    }

    [Fact]
    public void IsCabAddress_matches_cabs_only()
    {
        var folders = new[] { Folder("192.168.0.10", "192.168.0.21"), Folder("192.168.0.11", "192.168.0.21") };
        Assert.True(LmLanPick.IsCabAddress("192.168.0.11", folders));
        Assert.False(LmLanPick.IsCabAddress("192.168.0.21", folders));
        Assert.False(LmLanPick.IsCabAddress("auto", folders));
        Assert.False(LmLanPick.IsCabAddress("127.0.0.3", new[] { Folder("127.0.0.3", "127.0.0.2") }));
        Assert.False(LmLanPick.IsCabAddress("192.168.0.10", new[] { Folder("192.168.0.10", "192.168.0.10") }));
        // one ticked cab already sharing the address is Single IP, even with an unticked second folder
        var ticked = new LmFolderLan("192.168.0.10", "192.168.0.10", "Test", Play: true);
        var unticked = new LmFolderLan("192.168.0.11", "192.168.0.10", "V29", Play: false);
        Assert.False(LmLanPick.IsCabAddress("192.168.0.10", new[] { ticked, unticked }));
        Assert.True(LmLanPick.IsCabAddress("192.168.0.10", new[] { ticked, unticked with { Play = true } }));
        Assert.False(LmLanPick.IsCabAddress("192.168.0.11", new[] { ticked, unticked }));   // unticked cab's address is not a clash
        Assert.False(LmLanPick.IsCabAddress("192.168.0.10", new[] { ticked with { Play = false }, unticked }));   // none ticked: none count
    }

    [Fact]
    public void A_cabs_own_address_is_labelled_used_by_that_cab()
    {
        var folders = new[] { new LmFolderLan("192.168.1.245", "192.168.1.245", "V29"), new LmFolderLan("192.168.1.71", "192.168.1.245", "V29_P2") };
        Assert.Equal("used by Cab 1", LmLanPick.UsedByLabel(folders, "192.168.1.245"));
        Assert.Equal("used by Cab 2", LmLanPick.UsedByLabel(folders, "192.168.1.71"));
        Assert.Equal("used by Cab 1 and Cab 2", LmLanPick.UsedByLabel(new[] { folders[0], folders[0] with { Name = "Copy" } }, "192.168.1.245"));
        Assert.Null(LmLanPick.UsedByLabel(folders, "192.168.1.1"));
    }

    [Fact]
    public void Clash_warning_is_only_for_official_or_two_ticked_cabs_on_the_same_address()
    {
        var one = new[] { new LmFolderLan("192.168.1.245", "192.168.1.245", "V29", Play: true) };
        var twoSame = new[] { one[0], new LmFolderLan("192.168.1.245", "192.168.1.245", "V29_P2", Play: true) };
        var twoDiff = new[] { one[0], new LmFolderLan("192.168.1.71", "192.168.1.245", "V29_P2", Play: true) };
        Assert.Null(LmLanPick.ClashWarning(LmMode.Local, one, "192.168.1.245"));
        Assert.Null(LmLanPick.ClashWarning(LmMode.Local, twoDiff, "192.168.1.245"));
        Assert.Equal("That address is used by more than one cab, so the LM can't share it.", LmLanPick.ClashWarning(LmMode.Local, twoSame, "192.168.1.245"));
        Assert.Equal("The Official LM can't use a cab's own address.", LmLanPick.ClashWarning(LmMode.Official, one, "192.168.1.245"));
        Assert.Null(LmLanPick.ClashWarning(LmMode.Official, one, "auto"));
        Assert.Null(LmLanPick.ClashWarning(LmMode.Official, one, "192.168.1.1"));
    }

    // ---- taking back what the Client added ----

    sealed class Nm
    {
        public readonly List<string> Calls = new();
        public string Addresses = "192.168.1.69/24, 192.168.1.245/24";
        public int ModifyExit;
        public ProcRunner Run => (file, args, _, _) =>
        {
            Calls.Add(file + " " + string.Join(" ", args));
            if (file == "nmcli" && args.Contains("ipv4.addresses") && args[0] == "-t") return Task.FromResult(new ProcResult(0, "ipv4.addresses:" + Addresses + "\n", ""));
            if (file == "nmcli" && args[0] == "connection" && args[1] == "show") return Task.FromResult(new ProcResult(0, "connection.id: Home WiFi\n", ""));
            if (file == "nmcli" && args[0] == "connection" && args[1] == "modify") return Task.FromResult(new ProcResult(ModifyExit, "", ModifyExit == 0 ? "" : "Error: not authorized"));
            return Task.FromResult(new ProcResult(0, "", ""));
        };
    }

    [Fact]
    public async Task Taking_back_removes_only_the_named_address_from_the_named_connection_and_backs_it_up_first()
    {
        var nm = new Nm(); var dir = Path.Combine(Path.GetTempPath(), "exvs2-an-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var o = await LmAddressSetup.RemoveFromProfileAsync("Home WiFi", new[] { Ip("192.168.1.245") }, dir, nm.Run, reapplyIface: null, now: new DateTime(2026, 12, 2, 20, 0, 0));
            Assert.True(o.Ok);
            Assert.Contains("nmcli connection modify Home WiFi ipv4.addresses 192.168.1.69/24", nm.Calls);
            Assert.DoesNotContain(nm.Calls, c => c.StartsWith("nmcli device reapply"));   // not the active connection: nothing to re-apply
            Assert.DoesNotContain(nm.Calls, c => c.StartsWith("pkexec") || c.StartsWith("sudo"));
            Assert.True(File.Exists(o.BackupFile));
            var again = await new Func<Task<LmAddressOutcome>>(() => LmAddressSetup.RemoveFromProfileAsync("Home WiFi", new[] { Ip("10.9.9.9") }, dir, nm.Run, null))();
            Assert.True(again.Ok);   // not there: nothing to do
            Assert.DoesNotContain(nm.Calls.Skip(4), c => c.Contains("connection modify"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task A_refused_take_back_changes_nothing_and_says_so_in_one_line()
    {
        var nm = new Nm { ModifyExit = 1 }; var dir = Path.Combine(Path.GetTempPath(), "exvs2-an-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var o = await LmAddressSetup.RemoveFromProfileAsync("Home WiFi", new[] { Ip("192.168.1.245") }, dir, nm.Run, "wlan0");
            Assert.False(o.Ok);
            Assert.DoesNotContain("\n", o.Message);
            Assert.DoesNotContain(nm.Calls, c => c.StartsWith("nmcli device reapply"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void What_an_address_change_wrote_is_exactly_the_new_entries()
    {
        Assert.Equal(new[] { "192.168.43.21" }, LmAddressSetup.WrittenBy("192.168.43.20/24", "192.168.43.20/24, 192.168.43.21/24"));
        // the main address pinned first counts as written too, so it is taken back with the rest
        Assert.Equal(new[] { "192.168.43.20", "192.168.43.21" }, LmAddressSetup.WrittenBy("", "192.168.43.20/24, 192.168.43.21/24"));
    }

    // ---- [2026-12-02] a setup that already fits is adopted, never "fixed" ----

    /// <summary>The Windows game PC that reported the false "Your network changed": one static Ethernet adapter with the LM's and four
    /// cabs' addresses, a test loopback adapter and a VPN, and a mix of cabs on the LAN and on 127.0.0.x.</summary>
    static IReadOnlyList<LmLanCandidate> GamePc() => new[]
    {
        Nic("Ethernet", "192.168.1.245", order: 0), Nic("Ethernet", "192.168.1.69", order: 1), Nic("Ethernet", "192.168.1.71", order: 2),
        Nic("Ethernet", "192.168.1.72", order: 3), Nic("Ethernet", "192.168.1.73", order: 4),
        Nic("Ethernet", "192.168.1.74", order: 5),
        Nic("LM-Test", "10.245.0.2", order: 5), Nic("LM-Test", "10.245.0.69", order: 6), Nic("N2N", "10.10.0.2", order: 7),
    };
    static NetSnapshot GamePcNet() => new("Ethernet", "192.168.1.245", 24, "192.168.1.254", "");
    static QuickFolderIn[] MixedFolders() => new[]
    {
        new QuickFolderIn("/g/Test", "Test", true, "192.168.1.245", "127.0.0.2", "127.0.0.1:28080", 1),
        new QuickFolderIn("/g/V29", "V29", true, "192.168.1.69", "127.0.0.2", "127.0.0.1:28080", 1),
        new QuickFolderIn("/g/P2", "P2", true, "127.0.0.4", "127.0.0.2", "127.0.0.1:28080", 2),
        new QuickFolderIn("/g/P3", "P3", true, "127.0.0.5", "127.0.0.2", "127.0.0.1:28080", 3),
        new QuickFolderIn("/g/P4", "P4", true, "127.0.0.6", "127.0.0.2", "127.0.0.1:28080", 4),
    };
    /// <summary>Same PC once every cab uses an address this PC already has, and the LM is a dedicated one of them.</summary>
    static QuickFolderIn[] FitFolders() => new[]
    {
        new QuickFolderIn("/g/Test", "Test", true, "192.168.1.245", "192.168.1.73", "127.0.0.1:28080", 1),
        new QuickFolderIn("/g/V29", "V29", true, "192.168.1.69", "192.168.1.73", "127.0.0.1:28080", 1),
        new QuickFolderIn("/g/P2", "P2", true, "192.168.1.71", "192.168.1.73", "127.0.0.1:28080", 2),
        new QuickFolderIn("/g/P3", "P3", true, "192.168.1.72", "192.168.1.73", "127.0.0.1:28080", 3),
        new QuickFolderIn("/g/P4", "P4", true, "192.168.1.74", "192.168.1.73", "127.0.0.1:28080", 4),
    };

    [Fact]
    public void A_first_run_on_a_pc_whose_files_already_fit_changes_nothing_and_never_blocks_play()
    {
        var d = AutoNetwork.Decide(new(GamePcNet(), GamePc(), new AutoNetworkState(), FitFolders(), "192.168.1.73", null, 28080, true, LinuxFirewallHint.None, WindowsFirewallHint.None));
        Assert.True(d.Consistent);
        Assert.False(d.NeedsAddresses);
        Assert.False(d.NeedsFolderWrite);
        Assert.False(d.NeedsLmRebind);
        Assert.False(d.NeedsAdmin);
        Assert.False(d.Needed);
        Assert.Null(d.Line);
        Assert.False(d.ResetLanIp);   // .73 is this PC's own address and no cab's: left alone
    }

    [Fact]
    public void A_router_or_gateway_change_alone_is_not_a_reason_to_rewrite_a_setup_that_still_fits()
    {
        var st = new AutoNetworkState { Key = "Ethernet|192.168.1.0/24|192.168.1.1|" };   // other router before
        var d = AutoNetwork.Decide(new(GamePcNet(), GamePc(), st, FitFolders(), "auto", null, 28080, true, LinuxFirewallHint.None, WindowsFirewallHint.None));
        Assert.True(d.NetworkChanged);
        Assert.True(d.Consistent);
        Assert.False(d.Needed);
        Assert.Null(d.Line);
    }

    [Fact]
    public void Consistency_needs_every_address_on_this_pc_one_lm_address_that_is_no_cabs_and_unique_cabs()
    {
        var local = new HashSet<string> { "192.168.1.69", "192.168.1.245", "192.168.1.71" };
        QuickFolderIn F(string cab, string lm) => new("/g/" + cab, cab, true, cab, lm, null, 1);
        Assert.True(AutoNetwork.IsConsistent(new[] { F("192.168.1.69", "192.168.1.245"), F("192.168.1.71", "192.168.1.245") }, local));
        Assert.False(AutoNetwork.IsConsistent(new[] { F("127.0.0.3", "127.0.0.2"), F("192.168.1.69", "127.0.0.2") }, local)); // loopback is not on any adapter the game can bind
        Assert.True(AutoNetwork.IsConsistent(new[] { F("192.168.1.69", "192.168.1.69") }, local));                        // one cab sharing its address
        Assert.False(AutoNetwork.IsConsistent(new[] { F("192.168.1.69", "192.168.1.69"), F("192.168.1.71", "192.168.1.69") }, local)); // LM on a cab's address
        Assert.False(AutoNetwork.IsConsistent(new[] { F("192.168.43.20", "192.168.1.245") }, local));                      // cab address not on this PC
        Assert.False(AutoNetwork.IsConsistent(new[] { F("192.168.1.69", "192.168.1.245"), F("192.168.1.71", "127.0.0.2") }, local)); // two different LMs
        Assert.False(AutoNetwork.IsConsistent(new[] { F("192.168.1.69", "192.168.1.245"), F("192.168.1.69", "192.168.1.245") }, local)); // two cabs, one address
        Assert.False(AutoNetwork.IsConsistent(new[] { new QuickFolderIn("/g/x", "x", true, null, "192.168.1.245", null, 1) }, local));      // no cab address yet
    }

    [Fact]
    public void A_stale_saved_lm_address_is_reset_quietly_without_rewriting_files_and_a_running_lm_on_a_cab_address_is_moved()
    {
        var adapters = new[] { Nic("wlan0", "192.168.1.69"), Nic("wlan0", "192.168.1.245", order: 1) };
        var d = AutoNetwork.Decide(Input(Home(), adapters, new AutoNetworkState { Key = Home().Key }, saved: "192.168.1.69", bound: "192.168.1.69"));
        Assert.True(d.Consistent);
        Assert.True(d.ResetLanIp);
        Assert.True(d.NeedsLmRebind);
        Assert.False(d.NeedsFolderWrite);
        var gone = AutoNetwork.Decide(Input(Home(), adapters, saved: "10.9.9.9"));
        Assert.True(gone.ResetLanIp);
    }

    [Fact]
    public void Addresses_the_files_still_use_are_never_taken_back_as_stale()
    {
        var st = new AutoNetworkState { Added = { new AddedAddress("192.168.1.245", "eth0", "Old profile", "192.168.1.0/24", 24, DateTimeOffset.UtcNow) } };
        var adapters = new[] { Nic("wlan0", "192.168.1.69"), Nic("wlan0", "192.168.1.245", order: 1) };
        var d = AutoNetwork.Decide(Input(Home(), adapters, st));
        Assert.True(d.Consistent);
        Assert.Empty(d.StaleToRemove);   // lmnfig.ini still says .245
    }

    [Fact]
    public void A_one_cab_setup_that_does_not_yet_fit_shares_this_pcs_address_and_adds_none()
    {
        var adapters = new[] { Nic("wlan0", "192.168.1.69") };
        var d = AutoNetwork.Decide(Input(Home(), adapters, cab: "10.9.9.9", lm: "10.9.9.8"));
        Assert.False(d.Consistent);
        Assert.True(d.Plan!.CanApply, string.Join(" ", d.Plan.Problems));
        Assert.Equal(LmNetworkMode.SingleIp, d.Plan.Mode);
        Assert.Equal("192.168.1.69", d.Plan.LmIp);
        Assert.Equal("192.168.1.69", d.Plan.Folders[0].PcbIp);
        Assert.Empty(d.Plan.AddressesToAdd);
        Assert.False(d.NeedsAddresses);
        Assert.False(d.NeedsAdmin);
        Assert.True(d.NeedsFolderWrite);
        Assert.True(d.Plan.SharedIpReuse);
    }

    // ---- [2026-12-08] the stand-in LM follows the cabs' LM address ----

    [Fact]
    public void A_consistent_setup_whose_stand_in_is_still_on_an_address_this_pc_lost_asks_for_an_lm_rebind()
    {
        // Multi-cab IPs moved this PC to .245, .246, .70, .71; the cabs' lmnfig.ini files name .245; the stand-in still has .69.
        var adapters = new[] { Nic("eth0", "192.168.1.245"), Nic("eth0", "192.168.1.246", order: 1), Nic("eth0", "192.168.1.70", order: 2), Nic("eth0", "192.168.1.71", order: 3) };
        var folders = new[]
        {
            new QuickFolderIn("/g/c1", "Cab 1", true, "192.168.1.70", "192.168.1.245", null, 1),
            new QuickFolderIn("/g/c2", "Cab 2", true, "192.168.1.246", "192.168.1.245", null, 2),
            new QuickFolderIn("/g/c3", "Cab 3", true, "192.168.1.71", "192.168.1.245", null, 3),
        };
        var snap = new NetSnapshot("eth0", "192.168.1.245", 24, "192.168.1.1", "");
        var d = AutoNetwork.Decide(new(snap, adapters, new AutoNetworkState { Key = snap.Key }, folders, "auto", "192.168.1.69", 28080, true, LinuxFirewallHint.None, WindowsFirewallHint.None));
        Assert.True(d.Consistent);
        Assert.False(d.NeedsFolderWrite);
        Assert.True(d.NeedsLmRebind);
    }

    [Fact]
    public void A_consistent_setup_whose_stand_in_is_on_another_live_address_than_the_cabs_lm_asks_for_an_lm_rebind_unless_the_player_saved_it()
    {
        var adapters = new[] { Nic("eth0", "192.168.1.69"), Nic("eth0", "192.168.1.245", order: 1), Nic("eth0", "192.168.1.71", order: 2), Nic("eth0", "192.168.1.80", order: 3) };
        var folders = new[]
        {
            new QuickFolderIn("/g/c1", "Cab 1", true, "192.168.1.69", "192.168.1.245", null, 1),
            new QuickFolderIn("/g/c2", "Cab 2", true, "192.168.1.71", "192.168.1.245", null, 2),
        };
        var snap = new NetSnapshot("eth0", "192.168.1.69", 24, "192.168.1.1", "");
        AutoNetworkDecision D(string saved) => AutoNetwork.Decide(new(snap, adapters, new AutoNetworkState { Key = snap.Key }, folders, saved, "192.168.1.80", 28080, false, LinuxFirewallHint.None, WindowsFirewallHint.None));
        var auto = D("auto");
        Assert.True(auto.Consistent);
        Assert.True(auto.NeedsLmRebind);          // bound .80 is on this PC but isn't the LM address the cabs name (.245)
        var savedPick = D("192.168.1.80");
        Assert.False(savedPick.NeedsLmRebind);    // the player saved .80 and it is still on this PC: kept
    }
}
