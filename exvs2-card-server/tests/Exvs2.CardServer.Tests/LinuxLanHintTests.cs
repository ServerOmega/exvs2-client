using System.Net;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

public class LinuxLanHintTests
{
    private static LmLanCandidate Nic(string ip, string iface = "wlan0", int prefix = 24, bool gw = true) =>
        new(iface, IPAddress.Parse(ip), prefix, gw, true, false, 0, iface);

    private static LmFolderLan Cab(string pcb, string? lm = null, string name = "EXVS2IB_V29") => new(pcb, lm, name);

    [Fact]
    public void SuggestSecondary_prefers_dot_250_and_skips_used()
    {
        var used = new[] { IPAddress.Parse("10.0.0.128"), IPAddress.Parse("10.0.0.250") };
        var ip = LanSetupHint.SuggestSecondary(IPAddress.Parse("10.0.0.128"), 24, used);
        Assert.Equal("10.0.0.249", ip!.ToString());
        Assert.Equal("10.0.0.250", LanSetupHint.SuggestSecondary(IPAddress.Parse("10.0.0.128"), 24, new[] { IPAddress.Parse("10.0.0.128") })!.ToString());
    }

    [Fact]
    public void Copied_windows_cab_ip_offers_this_pc_address_and_linux_ip_addr_add()
    {
        var h = LanSetupHint.Build(
            new[] { Nic("10.0.0.128") },
            new[] { Cab("192.168.1.65", "192.168.1.64") },
            lmBound: "10.0.0.128",
            linux: true);
        Assert.True(h.CabIpNotOnThisPc);
        Assert.Equal("10.0.0.128", h.SuggestedCabIp);
        Assert.True(h.LmNeedsSecondAddress);
        Assert.Equal("10.0.0.250", h.SuggestedLmIp);
        Assert.Equal("sudo ip addr add 10.0.0.250/24 dev wlan0 noprefixroute", h.AddAddressCommand);
        Assert.Contains(LanSetupHint.UseThisPcAddress, h.Messages[0]);
        Assert.Contains("21-01", string.Join(" ", h.Messages));
        Assert.DoesNotContain("sudo ip addr add", string.Join(" ", h.Messages)); // the command is a separate field, not run
        Assert.True(h.Any);
    }

    [Fact]
    public void Windows_offer_has_no_ip_addr_command()
    {
        var h = LanSetupHint.Build(new[] { Nic("10.0.0.128") }, new[] { Cab("192.168.1.65") }, "10.0.0.128", linux: false);
        Assert.True(h.CabIpNotOnThisPc);
        Assert.True(h.LmNeedsSecondAddress);
        Assert.Null(h.AddAddressCommand);
    }

    [Fact]
    public void Two_local_addresses_do_not_ask_for_a_second()
    {
        var h = LanSetupHint.Build(
            new[] { Nic("10.0.0.128"), Nic("10.0.0.250") },
            new[] { Cab("10.0.0.128", "10.0.0.250") },
            lmBound: "10.0.0.250",
            linux: true);
        Assert.False(h.CabIpNotOnThisPc);
        Assert.False(h.LmNeedsSecondAddress);
        Assert.Null(h.AddAddressCommand);
        Assert.False(h.Any);
    }

    [Fact]
    public void Ufw_drop_allowing_only_another_subnet_is_a_block()
    {
        var rules = """
            *filter
            -A ufw-user-input -s 192.168.1.0/24 -j ACCEPT
            COMMIT
            """;
        var snap = new LinuxFirewallSnapshot(true, "DROP", rules, false, null);
        var hint = LinuxFirewall.Inspect(snap, "10.0.0.0/24");
        Assert.True(hint.LikelyBlocked);
        Assert.Equal("ufw", hint.Tool);
        Assert.Contains("sudo ufw allow proto udp from 10.0.0.0/24 to any port 48000", hint.Commands);
        Assert.Contains("sudo ufw allow proto udp from 10.0.0.0/24 to any port 49000:49015", hint.Commands);
        Assert.Contains("sudo ufw reload", hint.Commands);
        Assert.Contains("21-31", hint.Message);
    }

