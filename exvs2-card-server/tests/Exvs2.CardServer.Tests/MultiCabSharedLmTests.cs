using System.Net;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Net;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-05] Four cabs on one Windows PC with no extra address for the stand-in LM: cab 1 uses this PC's own
/// address, cabs 2-4 their own, and every lmnfig.ini names cab 1's address. The stand-in shares that address with cab 1
/// (as in the one-cab setup) instead of refusing to start. Linux keeps the old rule.</summary>
public class MultiCabSharedLmTests
{
    static IPAddress Ip(string s) => IPAddress.Parse(s);
    const string Pc = "10.20.30.5";
    static readonly string[] Others = { "10.20.30.11", "10.20.30.12", "10.20.30.13" };

    static LmLanCandidate[] Nics() =>
        new[] { new LmLanCandidate("eth0", Ip(Pc), 24, true, true, false, 0, "Ethernet") }
            .Concat(Others.Select((o, i) => new LmLanCandidate("eth0", Ip(o), 24, false, true, false, i + 1, "Ethernet"))).ToArray();

    static LmFolderLan[] FourCabs(bool play = true) =>
        new[] { new LmFolderLan(Pc, Pc, "Cab 1", play) }
            .Concat(Others.Select((o, i) => new LmFolderLan(o, Pc, "Cab " + (i + 2), play))).ToArray();

    [Fact]
    public void Windows_auto_pick_shares_the_one_cab_address_named_in_lmnfig()
    {
        var r = LmLanPick.Choose("auto", Nics(), FourCabs(), windows: true);
        Assert.Equal(Ip(Pc), r.Address);
        Assert.Equal(LmLanPick.WhyShared, r.StatusWhy);
        Assert.Empty(r.Disagree);
    }

    [Fact]
    public void Linux_still_needs_its_own_address()
    {
        var r = LmLanPick.Choose("auto", Nics(), FourCabs(), windows: false);
        Assert.Null(r.Address);
        Assert.StartsWith(LmLanPick.NeedsOwnIp, r.Message);
    }

    [Fact]
    public void A_free_address_is_still_preferred_over_sharing()
    {
        var nics = Nics().Append(new LmLanCandidate("eth0", Ip("10.20.30.14"), 24, false, true, false, 9, "Ethernet")).ToArray();
        var r = LmLanPick.Choose("auto", nics, FourCabs(), windows: true);
        Assert.Equal(Ip("10.20.30.14"), r.Address);
    }

    [Fact]
    public void Manual_setting_of_the_shared_address_is_kept_on_windows()
    {
        var r = LmLanPick.Choose(Pc, Nics(), FourCabs(), windows: true);
        Assert.Equal(Ip(Pc), r.Address);
        Assert.Null(r.Ignored);
        Assert.False(LmLanPick.IsCabAddress(Pc, FourCabs(), windows: true));
        Assert.True(LmLanPick.IsCabAddress(Pc, FourCabs(), windows: false));
        Assert.True(LmLanPick.IsCabAddress("10.20.30.11", FourCabs(), windows: true));   // a cab whose lmnfig names another address
    }

    [Fact]
    public void Never_shared_when_two_cabs_use_the_address_or_its_lmnfig_disagrees()
    {
        var two = FourCabs();
        two[1] = two[1] with { PcbIp = Pc };
        Assert.False(LmLanPick.SharesWithOneCab(Ip(Pc), two, true));
        Assert.NotEqual(Ip(Pc), LmLanPick.Choose("auto", Nics(), two, windows: true).Address);   // the freed address, never the doubly used one

        var otherLm = FourCabs();
        otherLm[0] = otherLm[0] with { LmIp = "10.20.30.11" };
        Assert.False(LmLanPick.SharesWithOneCab(Ip(Pc), otherLm, true));
        Assert.False(LmLanPick.SharesWithOneCab(Ip("127.0.0.2"), new[] { new LmFolderLan("127.0.0.2", "127.0.0.2"), new LmFolderLan("127.0.0.3", "127.0.0.2") }, true));
    }

    [Fact]
    public void LmModule_shares_the_address_only_on_windows_with_several_cabs()
    {
        Assert.True(LmModule.IsSharedCabAddress(Ip(Pc), FourCabs(), windows: true));
        Assert.False(LmModule.IsSharedCabAddress(Ip(Pc), FourCabs(), windows: false));
        Assert.False(LmModule.IsSharedCabAddress(Ip("10.20.30.11"), FourCabs(), windows: true));
        Assert.False(LmModule.IsSharedCabAddress(Ip(Pc), FourCabs(play: false), windows: true));   // none ticked
    }

