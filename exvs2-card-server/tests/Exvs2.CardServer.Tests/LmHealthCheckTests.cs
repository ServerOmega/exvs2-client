using System.Net;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class LmHealthCheckTests
{
    static IPAddress Ip(string s) => IPAddress.Parse(s);
    static LmLanCandidate Lan(string ip, bool gw = true, bool up = true, bool loop = false) =>
        new("eth0", Ip(ip), 24, gw, up, loop, 0, "Ethernet");

    static LmHealthSnapshot Snap(
        bool card = true, string server = "127.0.0.1:28080", LmMode mode = LmMode.Local, LmState state = LmState.Running,
        string? bound = "192.168.1.245", bool other = false, int heard = 0, bool cabRunning = false,
        LinuxFirewallHint? linux = null, WindowsFirewallHint? windows = null, bool sharedIpReuse = false) =>
        new(card, server, mode, state, bound, other, heard, cabRunning, null, DateTimeOffset.UnixEpoch, linux, windows, sharedIpReuse);

    [Fact]
    public void Ready_when_card_server_lm_and_folders_agree()
    {
        var folders = new[] { new LmHealthFolder("Cab1", "192.168.1.69", "192.168.1.245", "127.0.0.1:28080", 1, true) };
        var adapters = new[] { Lan("192.168.1.69"), Lan("192.168.1.245") };
        var r = LmHealthCheck.Run(folders, adapters, Snap());
        Assert.True(r.Ready);
        Assert.False(r.AnyProblem);
        Assert.All(r.Items, i => Assert.Equal(LmHealthLevel.Ok, i.Level));
    }

    [Fact]
    public void Flags_shared_cab_and_lm_ip_missing_seats_wrong_server_and_another_lm()
    {
        var folders = new[]
        {
            new LmHealthFolder("A", "192.168.1.69", "192.168.1.69", "10.0.0.9:28080", null, true),
            new LmHealthFolder("B", "192.168.1.69", "192.168.1.245", "127.0.0.1:28080", 1, true),
        };
        var adapters = new[] { Lan("192.168.1.69") };
        var r = LmHealthCheck.Run(folders, adapters, Snap(bound: "192.168.1.69", other: true, state: LmState.Blocked));
        Assert.False(r.Ready);
        Assert.Contains(r.Items, i => i.Id == "cab_ips" && i.Level == LmHealthLevel.Bad);
        Assert.Contains(r.Items, i => i.Id == "server_url" && i.Fix == "write_server");
        Assert.Contains(r.Items, i => i.Id == "seats" && i.Fix == "assign_seats");
        Assert.Contains(r.Items, i => i.Id == "other_lm" && i.Level == LmHealthLevel.Bad);
        Assert.Contains(r.Items, i => i.Id == "lm_ini_agrees" && i.Fix == "unify_lm_ip");
    }

    [Fact]
    public void This_pc_only_accepts_loopback_addresses_and_the_card_server_on_127_0_0_1()
    {
        var folders = new[] { new LmHealthFolder("Cab1", "127.0.0.3", "127.0.0.2", "127.0.0.1:28080", 1, true) };
        var adapters = new[] { Lan("127.0.0.1", gw: false, loop: true) };
        var r = LmHealthCheck.Run(folders, adapters, Snap(bound: "127.0.0.2"), thisPcOnly: true);
        Assert.True(r.Ready, string.Join(" | ", r.Items.Select(i => i.Id + "=" + i.Level + ":" + i.Message)));
    }

    [Fact]
    public void ServerPointsHere_accepts_localhost_and_a_local_lan_ip_on_the_card_server_port()
    {
        var local = new HashSet<string> { "192.168.1.69" };
        Assert.True(LmHealthCheck.ServerPointsHere("127.0.0.1:28080", 28080, local, false));
        Assert.True(LmHealthCheck.ServerPointsHere("localhost:28080", 28080, local, false));
        Assert.True(LmHealthCheck.ServerPointsHere("192.168.1.69:28080", 28080, local, false));
        Assert.False(LmHealthCheck.ServerPointsHere("192.168.1.69:28081", 28080, local, false));
        Assert.False(LmHealthCheck.ServerPointsHere("203.0.113.9:28080", 28080, local, false));
    }

    [Fact]
    public void Shared_ip_reuse_allows_one_cab_on_the_lm_address_and_still_flags_two_cabs()
    {
        var folders = new[] { new LmHealthFolder("Cab1", "192.168.1.10", "192.168.1.10", "127.0.0.1:28080", 1, true) };
        var adapters = new[] { Lan("192.168.1.10") };
        // [2026-12-03] Single IP is green only once the cab has really found the LM.
        var waiting = LmHealthCheck.Run(folders, adapters, Snap(bound: "192.168.1.10", sharedIpReuse: true));
        Assert.False(waiting.Ready);
        Assert.Contains(waiting.Items, i => i.Id == "cab_hello" && i.Level == LmHealthLevel.Warn && i.Message == SingleIpShare.WaitingForCab);
        var ok = LmHealthCheck.Run(folders, adapters, Snap(bound: "192.168.1.10", sharedIpReuse: true, heard: 1));
        Assert.True(ok.Ready, string.Join(" | ", ok.Items.Select(i => i.Id + "=" + i.Level + ":" + i.Message)));
        Assert.Contains(ok.Items, i => i.Id == "lm_own_address" && i.Level == LmHealthLevel.Ok && i.Message.Contains("network address", StringComparison.Ordinal));
        Assert.Contains(ok.Items, i => i.Id == "cab_ips" && i.Level == LmHealthLevel.Ok && i.Message.Contains("network address", StringComparison.Ordinal));

        // Stand-in LM (Local) with one cab sharing this PC's address is fine even without the older SharedIpReuse flag.
        var off = LmHealthCheck.Run(folders, adapters, Snap(bound: "192.168.1.10"));
        Assert.False(off.Ready);
        Assert.Contains(off.Items, i => i.Id == "lm_own_address" && i.Level == LmHealthLevel.Ok && i.Message.Contains("network address", StringComparison.Ordinal));
        Assert.Contains(off.Items, i => i.Id == "cab_ips" && i.Level == LmHealthLevel.Ok && i.Message.Contains("network address", StringComparison.Ordinal));
        Assert.Contains(off.Items, i => i.Id == "cab_hello" && i.Level == LmHealthLevel.Warn);

        var official = LmHealthCheck.Run(folders, adapters, Snap(mode: LmMode.Official, bound: "192.168.1.10"));
        Assert.False(official.Ready);
        Assert.Contains(official.Items, i => i.Id == "lm_own_address" && i.Level == LmHealthLevel.Bad);
        Assert.Contains(official.Items, i => i.Id == "cab_ips" && i.Level == LmHealthLevel.Bad);

        var two = new[]
        {
            new LmHealthFolder("A", "192.168.1.10", "192.168.1.10", "127.0.0.1:28080", 1, true),
            new LmHealthFolder("B", "192.168.1.11", "192.168.1.10", "127.0.0.1:28080", 2, true),
        };
        var r = LmHealthCheck.Run(two, new[] { Lan("192.168.1.10"), Lan("192.168.1.11") }, Snap(bound: "192.168.1.10", sharedIpReuse: true));
        Assert.False(r.Ready);
        Assert.Contains(r.Items, i => i.Id == "lm_own_address" && i.Level == LmHealthLevel.Bad);
        Assert.Contains(r.Items, i => i.Id == "cab_ips" && i.Level == LmHealthLevel.Bad);

        // A missing or leftover folder does not turn a one-cab stand-in setup into a multi-cab IP conflict.
        var withGone = new[]
        {
            new LmHealthFolder("Cab1", "192.168.1.10", "192.168.1.10", "127.0.0.1:28080", 1, true),
            new LmHealthFolder("Old", "192.168.1.10", "192.168.1.10", "127.0.0.1:28080", 1, false),
        };
        var stale = LmHealthCheck.Run(withGone, adapters, Snap(bound: "192.168.1.10", heard: 1));
        Assert.True(stale.Ready, string.Join(" | ", stale.Items.Select(i => i.Id + "=" + i.Level + ":" + i.Message)));
    }
}
