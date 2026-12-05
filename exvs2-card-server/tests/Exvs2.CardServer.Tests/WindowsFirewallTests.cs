using Exvs2.CardServer.Local.Net;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class WindowsFirewallTests
{
    [Fact]
    public void Inspect_unknown_without_a_snapshot_and_clear_when_the_rule_exists()
    {
        var unknown = WindowsFirewall.Inspect(null);
        Assert.True(unknown.Unknown);
        Assert.Contains("New-NetFirewallRule", unknown.Commands[0]);
        Assert.Contains("48000", unknown.Commands[0]);
        Assert.Contains("49000-49015", unknown.Commands[0]);
        Assert.Contains("Private,Domain", unknown.Commands[0]);
        Assert.Equal(WindowsFirewall.RuleName, unknown.RuleName);
        Assert.Equal(WindowsFirewallHint.None, WindowsFirewall.Inspect(new WindowsFirewallSnapshot(true, true)));
        var blocked = WindowsFirewall.Inspect(new WindowsFirewallSnapshot(true, false));
        Assert.True(blocked.LikelyBlocked);
        Assert.False(blocked.Unknown);
    }

    [Fact]
    public void Apply_script_creates_the_named_rule_and_writes_the_result_file()
    {
        var s = WindowsFirewall.ApplyScript(@"C:\data\fw.json");
        Assert.Contains(WindowsFirewall.RuleName, s);
        Assert.Contains("New-NetFirewallRule", s);
        Assert.Contains("-Profile Private,Domain", s);
        Assert.Contains("-LiteralPath 'C:\\data\\fw.json'", s);
        Assert.DoesNotContain("Any", s.Split('\n').FirstOrDefault(l => l.Contains("Profile")) ?? "");
    }

    [Fact]
    public void Linux_pkexec_maps_sudo_lines_only_when_the_firewall_looks_blocked()
    {
        var hint = new LinuxFirewallHint(true, "ufw", new[] { "sudo ufw allow 48000/udp", "echo skip" }, "blocked");
        var cmds = LinuxFirewall.PkexecCommands(hint);
        Assert.Equal("pkexec ufw allow 48000/udp", cmds[0]);
        Assert.Equal("echo skip", cmds[1]);
        Assert.Empty(LinuxFirewall.PkexecCommands(LinuxFirewallHint.None));
    }
}