    [Fact]
    public void Auto_network_treats_the_shared_layout_as_consistent_on_windows_only()
    {
        var local = new HashSet<string>(Others.Append(Pc));
        var folders = FourCabs().Select(f => new QuickFolderIn("/g/" + f.Name, f.Name!, true, f.PcbIp, f.LmIp, null, 1)).ToList();
        Assert.True(AutoNetwork.IsConsistent(folders, local, windows: true));
        Assert.False(AutoNetwork.IsConsistent(folders, local, windows: false));
        folders[1] = folders[1] with { PcbIp = Pc };   // two cabs on the LM's address: never
        Assert.False(AutoNetwork.IsConsistent(folders, local, windows: true));
    }

    [Fact]
    public void Health_check_accepts_the_shared_layout_and_the_extra_game_ports()
    {
        var folders = FourCabs().Select((f, i) => new LmHealthFolder(f.Name!, f.PcbIp, f.LmIp, i % 2 == 0 ? "127.0.0.1:28082" : "127.0.0.1:28081", i + 1)).ToList();
        var snap = new LmHealthSnapshot(true, "127.0.0.1:28080", LmMode.Local, LmState.Running, Pc, false, 4, true, null, DateTimeOffset.UtcNow,
            GamePorts: new[] { 28081, 28082 });
        var r = LmHealthCheck.Run(folders, Nics(), snap, windows: true);
        string Level(string id) => r.Items.First(i => i.Id == id).Level.ToString();
        Assert.Equal("Ok", Level("lm_own_address"));
        Assert.Equal("Ok", Level("cab_ips"));
        Assert.Equal("Ok", Level("server_url"));
        Assert.Contains(r.Items, i => i.Message == LmHealthCheck.MultiShareOk);

        var linux = LmHealthCheck.Run(folders, Nics(), snap, windows: false);
        Assert.Equal("Bad", linux.Items.First(i => i.Id == "cab_ips").Level.ToString());
        var noPorts = LmHealthCheck.Run(folders, Nics(), snap with { GamePorts = null }, windows: true);
        Assert.Equal("Bad", noPorts.Items.First(i => i.Id == "server_url").Level.ToString());
    }

    [Fact]
    public void Lan_hint_does_not_ask_for_a_second_address_when_one_cab_shares_on_windows()
    {
        var hint = LanSetupHint.Build(Nics(), FourCabs(), null, linux: false, firewall: LinuxFirewallHint.None);
        Assert.False(hint.LmNeedsSecondAddress);
        var hintLinux = LanSetupHint.Build(Nics(), FourCabs(), null, linux: true, firewall: LinuxFirewallHint.None);
        Assert.True(hintLinux.LmNeedsSecondAddress);
    }

    [Fact]
    public void Mode_line_says_the_lm_shares_one_cab_address()
    {
        var line = LmModeLine.Compute("local", true, Pc, FourCabs().Select(f => f.PcbIp).ToList());
        Assert.Equal(LmModeLine.LanShared, line.Text);
        Assert.DoesNotContain("10.20.30", line.Text);
    }

    [Fact]
    public async Task The_LM_starts_in_shared_mode_with_four_cabs_on_windows()
    {
        var lan = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        if (lan is null) return;
        var data = Path.Combine(Path.GetTempPath(), "exvs2-mcsh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(data, "locks"));
        try
        {
            var feed = new LogFeed();
            await using var lm = new LmModule(data, feed)
            {
                Folders = () => new[]
                {
                    new LmFolderLan(lan.ToString(), lan.ToString(), "Cab 1", true),
                    new LmFolderLan("192.0.2.10", lan.ToString(), "Cab 2", true),
                    new LmFolderLan("192.0.2.11", lan.ToString(), "Cab 3", true),
                    new LmFolderLan("192.0.2.12", lan.ToString(), "Cab 4", true),
                },
                LockDir = Path.Combine(data, "locks"),
                RelayId = "multicab-share",
                WindowsHostOverride = true,
                Discovery = false,
            };
            await lm.ApplyAsync(new LmSettings { Mode = LmMode.Local, LanIp = "auto", DetectMs = 0, DiscoveryPort = 0, SessionPort = 0 });
            var all = string.Join(" | ", feed.Since(0).Select(l => l.Source + ":" + l.Text)) + " / " + lm.Status().State + " " + lm.Status().Message;
            Assert.True(lm.Status().State == LmState.Running, all);
            Assert.True(lm.SharesCabAddress, all);
            Assert.Equal(lan.ToString(), lm.Status().LanIp);
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }
}