    [Fact]
    public void Ufw_allow_from_cab_subnet_is_not_a_block()
    {
        var rules = """
            -A ufw-user-input -p udp -s 10.0.0.0/24 --dport 48000 -j ACCEPT
            -A ufw-user-input -p udp -s 10.0.0.0/24 --dport 49000:49015 -j ACCEPT
            """;
        var hint = LinuxFirewall.Inspect(new LinuxFirewallSnapshot(true, "DROP", rules, false, null), "10.0.0.0/24");
        Assert.False(hint.LikelyBlocked);
        Assert.Empty(hint.Commands);
    }

    [Fact]
    public void Ufw_disabled_or_accept_is_not_a_block()
    {
        var rules = "-A ufw-user-input -s 192.168.1.0/24 -j ACCEPT\n";
        Assert.False(LinuxFirewall.Inspect(new LinuxFirewallSnapshot(false, "DROP", rules, false, null), "10.0.0.0/24").LikelyBlocked);
        Assert.False(LinuxFirewall.Inspect(new LinuxFirewallSnapshot(true, "ACCEPT", rules, false, null), "10.0.0.0/24").LikelyBlocked);
    }

    [Fact]
    public void Firewalld_without_lm_ports_is_a_block()
    {
        var xml = """<zone><service name="ssh"/></zone>""";
        var hint = LinuxFirewall.Inspect(new LinuxFirewallSnapshot(false, null, null, true, xml), "10.0.0.0/24");
        Assert.True(hint.LikelyBlocked);
        Assert.Equal("firewalld", hint.Tool);
        Assert.Contains("sudo firewall-cmd --permanent --add-rich-rule='rule family=ipv4 source address=10.0.0.0/24 port port=48000 protocol=udp accept'", hint.Commands);
        Assert.Contains("sudo firewall-cmd --reload", hint.Commands);
    }

    [Fact]
    public void Firewalld_open_udp_ports_are_ok()
    {
        var xml = """<zone><port protocol="udp" port="48000"/><port protocol="udp" port="49000-49015"/></zone>""";
        Assert.False(LinuxFirewall.Inspect(new LinuxFirewallSnapshot(false, null, null, true, xml), "10.0.0.0/24").LikelyBlocked);
    }

    [Fact]
    public void Hello_missing_waits_twelve_seconds()
    {
        var t0 = DateTimeOffset.Parse("2026-11-28T05:10:00Z");
        Assert.False(LanSetupHint.HelloMissing(true, 0, true, t0, t0.AddSeconds(11)));
        Assert.True(LanSetupHint.HelloMissing(true, 0, true, t0, t0.AddSeconds(12)));
        Assert.False(LanSetupHint.HelloMissing(true, 1, true, t0, t0.AddSeconds(30)));
        Assert.False(LanSetupHint.HelloMissing(false, 0, true, t0, t0.AddSeconds(30)));
    }

