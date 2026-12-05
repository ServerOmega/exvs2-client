using System.Net;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class LmQuickStartTests
{
    static IPAddress Ip(string s) => IPAddress.Parse(s);
    static LmLanCandidate Nic(string ip, bool gw = true, bool up = true, bool loop = false, string iface = "eth0") =>
        new(iface, Ip(ip), 24, gw, up, loop, 0, "Ethernet");

    [Fact]
    public void Default_mode_is_single_ip_for_one_cab_and_lan_for_two_or_more()
    {
        Assert.Equal(LmNetworkMode.SingleIp, LmQuickStart.DefaultMode(new[] { Nic("192.168.1.10", gw: true) }));
        Assert.Equal(LmNetworkMode.SingleIp, LmQuickStart.DefaultMode(new[] { Nic("192.168.1.10", gw: false) }));
        Assert.Equal(LmNetworkMode.SingleIp, LmQuickStart.DefaultMode(Array.Empty<LmLanCandidate>()));
        Assert.Equal(LmNetworkMode.SingleIp, LmQuickStart.DefaultMode(new[] { Nic("192.168.1.10", gw: true) }, 1));
        Assert.Equal(LmNetworkMode.Lan, LmQuickStart.DefaultMode(new[] { Nic("192.168.1.10", gw: true) }, 2));
        Assert.Equal(LmNetworkMode.SingleIp, LmQuickStart.DefaultMode(Array.Empty<LmLanCandidate>(), 1));
        Assert.Equal(LmNetworkMode.SingleIp, LmQuickStart.DefaultMode(Array.Empty<LmLanCandidate>(), 2));
    }

    [Fact]
    public void Lan_plan_keeps_unique_on_subnet_ips_and_gives_the_lm_its_own_address()
    {
        var folders = new[]
        {
            new QuickFolderIn("/cabs/V29", "V29", false, "192.168.1.69", "192.168.1.245", "127.0.0.1:28080", 1),
            new QuickFolderIn("/cabs/P2", "P2", false, "192.168.1.73", null, null, null),
        };
        var adapters = new[] { Nic("192.168.1.69") };
        var p = LmQuickStart.Plan(folders, adapters, "127.0.0.1:28080", LmNetworkMode.Lan);
        Assert.Equal(LmNetworkMode.Lan, p.Mode);
        Assert.True(p.CanApply, string.Join(" ", p.Problems));
        Assert.Equal("192.168.1.69", p.Folders[0].PcbIp);
        Assert.Equal(1, p.Folders[0].Seat);
        Assert.Equal("192.168.1.73", p.Folders[1].PcbIp);
        Assert.Equal(2, p.Folders[1].Seat);
        Assert.NotEqual(p.LmIp, p.Folders[0].PcbIp);
        Assert.NotEqual(p.LmIp, p.Folders[1].PcbIp);
        Assert.All(p.Folders, f => Assert.Equal(p.LmIp, f.LmIp));
        Assert.Contains(p.LmIp, p.AddressesToAdd);
        Assert.Contains("192.168.1.73", p.AddressesToAdd);
        Assert.DoesNotContain("192.168.1.69", p.AddressesToAdd);
        Assert.All(p.Folders, f => Assert.Equal("127.0.0.1:28080", f.Server));
    }

    [Fact]
    public void Saved_only_this_computer_is_folded_to_real_adapter_ips_and_never_assigns_loopback()
    {
        var one = new[] { new QuickFolderIn("/cabs/A", "A", false, "127.0.0.3", "127.0.0.2", "127.0.0.1:28080", 1) };
        var single = LmQuickStart.Plan(one, new[] { Nic("192.168.1.10") }, "127.0.0.1:28080", LmNetworkMode.ThisPcOnly);
        Assert.True(single.CanApply, string.Join(" ", single.Problems));
        Assert.Equal(LmNetworkMode.SingleIp, single.Mode);
        Assert.Equal("192.168.1.10", single.LmIp);
        Assert.Equal("192.168.1.10", single.Folders[0].PcbIp);
        Assert.DoesNotContain(single.Folders, f => (f.PcbIp ?? "").StartsWith("127.", StringComparison.Ordinal));

        var two = new[]
        {
            new QuickFolderIn("/cabs/A", "A", false, "127.0.0.3", "127.0.0.2", "127.0.0.1:28080", 1),
            new QuickFolderIn("/cabs/B", "B", false, "127.0.0.4", "127.0.0.2", null, 2),
        };
        var lan = LmQuickStart.Plan(two, new[] { Nic("192.168.1.10") }, "127.0.0.1:28080", LmNetworkMode.ThisPcOnly);
        Assert.Equal(LmNetworkMode.Lan, lan.Mode);
        Assert.DoesNotContain(lan.Folders, f => (f.PcbIp ?? "").StartsWith("127.", StringComparison.Ordinal));
        Assert.False((lan.LmIp ?? "").StartsWith("127.", StringComparison.Ordinal));

        var offline = LmQuickStart.Plan(one, Array.Empty<LmLanCandidate>(), "127.0.0.1:28080", LmNetworkMode.ThisPcOnly);
        Assert.False(offline.CanApply);
        Assert.Contains(offline.Problems, s => s.Contains("isn't on a network", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(offline.Folders, f => (f.PcbIp ?? "").StartsWith("127.0.0.", StringComparison.Ordinal) && f.PcbIp != "127.0.0.1");
    }

    [Fact]
    public void Duplicate_cab_ips_are_split_and_a_missing_folder_list_cannot_apply()
    {
        var folders = new[]
        {
            new QuickFolderIn("/cabs/A", "A", false, "192.168.1.80", null, null, 1),
            new QuickFolderIn("/cabs/B", "B", false, "192.168.1.80", null, null, 2),
        };
        var p = LmQuickStart.Plan(folders, new[] { Nic("192.168.1.10") }, "127.0.0.1:28080", LmNetworkMode.Lan);
        Assert.True(p.CanApply, string.Join(" ", p.Problems));
        Assert.NotEqual(p.Folders[0].PcbIp, p.Folders[1].PcbIp);
        var empty = LmQuickStart.Plan(Array.Empty<QuickFolderIn>(), new[] { Nic("192.168.1.10") }, "127.0.0.1:28080", LmNetworkMode.Lan);
        Assert.False(empty.CanApply);
        Assert.Contains(empty.Problems, x => x.Contains("Tick", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Windows_dhcp_sets_convert_flag_when_addresses_must_be_added()
    {
        var folders = new[] { new QuickFolderIn("/cabs/A", "A", false, "192.168.1.80", null, null, 1) };
        var p = LmQuickStart.Plan(folders, new[] { Nic("192.168.1.10") }, "127.0.0.1:28080", LmNetworkMode.Lan, windows: true, adapterDhcp: true);
        Assert.True(p.ConvertDhcp);
        Assert.Contains(p.Notes, n => n.Contains("DHCP", StringComparison.Ordinal));
        var noAdd = LmQuickStart.Plan(
            new[] { new QuickFolderIn("/cabs/A", "A", false, "192.168.1.10", "192.168.1.245", "127.0.0.1:28080", 1) },
            new[] { Nic("192.168.1.10"), Nic("192.168.1.245") }, "127.0.0.1:28080", LmNetworkMode.Lan, windows: true, adapterDhcp: true);
        // LM 245 already local; cab uses primary; maybe still adds nothing
        Assert.False(noAdd.ConvertDhcp);
    }

    [Fact]
    public void Admin_warning_is_omitted_when_no_elevated_step_will_run()
    {
        Assert.Null(LmQuickStart.AdminWarning(windows: true, addAddresses: false, applyFirewall: false, convertDhcp: true));
        Assert.Null(LmQuickStart.AdminWarning(windows: false, addAddresses: true, applyFirewall: false, convertDhcp: false));
        Assert.Equal(0, LmQuickStart.AdminPromptCount(windows: false, addAddresses: true, applyFirewall: false));
        Assert.Equal(0, LmQuickStart.AdminPromptCount(windows: true, addAddresses: false, applyFirewall: false));
        var local = LmQuickStart.Plan(
            new[] { new QuickFolderIn("/cabs/A", "A", false, null, null, null, 1) },
            Array.Empty<LmLanCandidate>(), "127.0.0.1:28080", LmNetworkMode.ThisPcOnly);
        Assert.False(local.Windows);
        Assert.False(local.ElevateAddresses);
        Assert.Null(LmQuickStart.AdminWarning(local, applyFirewall: false));
        Assert.Null(LmQuickStart.AdminWarning(local, applyFirewall: true)); // firewall not likely blocked
        Assert.Equal(0, LmQuickStart.AdminPromptCount(local, applyFirewall: true));
    }

    [Fact]
    public void Admin_warning_counts_one_or_two_prompts_from_the_selected_steps()
    {
        Assert.Equal(1, LmQuickStart.AdminPromptCount(windows: true, addAddresses: true, applyFirewall: false));
        Assert.Equal(1, LmQuickStart.AdminPromptCount(windows: true, addAddresses: false, applyFirewall: true));
        Assert.Equal(2, LmQuickStart.AdminPromptCount(windows: true, addAddresses: true, applyFirewall: true));
        Assert.Equal(1, LmQuickStart.AdminPromptCount(windows: false, addAddresses: true, applyFirewall: true));

        Assert.Equal(LmQuickStart.AdminWarnWinAddr, LmQuickStart.AdminWarning(true, true, false, false));
        Assert.Equal(LmQuickStart.AdminWarnWinAddrDhcp, LmQuickStart.AdminWarning(true, true, false, true));
        Assert.Equal(LmQuickStart.AdminWarnWinFw, LmQuickStart.AdminWarning(true, false, true, true)); // DHCP is ignored without address add
        Assert.DoesNotContain("DHCP", LmQuickStart.AdminWarnWinFw, StringComparison.Ordinal);
        Assert.Equal(LmQuickStart.AdminWarnWinBoth, LmQuickStart.AdminWarning(true, true, true, false));
        Assert.Equal(LmQuickStart.AdminWarnWinBothDhcp, LmQuickStart.AdminWarning(true, true, true, true));
        Assert.Equal(LmQuickStart.AdminWarnLinuxFw, LmQuickStart.AdminWarning(false, false, true, false));
        Assert.Equal(LmQuickStart.AdminWarnLinuxFwAddrs, LmQuickStart.AdminWarning(false, true, true, false));

        Assert.Contains("one UAC prompt", LmQuickStart.AdminWarnWinAddr, StringComparison.Ordinal);
        Assert.Contains("possibly two UAC prompts", LmQuickStart.AdminWarnWinBoth, StringComparison.Ordinal);
        Assert.Contains("pkexec", LmQuickStart.AdminWarnLinuxFw, StringComparison.Ordinal);
        Assert.Contains("The Client itself stays unelevated.", LmQuickStart.AdminWarnWinAddr, StringComparison.Ordinal);
        Assert.Contains("nothing is changed and you can try again.", LmQuickStart.AdminWarnWinAddr, StringComparison.Ordinal);
        Assert.Contains("doesn't need a password", LmQuickStart.AdminWarnLinuxFwAddrs, StringComparison.Ordinal);
        Assert.DoesNotContain("twice", LmQuickStart.AdminWarnLinuxFwAddrs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Windows_plan_warning_follows_the_firewall_checkbox_and_mentions_dhcp_only_when_converting()
    {
        var folders = new[] { new QuickFolderIn("/cabs/A", "A", false, "192.168.1.80", null, null, 1) };
        var blocked = new WindowsFirewallHint(true, false, new[] { "New-NetFirewallRule" }, "blocked");
        var p = LmQuickStart.Plan(folders, new[] { Nic("192.168.1.10") }, "127.0.0.1:28080", LmNetworkMode.Lan,
            windows: true, adapterDhcp: true, windowsFirewall: blocked);
        Assert.True(p.Windows);
        Assert.True(p.ElevateAddresses);
        Assert.True(p.ConvertDhcp);
        Assert.True(p.FirewallLikelyBlocked);
        Assert.Equal(1, LmQuickStart.AdminPromptCount(p, applyFirewall: false));
        Assert.Equal(2, LmQuickStart.AdminPromptCount(p, applyFirewall: true));
        Assert.Equal(LmQuickStart.AdminWarnWinAddrDhcp, LmQuickStart.AdminWarning(p, applyFirewall: false));
        Assert.Equal(LmQuickStart.AdminWarnWinBothDhcp, LmQuickStart.AdminWarning(p, applyFirewall: true));

        var fwOnly = LmQuickStart.Plan(
            new[] { new QuickFolderIn("/cabs/A", "A", false, "192.168.1.10", "192.168.1.245", "127.0.0.1:28080", 1) },
            new[] { Nic("192.168.1.10"), Nic("192.168.1.245") }, "127.0.0.1:28080", LmNetworkMode.Lan,
            windows: true, adapterDhcp: true, windowsFirewall: blocked);
        Assert.False(fwOnly.ElevateAddresses);
        Assert.False(fwOnly.ConvertDhcp);
        Assert.Null(LmQuickStart.AdminWarning(fwOnly, applyFirewall: false));
        Assert.Equal(LmQuickStart.AdminWarnWinFw, LmQuickStart.AdminWarning(fwOnly, applyFirewall: true));

        var linuxFw = LmQuickStart.Plan(folders, new[] { Nic("192.168.1.10") }, "127.0.0.1:28080", LmNetworkMode.Lan,
            linuxFirewall: new LinuxFirewallHint(true, "ufw", new[] { "pkexec ufw allow 48000/udp" }, "blocked"));
        Assert.False(linuxFw.Windows);
        Assert.True(linuxFw.AddressesToAdd.Count > 0);
        Assert.Null(LmQuickStart.AdminWarning(linuxFw, applyFirewall: false));
        Assert.Equal(LmQuickStart.AdminWarnLinuxFwAddrs, LmQuickStart.AdminWarning(linuxFw, applyFirewall: true));
        Assert.Equal(1, LmQuickStart.AdminPromptCount(linuxFw, applyFirewall: true));
    }

    [Fact]
    public void Single_ip_mode_shares_the_lan_address_adds_no_address_and_skips_the_admin_warning()
    {
        var folders = new[] { new QuickFolderIn("/cabs/V29", "V29", false, "192.168.1.80", "192.168.1.245", "127.0.0.1:28080", 1) };
        var p = LmQuickStart.Plan(folders, new[] { Nic("192.168.1.10") }, "127.0.0.1:28080", LmNetworkMode.SingleIp, windows: true, adapterDhcp: true);
        Assert.True(p.CanApply, string.Join(" ", p.Problems));
        Assert.Equal(LmNetworkMode.SingleIp, p.Mode);
        Assert.True(p.SharedIpReuse);
        Assert.Equal("192.168.1.10", p.LmIp);
        Assert.Equal("192.168.1.10", p.Folders[0].PcbIp);
        Assert.Equal("192.168.1.10", p.Folders[0].LmIp);
        Assert.Equal(1, p.Folders[0].Seat);
        Assert.Equal("127.0.0.1:28080", p.Folders[0].Server);
        Assert.Empty(p.AddressesToAdd);
        Assert.False(p.ConvertDhcp);
        Assert.False(p.ElevateAddresses);
        Assert.Null(LmQuickStart.AdminWarning(p, applyFirewall: false));
        Assert.Equal(0, LmQuickStart.AdminPromptCount(p, applyFirewall: false));
        Assert.Contains(LmQuickStart.SingleIpNote, p.Notes);
        Assert.Equal(1, p.Notes.Count(n => n == LmQuickStart.SingleIpNote));
        Assert.Equal(1, p.Notes.Count(n => n.Contains("No extra address is added.", StringComparison.Ordinal)));
    }

    [Fact]
    public void Single_ip_mode_is_refused_when_two_cabs_are_ticked_or_there_is_no_lan_address()
    {
        var two = new[]
        {
            new QuickFolderIn("/cabs/A", "A", false, "192.168.1.10", null, null, 1),
            new QuickFolderIn("/cabs/B", "B", false, null, null, null, 2),
        };
        var p = LmQuickStart.Plan(two, new[] { Nic("192.168.1.10") }, "127.0.0.1:28080", LmNetworkMode.SingleIp);
        Assert.False(p.CanApply);
        Assert.Contains(LmQuickStart.SingleIpOnlyOneCab, p.Problems);
        Assert.False(p.SharedIpReuse);

        var none = LmQuickStart.Plan(
            new[] { new QuickFolderIn("/cabs/A", "A", false, null, null, null, 1) },
            Array.Empty<LmLanCandidate>(), "127.0.0.1:28080", LmNetworkMode.SingleIp);
        Assert.False(none.CanApply);
        Assert.Contains(none.Problems, s => s.Contains("isn't on a network", StringComparison.OrdinalIgnoreCase));
        Assert.False(none.SharedIpReuse);
    }
}
