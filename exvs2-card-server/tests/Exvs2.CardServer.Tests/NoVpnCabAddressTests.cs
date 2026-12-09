using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Exvs2LmStandin.Config;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-09] A cab or LM never uses a VPN address from the Radmin, Hamachi or Tailscale/CGNAT ranges: the range classifier, the LM auto-pick, the
/// saved-address repair, the plain Home lines, the cab's own STUN check and the matchmaker refusal log line.</summary>
public class NoVpnCabAddressTests
{
    static IPAddress Ip(string s) => IPAddress.Parse(s);
    static LmLanCandidate Nic(string name, string ip, int prefix = 24, bool gw = true, int order = 0, string? desc = null) =>
        new(name, Ip(ip), prefix, gw, true, false, order, desc ?? name);
    static LmLanCandidate Eth(string ip = "192.168.1.20", int order = 0) => Nic("Ethernet", ip, order: order, desc: "Intel(R) Ethernet Connection (7) I219-V");
    static LmLanCandidate Radmin(string ip = "26.88.4.7") => Nic("Radmin VPN", ip, 8, gw: false, order: 1, desc: "Famatech Radmin VPN Ethernet Adapter");

    // ---- the range classifier ----

    [Theory]
    [InlineData("26.0.0.1", true)]            // Radmin VPN
    [InlineData("26.88.4.7", true)]
    [InlineData("26.255.255.254", true)]
    [InlineData("25.0.0.1", true)]            // Hamachi
    [InlineData("25.200.3.4", true)]
    [InlineData("100.64.0.1", true)]          // Tailscale and carrier-grade NAT
    [InlineData("100.101.2.3", true)]
    [InlineData("100.127.255.255", true)]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.128.0.1", false)]
    [InlineData("24.1.1.1", false)]
    [InlineData("27.1.1.1", false)]
    [InlineData("5.1.2.3", false)]            // old Hamachi range: public space, so it is caught by adapter name only
    [InlineData("10.147.17.5", false)]        // ZeroTier picks any range: adapter name only
    [InlineData("192.168.1.20", false)]
    [InlineData("172.16.4.9", false)]
    [InlineData("10.0.0.2", false)]
    [InlineData("127.0.0.1", false)]
    public void The_range_classifier_knows_the_VPN_ranges(string ip, bool vpn)
    {
        Assert.Equal(vpn, LanAddress.IsVpnRange(Ip(ip)));
        Assert.Equal(vpn, CabIpRepair.IsVpnAddress(ip));
    }

    [Fact]
    public void The_listen_auto_pick_never_takes_a_VPN_address()
    {
        var c = new[]
        {
            new LanAddress.Candidate("Radmin VPN", Ip("26.88.4.7"), true, true, false, 0),     // even with a gateway and first in the OS order
            new LanAddress.Candidate("Ethernet", Ip("192.168.1.20"), false, true, false, 1),
        };
        Assert.Equal(Ip("192.168.1.20"), LanAddress.Pick(c));
        Assert.Null(LanAddress.Pick(c.Take(1)));
        Assert.DoesNotContain(LanAddress.Qualifying(c), x => x.Interface == "Radmin VPN");
    }

    // ---- the LM auto-pick ----

    [Fact]
    public void WithoutVpn_drops_VPN_addresses_only_while_an_ordinary_one_exists()
    {
        var both = new[] { Radmin(), Eth(), Nic("ZeroTier One", "10.147.17.5", gw: false, order: 2) };
        // ZeroTier (any range) keeps the older rule: it stays listed, but after the real adapter
        Assert.Equal(new[] { "192.168.1.20", "10.147.17.5" }, LmLanPick.WithoutVpn(both).Select(c => c.Address.ToString()));
        var onlyVpn = new[] { Radmin() };
        Assert.Single(LmLanPick.WithoutVpn(onlyVpn));
        Assert.True(LmLanPick.OnlyVpnAddresses(onlyVpn));
        Assert.False(LmLanPick.OnlyVpnAddresses(both));
        Assert.True(LmLanPick.IsVirtual(Nic("Some Adapter", "26.1.2.3")));   // by number, with an innocent name
    }