    [Fact]
    public void EnsurePrefix_creates_the_folder_once_and_leaves_an_existing_one()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-pfx-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(root);
        try
        {
            var dir = CabLaunch.EnsurePrefix(root, new LinuxRunner { Kind = RunnerKind.Proton }, windows: false);
            Assert.Equal(Path.Combine(root, ".exvs2-prefix"), dir);
            Assert.True(Directory.Exists(dir));
            File.WriteAllText(Path.Combine(dir!, "keep"), "ok");
            Assert.Equal(dir, CabLaunch.EnsurePrefix(root, null, windows: false));
            Assert.Equal("ok", File.ReadAllText(Path.Combine(dir!, "keep")));
            Assert.Null(CabLaunch.EnsurePrefix(root, null, windows: true));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Start_creates_prefix_and_reports_an_early_exit()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-cabs-" + Guid.NewGuid().ToString("n")[..10]);
        var data = Path.Combine(root, "data");
        var g = new GameFolderService(data, running: new NoCab());
        g.Add(ParityFixtures.GameFolder(root, "EXVS2IB_V29"), "V29");
        var dead = new CabLauncher(data, g, new ExactExeRunningCheck(() => Array.Empty<string?>()), delay: (_, _) => Task.CompletedTask,
            startWatch: (_, _) => new CabLauncher.CabStartResult(9, true, 1, "FileNotFoundError: pfx.lock"));
        var r = await dead.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero);
        Assert.False(r.Single().Started);
        Assert.Equal("Didn't stay running: the runner exited with code 1. FileNotFoundError: pfx.lock", r.Single().Message);
        if (!OperatingSystem.IsWindows())
            Assert.True(Directory.Exists(Path.Combine(root, "EXVS2IB_V29", ".exvs2-prefix")));
    }

    [Fact]
    public void Early_exit_message_strips_controls_and_is_capped()
    {
        var longOut = new string('x', 900);
        var m = CabLauncher.EarlyExitMessage(2, "err\x00or\n" + longOut);
        Assert.StartsWith("Didn't stay running: the runner exited with code 2. ", m);
        Assert.DoesNotContain((char)0, m);
        Assert.EndsWith("...", m);
        Assert.True(m.Length < 900);
    }

    [Fact]
    public void Hint_helpers_do_not_start_a_process()
    {
        var dir = Path.Combine(Repo(), "src");
        foreach (var f in Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            if (!(f.Contains("LanSetupHint") || f.Contains("LinuxFirewall") || f.Contains("ClientLanHint"))) continue;
            var src = File.ReadAllText(f);
            Assert.DoesNotContain("Process.Start", src);
            Assert.DoesNotContain("UseShellExecute", src);
        }
    }

    private static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent!;
        return d!.FullName;
    }


    [Fact]
    public void Web_ui_offers_the_fix_and_does_not_run_sudo()
    {
        var js = File.ReadAllText(Path.Combine(Repo(), "src/Exvs2.CardServer/Web/wwwroot/app.js"));
        Assert.Contains("Use this PC's address", js);
        Assert.Contains("/api/op/games/use-pc-ip/preview", js);
        Assert.Contains("/api/op/games/use-pc-ip/apply", js);
        Assert.Contains("showLanHint", js);
        Assert.DoesNotContain("api(\"/api/op/ufw", js);
    }

    private sealed class NoCab : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    [Fact]
    public void Loopback_cab_is_on_this_pc_and_gets_no_use_this_pc_address()
    {
        var h = LanSetupHint.Build(
            new[] { Nic("192.168.1.64"), Nic("192.168.1.250") },
            new[] { Cab("127.0.0.3", "127.0.0.2") },
            lmBound: "127.0.0.2",
            linux: true, firewall: LinuxFirewallHint.None);
        Assert.False(h.CabIpNotOnThisPc);
        Assert.Null(h.SuggestedCabIp);
        Assert.False(h.LmNeedsSecondAddress);
        Assert.False(h.CabLmSplit);
        Assert.False(h.Any);
    }

    [Fact]
    public void Lan_cab_with_loopback_lm_is_reported_as_split()
    {
        var h = LanSetupHint.Build(
            new[] { Nic("192.168.1.64"), Nic("192.168.1.250") },
            new[] { Cab("192.168.1.64", "127.0.0.2") },
            lmBound: "127.0.0.2",
            linux: true, firewall: LinuxFirewallHint.None);
        Assert.True(h.CabLmSplit);
        Assert.Contains(LanSetupHint.Split, h.Messages);
        Assert.True(h.Any);
    }

    [Fact]
    public void Single_ip_one_cab_sharing_the_only_address_does_not_ask_for_a_second()
    {
        var h = LanSetupHint.Build(
            new[] { Nic("192.168.1.64") },
            new[] { Cab("192.168.1.64", "192.168.1.64") },
            lmBound: "192.168.1.64",
            linux: true, firewall: LinuxFirewallHint.None);
        Assert.False(h.CabIpNotOnThisPc);
        Assert.False(h.LmNeedsSecondAddress);
        Assert.False(h.CabLmSplit);
    }
}
