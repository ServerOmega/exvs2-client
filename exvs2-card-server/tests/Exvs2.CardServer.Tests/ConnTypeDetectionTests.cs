using System.Net;
using System.Net.NetworkInformation;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

// [2026-11-22] Connection-type badge: ifType / NDIS medium mapping, following virtual adapters to the real NIC,
// last-good caching, the shown word, and the MIB_IF_ROW2 parser.
public sealed class ConnTypeDetectionTests
{
    private static NicFacts Win(string desc, int ifType, int medium, bool hardware, bool wlan = false) =>
        new(NetworkInterfaceType.Unknown, desc, IsWlan: wlan, IfType: ifType, Medium: medium, Hardware: hardware);

    [Theory]
    // the owner's PC: Realtek 2.5GbE, ifType 6, NDIS 802.3, hardware
    [InlineData("Realtek PCIe 2.5GbE Family Controller", 6, 14, true, false, "wired")]
    [InlineData("Intel(R) Ethernet Controller I225-V", 6, 0, true, false, "wired")]        // 2.5GbE driver leaving the medium Unspecified
    [InlineData("Aquantia AQtion 10Gbit Network Adapter", 6, 14, true, false, "wired")]
    [InlineData("Realtek USB GbE Family Controller", 6, 14, true, false, "wired")]          // Ethernet over USB
    [InlineData("Intel(R) Wi-Fi 6E AX211 160MHz", 71, 9, true, false, "wifi")]
    [InlineData("Generic USB adapter", 6, 9, true, false, "wifi")]                          // Native 802.11 medium, says Ethernet
    [InlineData("Generic USB adapter", 6, 0, true, true, "wifi")]                           // only wlanapi knows
    [InlineData("Remote NDIS based Internet Sharing Device", 6, 14, true, false, "unknown")] // phone tethering
    [InlineData("TP-Link AV600 Powerline", 6, 4, true, false, "unknown")]
    [InlineData("Bluetooth Device (Personal Area Network)", 6, 10, false, false, "unknown")]
    [InlineData("TAP-Windows Adapter V9", 53, 0, false, false, "unknown")]                  // N2N on its own
    [InlineData("Hyper-V Virtual Ethernet Adapter", 6, 14, false, false, "unknown")]
    [InlineData("WAN Miniport (IP)", 6, 0, false, false, "unknown")]
    [InlineData("Microsoft Teredo Tunneling Adapter", 131, 0, false, false, "unknown")]
    [InlineData("Software Loopback Interface 1", 24, 0, false, false, "unknown")]
    [InlineData("Microsoft Kernel Debug Network Adapter", 6, 14, false, false, "unknown")]
    [InlineData("Some NIC", 0, -1, true, false, "unknown")]
    public void ClassifyByIfTypeAndMedium(string desc, int ifType, int medium, bool hw, bool wlan, string want) =>
        Assert.Equal(want, GameLink.Classify(Win(desc, ifType, medium, hw, wlan)));

    [Fact]
    public void LegacyFactsStillClassify()
    {
        Assert.Equal("wired", GameLink.Classify(new NicFacts(NetworkInterfaceType.Ethernet, "Realtek PCIe GbE")));
        Assert.Equal("wifi", GameLink.Classify(new NicFacts(NetworkInterfaceType.Wireless80211, "x")));
    }

    private static readonly AdapterInfo Realtek = new("4", Win("Realtek PCIe 2.5GbE Family Controller", 6, 14, true), HasIp: true, HasGateway: true);
    private static readonly AdapterInfo WifiCard = new("9", Win("Intel(R) Wi-Fi 6 AX201", 71, 9, true), HasIp: true, HasGateway: true);
    private static readonly AdapterInfo N2N = new("13", Win("TAP-Windows Adapter V9", 53, 0, false), HasIp: true);
    private static readonly AdapterInfo Loop = new("1", Win("Software Loopback Interface 1", 24, 0, false));
    private static readonly AdapterInfo Teredo = new("11", Win("Microsoft Teredo Tunneling Adapter", 131, 0, false), HasIp: true);
    private static readonly AdapterInfo WanIp = new("12", Win("WAN Miniport (IP)", 6, 0, false), HasIp: false);