    [Fact]
    public void The_LM_auto_pick_skips_a_Radmin_address_even_when_lmnfig_names_it()
    {
        var adapters = new[] { Radmin(), Eth(), Eth("192.168.1.21", 2) };
        // the cab is already on the LAN, lmnfig.ini still holds the Radmin address
        var r = LmLanPick.Choose("auto", adapters, new[] { new LmFolderLan("192.168.1.20", "26.88.4.7") }, windows: true);
        Assert.Equal(Ip("192.168.1.21"), r.Address);
        // the copied install: both files hold the Radmin address. Nothing is picked from them (never the VPN address); Play's repair moves the files first
        var copied = LmLanPick.Choose("auto", adapters, new[] { new LmFolderLan("26.88.4.7", "26.88.4.7") }, windows: true);
        Assert.True(copied.Address is null || !LanAddress.IsVpnRange(copied.Address));
    }

    [Fact]
    public void A_saved_LM_address_in_a_VPN_range_is_ignored_for_a_real_one()
    {
        var r = LmLanPick.Choose("26.88.4.7", new[] { Radmin(), Eth() }, new[] { new LmFolderLan("192.168.1.20", "192.168.1.20") }, windows: true);
        Assert.NotNull(r.Address);
        Assert.False(LanAddress.IsVpnRange(r.Address!));
        Assert.Equal(LmLanPick.IgnoredGone, r.Ignored);
    }

    [Fact]
    public void With_only_a_VPN_address_nothing_is_picked_and_one_plain_line_says_why()
    {
        var r = LmLanPick.Choose("auto", new[] { Radmin() }, Array.Empty<LmFolderLan>(), windows: true);
        Assert.Null(r.Address);
        Assert.Equal(LmLanPick.OnlyVpn, r.Message);
        Assert.DoesNotContain("\n", LmLanPick.OnlyVpn);
    }

    // ---- the planner moves a saved VPN address ----

    static AutoNetworkInput Input(IReadOnlyList<LmLanCandidate> adapters, string cab, string lm, string saved = "auto") =>
        new(new NetSnapshot("Ethernet", "192.168.1.20", 24, "192.168.1.1", ""), adapters, new AutoNetworkState(),
            new[] { new QuickFolderIn("C:/cabs/V29", "V29", true, cab, lm, "127.0.0.1:28080", 1) },
            saved, null, 28080, true, Exvs2.CardServer.Local.Net.LinuxFirewallHint.None, WindowsFirewallHint.None);

    [Fact]
    public void A_copied_install_on_a_Radmin_address_is_replanned_to_the_real_LAN_address()
    {
        // The Radmin adapter is on this PC, so before this fix the setup counted as "consistent" and was never touched.
        var d = AutoNetwork.Decide(Input(new[] { Eth(), Radmin() }, "26.88.4.7", "26.88.4.7"));
        Assert.True(d.Applicable);
        Assert.False(d.Consistent);
        Assert.True(d.VpnRepair);
        Assert.True(d.NeedsFolderWrite);
        Assert.False(d.NeedsAddresses);   // one cab shares this PC's address: nothing to add, no administrator prompt
        var f = Assert.Single(d.Plan!.Folders);
        Assert.Equal("192.168.1.20", f.PcbIp);
        Assert.False(LanAddress.IsVpnRange(Ip(f.LmIp)));
    }

    [Fact]
    public void A_setup_on_a_real_LAN_address_is_left_alone_with_a_VPN_adapter_present()
    {
        var d = AutoNetwork.Decide(Input(new[] { Eth(), Radmin() }, "192.168.1.20", "192.168.1.20"));
        Assert.True(d.Consistent);
        Assert.False(d.VpnRepair);
        Assert.False(d.Needed);
    }

