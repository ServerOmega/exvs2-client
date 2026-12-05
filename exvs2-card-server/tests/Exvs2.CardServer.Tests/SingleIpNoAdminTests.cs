using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Net;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-03] Single IP without admin: one cab and the stand-in LM share this PC's ordinary address, with no extra
/// address, no firewall rule and no admin prompt. Windows: wildcard reuse binds. Linux: the hook key LmDiscoveryAltPort.</summary>
public class SingleIpNoAdminTests
{
    static IPAddress Ip(string s) => IPAddress.Parse(s);
    static LmLanCandidate Nic(string ip, int order = 0, bool gw = true) => new("eth0", Ip(ip), 24, gw, true, false, order, "Ethernet");

    static LmHealthSnapshot Snap(int heard = 0, bool cabRunning = false, DateTimeOffset? since = null, bool hookMissing = false,
        LinuxFirewallHint? linux = null, string bound = "192.168.1.10") =>
        new(true, "127.0.0.1:28080", LmMode.Local, LmState.Running, bound, false, heard, cabRunning, since,
            DateTimeOffset.UnixEpoch.AddMinutes(5), linux, null, SharedIpReuse: true, ShareHookMissing: hookMissing);

    static readonly LmHealthFolder[] OneShared = { new("Cab1", "192.168.1.10", "192.168.1.10", "127.0.0.1:28080", 1, true) };

    [Fact]
    public void Hook_key_values()
    {
        Assert.Equal("LmDiscoveryAltPort", SingleIpShare.HookKey);
        Assert.Equal(49001, SingleIpShare.AltPort);
        Assert.True(SingleIpShare.HookKeyOn("49001"));
        Assert.True(SingleIpShare.HookKeyOn(" 49001 "));
        Assert.False(SingleIpShare.HookKeyOn("0"));
        Assert.False(SingleIpShare.HookKeyOn("49000"));
        Assert.False(SingleIpShare.HookKeyOn(null));
        Assert.False(SingleIpShare.HookKeyOn("abc"));
        Assert.True(SingleIpShare.NeedsHookKey(windows: false));
        Assert.False(SingleIpShare.NeedsHookKey(windows: true));
        Assert.Equal(0, SingleIpShare.StandInAltPort(windows: true));
        Assert.Equal(49001, SingleIpShare.StandInAltPort(windows: false));
    }