    [Fact]
    public void OwnersPcIsWired()
    {
        // what the owner's PC reports: everything (cab IPs, LM IP, default route) on the Realtek, N2N disabled
        var all = new[] { Realtek, Loop, Teredo, WanIp, N2N with { Up = false } };
        Assert.Equal("wired", GameLink.Follow(Realtek, all));
    }

    [Fact]
    public void VpnOrN2NIsFollowedToTheNicWithTheGateway()
    {
        Assert.Equal("wired", GameLink.Follow(N2N, new[] { Realtek, N2N, Loop }));
        Assert.Equal("wifi", GameLink.Follow(N2N, new[] { WifiCard, N2N, Loop }));
        Assert.Equal("wifi", GameLink.Follow(N2N, new[] { Realtek, WifiCard, N2N }));          // two uplinks: the worst
        Assert.Equal("unknown", GameLink.Follow(N2N, new[] { N2N, Loop }));                    // nothing real under it
        Assert.Equal("wired", GameLink.Follow(N2N, new[] { Realtek, WifiCard with { Up = false }, N2N }));
    }

    [Fact]
    public void HyperVSwitchIsFollowedToTheBoundNic()
    {
        var vEth = new AdapterInfo("20", Win("Hyper-V Virtual Ethernet Adapter", 6, 14, false), HasIp: true, HasGateway: true);
        var boundNic = Realtek with { HasIp = false, HasGateway = false };   // bound to the switch: no IP of its own
        var otherWifi = WifiCard with { HasIp = true };                       // a second NIC with its own IP isn't under the switch
        Assert.Equal("wired", GameLink.Follow(vEth, new[] { vEth, boundNic, otherWifi }));
        var boundWifi = WifiCard with { HasIp = false, HasGateway = false };
        Assert.Equal("wifi", GameLink.Follow(vEth, new[] { vEth, boundWifi }));
        Assert.Equal("unknown", GameLink.Follow(vEth, new[] { vEth }));
        // a VPN on top of an external switch: VPN → switch with the gateway → NIC under it
        Assert.Equal("wired", GameLink.Follow(N2N, new[] { N2N, vEth, boundNic }));
    }

    [Fact]
    public void LinuxBridgeAndBondUseTheirMembers()
    {
        var eth0 = new AdapterInfo("eth0", new NicFacts(NetworkInterfaceType.Ethernet, ""), HasIp: false);
        var wlan0 = new AdapterInfo("wlan0", new NicFacts(NetworkInterfaceType.Ethernet, "", IsWlan: true), HasIp: true, HasGateway: true);
        var br0 = new AdapterInfo("br0", new NicFacts(NetworkInterfaceType.Ethernet, "", IsVirtual: true), HasIp: true, HasGateway: true, Members: new[] { "eth0" });
        Assert.Equal("wired", GameLink.Follow(br0, new[] { br0, eth0, wlan0 }));
        var tether = new AdapterInfo("usb0", new NicFacts(NetworkInterfaceType.Ethernet, "", IsTether: true), HasGateway: true);
        Assert.Equal("unknown", GameLink.Follow(tether, new[] { tether, eth0 }));   // tethering is an answer, not a layer
    }

    [Fact]
    public void DetectUsesTheRouteAdapterAndKeepsTheLastGoodValue()
    {
        var now = DateTimeOffset.Parse("2026-11-22T13:00:00Z");
        string? route = "4";
        using var link = new GameLink(resolve: _ => null, watch: false, routeFor: _ => route, nics: () => new[] { Realtek, N2N, Loop }, now: () => now);
        var targets = new (string, string?)[] { ("matchmaker", "198.51.100.10"), ("internet (players)", "192.0.2.1") };
        Assert.Equal("wired", link.Detect(targets, out var routes));
        Assert.All(routes, r => Assert.Equal("wired", r.Kind));
        // adapter flapping: the OS has no route for a moment → keep "wired", not Unknown
        route = null; link.Invalidate();
        Assert.Equal("wired", link.Detect(targets, out routes));
        Assert.All(routes, r => Assert.Equal("unknown", r.Kind));
        // ...but only for a while
        now += GameLink.KeepLastGoodFor + TimeSpan.FromSeconds(1); link.Invalidate();
        Assert.Equal("unknown", link.Detect(targets, out _));
        // the game traffic moved to N2N: followed to the Realtek under it
        route = "13"; link.Invalidate();
        Assert.Equal("wired", link.Detect(targets, out _));
    }