    [Fact]
    public void A_saved_LM_setting_in_a_VPN_range_is_reset()
    {
        var d = AutoNetwork.Decide(Input(new[] { Eth(), Radmin() }, "192.168.1.20", "192.168.1.20", saved: "26.88.4.7"));
        Assert.True(d.ResetLanIp);
        Assert.True(d.VpnRepair);
    }

    [Fact]
    public void With_only_a_VPN_address_the_planner_changes_nothing_and_says_so_once()
    {
        var d = AutoNetwork.Decide(Input(new[] { Radmin() }, "26.88.4.7", "26.88.4.7"));
        Assert.True(d.OnlyVpn);
        Assert.Equal(LmLanPick.OnlyVpn, d.Line);
        Assert.False(d.Needed);
        Assert.False(d.VpnRepair);
    }

    [Fact]
    public void The_main_network_is_never_a_VPN_adapter_while_a_real_one_exists()
    {
        var snap = AutoNetwork.Take(new[] { Radmin(), Eth() }, new Dictionary<string, IPAddress> { ["Radmin VPN"] = Ip("26.0.0.1"), ["Ethernet"] = Ip("192.168.1.1") }, _ => null)!;
        Assert.Equal("Ethernet", snap.Interface);
        Assert.Equal("192.168.1.20", snap.Address);
    }

    // ---- Home lines ----

    static LmHealthSnapshot Snap(string? cabOnline = null) =>
        new(true, "127.0.0.1:28080", LmMode.Local, LmState.Running, "192.168.1.20", false, 1, false, null, DateTimeOffset.UnixEpoch, null, null, true, false, null, cabOnline);

    [Fact]
    public void Home_says_in_one_plain_line_when_a_cab_is_set_to_a_VPN_address()
    {
        var folders = new[] { new LmHealthFolder("Cab1", "26.88.4.7", "192.168.1.20", "127.0.0.1:28080", 1, true) };
        var r = LmHealthCheck.Run(folders, new[] { Eth() }, Snap());
        var item = r.Items.Single(i => i.Id == "cab_ips");
        Assert.Equal(LmHealthLevel.Bad, item.Level);
        Assert.Equal(LmHealthCheck.VpnCab, item.Message);
        Assert.Equal(LmHealthCheck.FixAssignIps, item.Fix);
        Assert.DoesNotContain("26.", item.Message);
    }

    [Fact]
    public void Home_shows_the_cab_online_line_only_when_the_cab_check_failed()
    {
        var folders = new[] { new LmHealthFolder("Cab1", "192.168.1.20", "192.168.1.20", "127.0.0.1:28080", 1, true) };
        Assert.DoesNotContain(LmHealthCheck.Run(folders, new[] { Eth() }, Snap()).Items, i => i.Id == "cab_online");
        var bad = LmHealthCheck.Run(folders, new[] { Eth() }, Snap(CabStunCheck.NoAnswerLine)).Items.Single(i => i.Id == "cab_online");
        Assert.Equal(LmHealthLevel.Bad, bad.Level);
        Assert.Equal(CabStunCheck.NoAnswerLine, bad.Message);
    }

    // ---- the cab's own STUN check ----

    [Fact]
    public void The_STUN_request_and_answer_follow_the_wire_format()
    {
        var txn = Enumerable.Range(1, 12).Select(x => (byte)x).ToArray();
        var req = CabStunCheck.BuildRequest(txn);
        Assert.Equal(20, req.Length);
        Assert.Equal(new byte[] { 0, 1, 0, 0, 0x21, 0x12, 0xA4, 0x42 }, req.Take(8).ToArray());
        Assert.Equal(txn, req.Skip(8).ToArray());
        var ans = (byte[])req.Clone(); ans[0] = 0x01; ans[1] = 0x01;
        Assert.True(CabStunCheck.IsAnswer(ans, txn));
        Assert.False(CabStunCheck.IsAnswer(req, txn));                                   // our own request is not an answer
        Assert.False(CabStunCheck.IsAnswer(ans, txn.Reverse().ToArray()));               // another transaction
        Assert.False(CabStunCheck.IsAnswer(ans.Take(10).ToArray(), txn));                // too short
        Assert.Throws<ArgumentException>(() => CabStunCheck.BuildRequest(new byte[5]));
    }