    [Fact]
    public void The_hook_key_is_in_the_catalog_with_default_0_and_a_port_range()
    {
        Assert.True(HookDllSettings.IsKnownKey("LmDiscoveryAltPort"));
        Assert.Equal("49001", HookDllSettings.Normalize("LmDiscoveryAltPort", " 49001 "));
        Assert.Equal("0", HookDllSettings.Normalize("LmDiscoveryAltPort", "0"));
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("LmDiscoveryAltPort", "70000"));
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("LmDiscoveryAltPort", "x"));
        Assert.Contains(HookDllSettings.Extra, k => k.Key == "LmDiscoveryAltPort" && k.Default == "0" && k.Kind == "int");
        Assert.Contains(HookPlayerOptions.All, o => o.Key == "LmDiscoveryAltPort");
    }

    [Fact]
    public void Shared_address_is_only_for_exactly_one_cab_on_a_network_address()
    {
        Assert.True(LmModule.IsSharedCabAddress(Ip("192.168.1.10"), new[] { new LmFolderLan("192.168.1.10", "192.168.1.10") }));
        Assert.False(LmModule.IsSharedCabAddress(Ip("192.168.1.10"), new[] { new LmFolderLan("192.168.1.11", "192.168.1.10") }));
        Assert.False(LmModule.IsSharedCabAddress(Ip("192.168.1.10"), new[] { new LmFolderLan("192.168.1.10", "192.168.1.10"), new LmFolderLan("192.168.1.11", "192.168.1.10") }));
        Assert.False(LmModule.IsSharedCabAddress(Ip("127.0.0.2"), new[] { new LmFolderLan("127.0.0.2", "127.0.0.2") }));
        Assert.False(LmModule.IsSharedCabAddress(Ip("192.168.1.10"), Array.Empty<LmFolderLan>()));
    }

    [Fact]
    public void Single_ip_plan_reuses_the_current_shared_address_and_never_asks_for_admin_or_a_firewall_rule()
    {
        // This PC has .245 (primary) and .69; the cab already shares .69 with the LM: keep it, don't move it to .245.
        var adapters = new[] { Nic("192.168.1.245", 0), Nic("192.168.1.69", 1) };
        var folders = new[] { new QuickFolderIn("/cabs/V29", "V29", true, "192.168.1.69", "192.168.1.69", "127.0.0.1:28080", 1) };
        var blocked = new LinuxFirewallHint(true, "ufw", new[] { "pkexec ufw allow 48000/udp" }, "blocked");
        var winBlocked = new WindowsFirewallHint(true, false, new[] { "netsh advfirewall ..." }, "blocked");
        foreach (var windows in new[] { true, false })
        {
            var p = LmQuickStart.Plan(folders, adapters, "127.0.0.1:28080", LmNetworkMode.SingleIp, blocked, winBlocked, windows, adapterDhcp: true);
            Assert.True(p.CanApply, string.Join(" ", p.Problems));
            Assert.Equal("192.168.1.69", p.LmIp);
            Assert.Equal("192.168.1.69", p.Folders[0].PcbIp);
            Assert.False(p.Folders[0].IpChanged);
            Assert.True(p.SharedIpReuse);
            Assert.Empty(p.AddressesToAdd);
            Assert.False(p.AdminNeeded);
            Assert.False(p.FirewallLikelyBlocked);
            Assert.Empty(p.FirewallCommands);
            Assert.Equal(0, LmQuickStart.AdminPromptCount(p, applyFirewall: true));
            Assert.Null(LmQuickStart.AdminWarning(p, applyFirewall: true));
        }
        // A cab with no shared address yet gets the primary one.
        var fresh = LmQuickStart.Plan(new[] { new QuickFolderIn("/cabs/V29", "V29", false, null, null, null, null) }, adapters, "127.0.0.1:28080", LmNetworkMode.SingleIp);
        Assert.Equal("192.168.1.245", fresh.LmIp);
        // A shared address this PC no longer has is not kept.
        var gone = LmQuickStart.Plan(new[] { new QuickFolderIn("/cabs/V29", "V29", true, "10.0.0.5", "10.0.0.5", null, 1) }, adapters, "127.0.0.1:28080", LmNetworkMode.SingleIp);
        Assert.Equal("192.168.1.245", gone.LmIp);
    }

    [Fact]
    public void Health_is_green_only_after_the_cab_found_the_lm()
    {
        var adapters = new[] { Nic("192.168.1.10") };
        var waiting = LmHealthCheck.Run(OneShared, adapters, Snap());
        Assert.False(waiting.Ready);
        Assert.Contains(waiting.Items, i => i.Id == "cab_hello" && i.Level == LmHealthLevel.Warn && i.Message == SingleIpShare.WaitingForCab);
        Assert.DoesNotContain(waiting.Items, i => i.Level == LmHealthLevel.Bad);

        var found = LmHealthCheck.Run(OneShared, adapters, Snap(heard: 1));
        Assert.True(found.Ready, string.Join(" | ", found.Items.Select(i => i.Id + "=" + i.Level + ":" + i.Message)));
        Assert.Contains(found.Items, i => i.Id == "cab_hello" && i.Message == SingleIpShare.CabFound);

        // The cab has been running 30 s and the LM heard nothing: one plain line and the Fix button (not a firewall prompt).
        var missed = LmHealthCheck.Run(OneShared, adapters, Snap(cabRunning: true, since: DateTimeOffset.UnixEpoch.AddMinutes(5).AddSeconds(-30)));
        Assert.Contains(missed.Items, i => i.Id == "cab_hello" && i.Level == LmHealthLevel.Bad && i.Message == SingleIpShare.NoCabHello && i.Fix == LmHealthCheck.FixUnifyLmIp);

        // A firewall guess doesn't keep it red once the cab has actually reached the LM.
        var fw = new LinuxFirewallHint(true, "ufw", new[] { "x" }, "The firewall may block UDP.");
        Assert.True(LmHealthCheck.Run(OneShared, adapters, Snap(heard: 1, linux: fw)).Ready);
    }

    [Fact]
    public void Health_says_press_fix_when_the_linux_hook_key_is_missing()
    {
        var r = LmHealthCheck.Run(OneShared, new[] { Nic("192.168.1.10") }, Snap(hookMissing: true));
        var item = Assert.Single(r.Items, i => i.Id == "lm_own_address");
        Assert.Equal(LmHealthLevel.Bad, item.Level);
        Assert.Equal(SingleIpShare.NoHookKey, item.Message);
        Assert.Equal(LmHealthCheck.FixUnifyLmIp, item.Fix);
        Assert.DoesNotContain("\n", item.Message);
    }

    static ushort FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return (ushort)((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    static IPAddress? LanAddress() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_stand_in_shares_the_cab_address_with_the_alt_port_on_linux_and_wildcard_on_windows(bool windows)
    {
        var lan = LanAddress();
        if (lan is null) return;   // no network address on this machine
        var data = Path.Combine(Path.GetTempPath(), "exvs2-sip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(data, "locks"));
        try
        {
            var alt = FreeUdpPort();
            await using var lm = new LmModule(data, new LogFeed())
            {
                Folders = () => new[] { new LmFolderLan(lan.ToString(), lan.ToString(), "V29") },
                LockDir = Path.Combine(data, "locks"),
                RelayId = "sip-test",
                SingleIpAltPort = alt,
                WindowsHostOverride = windows,
            };
            var s = new LmSettings { Mode = LmMode.Local, LanIp = lan.ToString(), DetectMs = 0, DiscoveryPort = FreeUdpPort(), SessionPort = FreeUdpPort() };
            await lm.ApplyAsync(s);
            Assert.Equal(LmState.Running, lm.Status().State);
            Assert.True(lm.SharesCabAddress);
            Assert.True(lm.LastRelayOptions!.SharedHost);
            Assert.Equal(windows ? (ushort)0 : alt, lm.LastRelayOptions.DiscoveryAltPort);
            Assert.Contains("shares this PC's address with the cab", lm.Status().Message, StringComparison.Ordinal);

            await lm.StopAsync();
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }

    [Fact]
    public async Task Two_cabs_never_turn_on_the_shared_mode()
    {
        var lan = LanAddress();
        if (lan is null) return;
        var data = Path.Combine(Path.GetTempPath(), "exvs2-sip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(data, "locks"));
        try
        {
            await using var lm = new LmModule(data, new LogFeed())
            {
                Folders = () => new[] { new LmFolderLan("192.0.2.10", lan.ToString(), "V29"), new LmFolderLan("192.0.2.11", lan.ToString(), "V29_P2") },
                LockDir = Path.Combine(data, "locks"),
                RelayId = "sip-test2",
                WindowsHostOverride = false,
                Discovery = false,
            };
            await lm.ApplyAsync(new LmSettings { Mode = LmMode.Local, LanIp = lan.ToString(), DetectMs = 0, DiscoveryPort = FreeUdpPort(), SessionPort = FreeUdpPort() });
            Assert.False(lm.SharesCabAddress);
            Assert.False(lm.LastRelayOptions?.SharedHost ?? false);
            Assert.Equal(0, lm.LastRelayOptions?.DiscoveryAltPort ?? 0);
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }
}