    [Fact]
    public void ShownWordKeepsWiredWhileTheServerIsStillChecking()
    {
        ConnReply R(string reported, string effective, string probe) =>
            new(true, 28091, null, 200, reported, effective, ConnFilters.Anyone, probe, 0, 0, 0, 0, 0);
        Assert.Equal("wired", ClientParity.Shown(R("wired", "unknown", "checking"), "wired"));
        Assert.Equal("wired", ClientParity.Shown(R("wired", "unknown", "none"), "wired"));
        Assert.Equal("wired", ClientParity.Shown(R("wired", "wired", "stable"), "wired"));
        Assert.Equal("unknown", ClientParity.Shown(R("wired", "unknown", "wireless-like"), "wired"));
        Assert.Equal("wifi", ClientParity.Shown(R("wifi", "wifi", "stable"), "wired"));
        Assert.Equal("wired", ClientParity.Shown(null, "wired"));
        Assert.Equal("wired", ClientParity.Shown(ConnReply.NoFilters, "wired"));
    }

    [Fact]
    public void ParsesMibIfRow2()
    {
        var row = new byte[1352];
        BitConverter.GetBytes(4).CopyTo(row, 8);
        var g = Guid.Parse("2bc5846a-b48b-4f09-9eb8-9e6eb8782cd4");
        g.ToByteArray().CopyTo(row, 12);
        System.Text.Encoding.Unicode.GetBytes("Realtek PCIe 2.5GbE Family Controller").CopyTo(row, 542);
        BitConverter.GetBytes(6).CopyTo(row, 1128);
        BitConverter.GetBytes(14).CopyTo(row, 1140);
        row[1152] = 0x05;   // HardwareInterface | ConnectorPresent (as read on the owner's PC)
        BitConverter.GetBytes(1).CopyTo(row, 1156);
        BitConverter.GetBytes(1).CopyTo(row, 1164);
        var r = WindowsIfTable.Parse(row);
        Assert.Equal(new WindowsIfTable.Row(4, g, "Realtek PCIe 2.5GbE Family Controller", 6, 14, true, false, true, true), r);
        row[1152] = 0x02;   // an NDIS filter layer
        Assert.True(WindowsIfTable.Parse(row).Filter);
    }