    [Fact]
    public void The_cab_line_names_a_VPN_address_without_naming_any_address()
    {
        Assert.Equal(CabStunCheck.VpnLine, CabStunCheck.LineFor("26.88.4.7"));
        Assert.Equal(CabStunCheck.NoAnswerLine, CabStunCheck.LineFor("192.168.1.20"));
        Assert.Equal(CabStunCheck.NoAnswerLine, CabStunCheck.LineFor(null));
        foreach (var l in new[] { CabStunCheck.VpnLine, CabStunCheck.NoAnswerLine })
        {
            Assert.DoesNotContain("\n", l);
            Assert.DoesNotContain("STUN", l);
        }
    }

    [Fact]
    public async Task The_STUN_check_passes_with_an_answering_server_and_fails_without_one()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var cts = new CancellationTokenSource();
        var serve = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var got = await server.ReceiveAsync(cts.Token);
                    var ans = (byte[])got.Buffer.Clone(); ans[0] = 0x01; ans[1] = 0x01;
                    await server.SendAsync(ans, ans.Length, got.RemoteEndPoint);
                }
            }
            catch (OperationCanceledException) { }
        });
        Assert.Equal(CabStunResult.Ok, await CabStunCheck.CheckAsync(IPAddress.Loopback, "127.0.0.1", port, TimeSpan.FromSeconds(2)));
        cts.Cancel(); server.Dispose();
        try { await serve; } catch (Exception) { }

        // nobody answering on that port
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var quiet = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;
        Assert.Equal(CabStunResult.NoAnswer, await CabStunCheck.CheckAsync(IPAddress.Loopback, "127.0.0.1", quiet, TimeSpan.FromMilliseconds(150)));
        // an address that isn't on this PC can't be bound: nothing to say about the cab
        Assert.Equal(CabStunResult.CantUse, await CabStunCheck.CheckAsync(Ip("203.0.113.77"), "127.0.0.1", quiet, TimeSpan.FromMilliseconds(150)));
    }

    // ---- matchmaker refusals in the log ----

    [Fact]
    public void A_refusal_line_has_the_status_code_key_reason_and_holder_and_no_ids()
    {
        var l = TagAuthWatch.RefusalLine(403, "/tag/friends/4294967295", "pilot-claimed", "other-key", false);
        Assert.Equal("The matchmaker refused /tag/friends: HTTP 403 (key: pilot-claimed, holder: other-key).", l);
        Assert.DoesNotContain("4294967295", l);
        Assert.Equal("The matchmaker refused /tag/rooms: HTTP 403 (key: proof-required).", TagAuthWatch.RefusalLine(403, "/tag/rooms", "proof-required", null, false));
        Assert.Equal("The matchmaker refused /tag: HTTP 401.", TagAuthWatch.RefusalLine(401, "/tag", null, null, false));
        Assert.Equal("The matchmaker refused a call: HTTP 429.", TagAuthWatch.RefusalLine(429, null, null, null, false));
        Assert.Contains("hook check", TagAuthWatch.RefusalLine(403, "/tag/rooms", null, null, true));
        // header text is cut to plain characters, so a hostile reply can't put a new line or anything else in the log
        var hostile = TagAuthWatch.RefusalLine(403, "/tag/rooms", "x\r\ninjected line", null, false);
        Assert.DoesNotContain("\r", hostile);
        Assert.DoesNotContain("\n", hostile);
        Assert.Contains("key: xinjectedline", hostile);
    }
}