    [Fact]
    public void LinuxMembers()
    {
        var root = Path.Combine(Path.GetTempPath(), "sysnet-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "br0", "brif", "eth0"));
            Directory.CreateDirectory(Path.Combine(root, "bond0", "bonding"));
            File.WriteAllText(Path.Combine(root, "bond0", "bonding", "slaves"), "eth1 eth2\n");
            Assert.Equal(new[] { "eth0" }, LinuxSysfs.Members("br0", root));
            Assert.Equal(new[] { "eth1", "eth2" }, LinuxSysfs.Members("bond0", root));
            Assert.Empty(LinuxSysfs.Members("eth0", root));
            Assert.Empty(LinuxSysfs.Members("../x", root));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void LooseReadAcceptsOddIfTypeMediumAndAMissingHardwareFlag()
    {
        // ifType "other" (1) but the physical medium is 802.3
        Assert.Equal("wired", GameLink.Classify(new NicFacts(NetworkInterfaceType.Unknown, "USB GbE", IfType: 1, Medium: 14, Hardware: true)));
        // fast Ethernet ifType, medium left unspecified
        Assert.Equal("wired", GameLink.Classify(Win("Intel Fast Ethernet", 62, 0, true)));
        // physical medium "other" on a real Ethernet ifType
        Assert.Equal("wired", GameLink.Classify(Win("Realtek USB GbE", 6, 19, true)));
        // hardware flag unset, but the medium is explicitly 802.3 (not a WAN miniport)
        Assert.Equal("wired", GameLink.Classify(new NicFacts(NetworkInterfaceType.Ethernet, "USB GbE Family Controller", IfType: 6, Medium: 14, Hardware: false)));
        // NDIS media type native 802.11, physical medium left unspecified, ifType still says Ethernet
        Assert.Equal("wifi", GameLink.Classify(new NicFacts(NetworkInterfaceType.Ethernet, "USB adapter", IfType: 6, Medium: 0, Hardware: true, Media: 16)));
        // nothing to go on
        Assert.Equal("unknown", GameLink.Classify(Win("Some NIC", 1, -1, true)));
        Assert.Equal("could not tell wired from Wi-Fi", GameLink.ExplainUnknown(Win("Some NIC", 1, -1, true)));
        Assert.Equal("mobile tethering", GameLink.ExplainUnknown(Win("Remote NDIS based Internet Sharing Device", 6, 14, true)));
    }

    [Fact]
    public void HyperVNatSwitchUsesTheNicThatStillHasTheGateway()
    {
        // Default Switch / WSL: vEthernet has the route, the physical NIC keeps its own address and gateway
        var vEth = new AdapterInfo("20", Win("vEthernet (Default Switch)", 6, 14, false), HasIp: true, HasGateway: true);
        Assert.Equal("wired", GameLink.Follow(vEth, new[] { vEth, Realtek, Loop }));
        Assert.Equal("wifi", GameLink.Follow(vEth, new[] { vEth, WifiCard }));
        // external switch: the bound NIC is reported down and has no address
        var boundDown = Realtek with { Up = false, HasIp = false, HasGateway = false };
        Assert.Equal("wired", GameLink.Follow(vEth, new[] { vEth, boundDown }));
    }

    [Fact]
    public void OnePhysicalAdapterIsUsedWhenTheVirtualRouteCannotNameIt()
    {
        var vpn = N2N with { HasIp = true, HasGateway = true };
        var only = Realtek with { HasGateway = false };
        Assert.Equal("wired", GameLink.Follow(vpn, new[] { vpn, only, Loop }));
        // two physical adapters and no gateway on either: still unknown (could be either)
        Assert.Equal("unknown", GameLink.Follow(vpn, new[] { vpn, only, WifiCard with { HasGateway = false } }));
        Assert.Equal("virtual adapter with no physical adapter under it", GameLink.ExplainUnknown(vpn.Facts));
    }

    [Fact]
    public void RouteIndexMissUsesTheOnlyPhysicalAdapterAndUnknownIsNotCached()
    {
        var now = DateTimeOffset.Parse("2026-12-17T04:00:00Z");
        var targets = new (string, string?)[] { ("matchmaker", "198.51.100.10"), ("internet (players)", "192.0.2.1") };
        using (var miss = new GameLink(resolve: _ => null, watch: false, routeFor: _ => "99", nics: () => new[] { Realtek, Loop }, now: () => now))
            Assert.Equal("wired", miss.Detect(targets, out _));
        string? route = "13";
        AdapterInfo[] nics = { N2N, Loop };
        using var link = new GameLink(resolve: _ => null, watch: false, routeFor: _ => route, nics: () => nics, now: () => now);
        Assert.Equal("unknown", link.Detect(targets, out _));
        Assert.Equal("virtual adapter with no physical adapter under it", link.Why);
        // the network comes up on the next check: unknown was not cached, so no Invalidate is required
        route = "4";
        nics = new[] { Realtek, N2N, Loop };
        Assert.Equal("wired", link.Detect(targets, out _));
        Assert.Equal("", link.Why);
    }

    [Fact]
    public void WineNameUsesLinuxSysfs()
    {
        var root = Path.Combine(Path.GetTempPath(), "sysnet-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            // Proton reports Wi-Fi as Ethernet ifType 6, medium unspecified, description = the interface name
            Directory.CreateDirectory(Path.Combine(root, "wlp3s0", "device"));
            File.WriteAllText(Path.Combine(root, "wlp3s0", "uevent"), "DEVTYPE=wlan\n");
            Directory.CreateDirectory(Path.Combine(root, "enp5s0", "device"));
            var wifi = GameLink.WithLinuxName(Win("wlp3s0", 6, 0, true), root: root);
            var wired = GameLink.WithLinuxName(Win("enp5s0", 6, 0, true), root: root);
            Assert.Equal("wifi", GameLink.Classify(wifi));
            Assert.Equal("wired", GameLink.Classify(wired));
            Assert.Equal(Win("Realtek", 6, 14, true), GameLink.WithLinuxName(Win("Realtek", 6, 14, true), root: root));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void LocalPlayersRefreshKeepsACardActive()
    {
        var t = DateTimeOffset.Parse("2026-11-22T13:00:00Z");
        var here = new LocalPlayers(() => t);
        here.Seen(7);
        t += TimeSpan.FromMinutes(9); here.Seen(7);   // what KeepPlayingCardsActive does while the cab holds the card
        t += TimeSpan.FromMinutes(9);
        Assert.Contains(7L, here.Active());
        t += LocalPlayers.IdleAfter;
        Assert.Empty(here.Active());
    }

    [Fact]
    public void WifiDirectVirtualAdapterIsNeverALastHop()
    {
        Assert.Equal("unknown", GameLink.Classify(Win("Microsoft Wi-Fi Direct Virtual Adapter", 71, 9, false, wlan: true)));
        Assert.True(GameLink.IsWifiDirect(Win("Microsoft Wi-Fi Direct Virtual Adapter #2", 71, 9, false)));
        Assert.False(GameLink.IsLayer(Win("Microsoft Wi-Fi Direct Virtual Adapter", 71, 9, false, wlan: true)));
    }

    [Fact]
    public void ExternalSwitchOnEthernetWithWifiOffIsWired()
    {
        var vEth = new AdapterInfo("20", Win("Hyper-V Virtual Ethernet Adapter", 6, 14, false), HasIp: true, HasGateway: true,
            Members: new[] { "4" }, Name: "vEthernet (External)");
        var eth = Realtek with { HasIp = false, HasGateway = false, Up = false, Name = "Ethernet" };
        var wifiOff = WifiCard with { HasIp = false, HasGateway = false, Up = false, RadioOff = true, Name = "Wi-Fi" };
        var all = new[] { vEth, eth, wifiOff, Loop };
        Assert.Equal("wired", GameLink.Follow(vEth, all));
        // binding unknown: still wired, because Ethernet is preferred and the Wi-Fi radio is off
        Assert.Equal("wired", GameLink.Follow(vEth with { Members = null }, all));
        using var link = new GameLink(resolve: _ => null, watch: false, routeFor: _ => "20", nics: () => all);
        Assert.Equal("wired", link.Detect(new (string, string?)[] { ("internet (players)", "192.0.2.1") }, out _));
        Assert.Contains("Ethernet", link.Detail);
    }

    [Fact]
    public void ExternalSwitchOnEthernetIgnoresADownWifiDirectAdapter()
    {
        var vEth = new AdapterInfo("20", Win("Hyper-V Virtual Ethernet Adapter", 6, 14, false), HasIp: true, HasGateway: true,
            Members: new[] { "4" }, Name: "vEthernet (External)");
        var eth = Realtek with { HasIp = false, HasGateway = false, Up = false };
        var wifiDirect = new AdapterInfo("15", Win("Microsoft Wi-Fi Direct Virtual Adapter", 71, 9, false, wlan: true),
            Up: false, HasIp: false, HasGateway: false);
        Assert.Equal("wired", GameLink.Follow(vEth, new[] { vEth, eth, wifiDirect, Loop }));
        Assert.Equal("wired", GameLink.Follow(vEth with { Members = null }, new[] { vEth, eth, wifiDirect, Loop }));
    }

    [Fact]
    public void ExternalSwitchOnWifiIsWifi()
    {
        var vEth = new AdapterInfo("20", Win("Hyper-V Virtual Ethernet Adapter", 6, 14, false), HasIp: true, HasGateway: true,
            Members: new[] { "9" }, Name: "vEthernet (Wi-Fi Switch)");
        var boundWifi = WifiCard with { HasIp = false, HasGateway = false };
        Assert.Equal("wifi", GameLink.Follow(vEth, new[] { vEth, boundWifi, Realtek, Loop }));
        Assert.Equal("wifi", GameLink.Follow(vEth with { Members = null }, new[] { vEth, boundWifi }));
    }

    [Fact]
    public void DefaultSwitchWithWifiOffIsNotWifi()
    {
        var vEth = new AdapterInfo("20", Win("Hyper-V Virtual Ethernet Adapter", 6, 14, false), HasIp: true, HasGateway: true,
            Members: Array.Empty<string>(), Name: "vEthernet (Default Switch)");
        var wifiOff = WifiCard with { HasIp = false, HasGateway = false, Up = false, RadioOff = true };
        var kind = GameLink.Follow(vEth, new[] { vEth, Realtek, wifiOff, Loop });
        Assert.NotEqual("wifi", kind);
        Assert.Equal("wired", kind);
        Assert.NotEqual("wifi", GameLink.Follow(vEth with { Members = null }, new[] { vEth, Realtek, wifiOff, Loop }));
        // Wi-Fi off and no Ethernet: still not Wi-Fi
        Assert.NotEqual("wifi", GameLink.Follow(vEth, new[] { vEth, wifiOff, Loop }));
    }

    [Fact]
    public void DirectEthernetAndDirectWifiKeepTheirKind()
    {
        Assert.Equal("wired", GameLink.Follow(Realtek, new[] { Realtek, WifiCard with { Up = false, RadioOff = true }, Loop }));
        Assert.Equal("wifi", GameLink.Follow(WifiCard, new[] { Realtek with { Up = false, HasIp = false }, WifiCard, Loop }));
    }

    [Fact]
    public void VpnOverExternalEthernetSwitchIsWired()
    {
        var vpn = N2N with { HasIp = true, HasGateway = true };
        var vEth = new AdapterInfo("20", Win("Hyper-V Virtual Ethernet Adapter", 6, 14, false), HasIp: true, HasGateway: true,
            Members: new[] { "4" }, Name: "vEthernet (External)");
        var eth = Realtek with { HasIp = false, HasGateway = false, Up = false };
        var wifiOff = WifiCard with { HasIp = false, HasGateway = false, Up = false, RadioOff = true };
        Assert.Equal("wired", GameLink.Follow(vpn, new[] { vpn, vEth, eth, wifiOff, Loop }));
        Assert.Equal("wired", GameLink.Follow(vpn, new[] { vpn, vEth with { Members = null }, eth, wifiOff, Loop }));
    }

    [Fact]
    public void HyperVBindingPrefersTheAdapterWithTheSwitchProtocol()
    {
        var vEth = new AdapterInfo("20", Win("Hyper-V Virtual Ethernet Adapter", 6, 14, false), HasIp: true, HasGateway: true, Name: "vEthernet (External)");
        var def = new AdapterInfo("21", Win("Hyper-V Virtual Ethernet Adapter", 6, 14, false), HasIp: true, Name: "vEthernet (Default Switch)");
        var eth = Realtek with { Name = "Ethernet" };
        var wifi = WifiCard with { HasIp = false, HasGateway = false, Name = "Wi-Fi" };
        var nics = new[]
        {
            new WindowsHyperV.CimNic("20", "vEthernet (External)", "Hyper-V Virtual Ethernet Adapter", "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            new WindowsHyperV.CimNic("21", "vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            new WindowsHyperV.CimNic("4", "Ethernet", "Realtek PCIe 2.5GbE Family Controller", "cccccccc-cccc-cccc-cccc-cccccccccccc"),
            new WindowsHyperV.CimNic("9", "Wi-Fi", "Intel(R) Wi-Fi 6 AX201", "dddddddd-dddd-dddd-dddd-dddddddddddd"),
        };
        var binds = new[]
        {
            new WindowsHyperV.CimBind("Ethernet", "ms_vmsmp", true),
            new WindowsHyperV.CimBind("Ethernet", "ms_tcpip", false),
            new WindowsHyperV.CimBind("Wi-Fi", "ms_tcpip", true),
            new WindowsHyperV.CimBind("Wi-Fi", "ms_vmsmp", false),
        };
        var bound = WindowsHyperV.Bind(new[] { vEth, def, eth, wifi, Loop }, nics, binds);
        Assert.Equal(new[] { "4" }, bound.First(a => a.Id == "20").Members);
        Assert.Empty(bound.First(a => a.Id == "21").Members!);
        Assert.Equal("wired", GameLink.Follow(bound.First(a => a.Id == "20"), bound));
        Assert.Equal("wired", GameLink.Follow(bound.First(a => a.Id == "21"), bound));
    }

    [Fact]
    public void ParsesAdminStatusFromMibIfRow2()
    {
        var row = new byte[1352];
        BitConverter.GetBytes(4).CopyTo(row, 8);
        Guid.NewGuid().ToByteArray().CopyTo(row, 12);
        BitConverter.GetBytes(1).CopyTo(row, 1156);
        BitConverter.GetBytes(2).CopyTo(row, 1160);   // administratively down
        BitConverter.GetBytes(1).CopyTo(row, 1164);
        Assert.False(WindowsIfTable.Parse(row).AdminUp);
    }
}
