using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-14] The "the cab can't reach the LM" banner asks the card server first. A cab it never saw register is a game that hasn't
/// come up (stuck loading, held by security software), not a blocked UDP port; only a cab it saw that the LM never heard gets the
/// firewall / VPN advice. The log export gains the firewall, network profile, adapters and VPN facts.
/// </summary>
public class LmHelloCardServerFirstTests : IDisposable
{
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-14T10:00:00Z");

    public void Dispose()
    {
        LogExportNetwork.SnapshotOverride = null;
        LogExportNetwork.RunOverride = null;
        LogExportNetwork.RegistryOverride = null;
    }

    static IPAddress Ip(string s) => IPAddress.Parse(s);
    static LmLanCandidate Lan(string ip) => new("eth0", Ip(ip), 24, true, true, false, 0, "Ethernet");

    // ---- state logic ----

    [Fact]
    public void Cab_never_seen_by_the_card_server_is_not_a_firewall_problem()
    {
        // Registration known, nothing registered: wait 30 s (a slow first load), then say the game hasn't contacted the Client.
        Assert.Equal(LanSetupHint.HelloState.None, LanSetupHint.Hello(true, 0, true, T0, T0.AddSeconds(29), null, true));
        Assert.Equal(LanSetupHint.HelloState.CabNotSeen, LanSetupHint.Hello(true, 0, true, T0, T0.AddSeconds(30), null, true));
        Assert.False(LanSetupHint.HelloMissing(true, 0, true, T0, T0.AddSeconds(90), null, true));
    }

    [Fact]
    public void A_registration_from_an_earlier_launch_does_not_count()
    {
        var old = T0.AddMinutes(-20);
        Assert.False(LanSetupHint.SawCab(old, T0));
        Assert.Equal(LanSetupHint.HelloState.CabNotSeen, LanSetupHint.Hello(true, 0, true, T0, T0.AddSeconds(45), old, true));
        Assert.True(LanSetupHint.SawCab(T0.AddSeconds(8), T0));
        Assert.True(LanSetupHint.SawCab(T0.AddSeconds(-1), T0));   // the Client stamps the start a moment late
        Assert.False(LanSetupHint.SawCab(null, T0));
    }

    [Fact]
    public void Cab_seen_by_the_card_server_but_not_the_lm_waits_twelve_seconds_then_blames_the_network()
    {
        var reg = T0.AddSeconds(6);
        Assert.Equal(LanSetupHint.HelloState.None, LanSetupHint.Hello(true, 0, true, T0, T0.AddSeconds(11), reg, true));
        Assert.Equal(LanSetupHint.HelloState.LmNotHeard, LanSetupHint.Hello(true, 0, true, T0, T0.AddSeconds(12), reg, true));
        Assert.True(LanSetupHint.HelloMissing(true, 0, true, T0, T0.AddSeconds(12), reg, true));
    }

    [Fact]
    public void Nothing_to_say_when_the_lm_is_off_heard_a_cab_or_no_cab_runs()
    {
        foreach (var known in new[] { true, false })
        {
            DateTimeOffset? reg = known ? T0.AddSeconds(5) : null;
            Assert.Equal(LanSetupHint.HelloState.None, LanSetupHint.Hello(false, 0, true, T0, T0.AddMinutes(5), reg, known));
            Assert.Equal(LanSetupHint.HelloState.None, LanSetupHint.Hello(true, 1, true, T0, T0.AddMinutes(5), reg, known));
            Assert.Equal(LanSetupHint.HelloState.None, LanSetupHint.Hello(true, 0, false, T0, T0.AddMinutes(5), reg, known));
            Assert.Equal(LanSetupHint.HelloState.None, LanSetupHint.Hello(true, 0, true, null, T0.AddMinutes(5), reg, known));
        }
    }

    [Fact]
    public void Callers_that_cannot_tell_keep_the_old_lm_only_rule()
    {
        Assert.False(LanSetupHint.HelloMissing(true, 0, true, T0, T0.AddSeconds(11)));
        Assert.True(LanSetupHint.HelloMissing(true, 0, true, T0, T0.AddSeconds(12)));
        Assert.Equal(LanSetupHint.HelloState.LmNotHeard, LanSetupHint.Hello(true, 0, true, T0, T0.AddSeconds(12)));
    }

    // ---- banner text ----

    static LanSetupHint Banner(bool linux, bool lmNotHeard = false, bool notSeen = false, bool? saw = null) =>
        LanSetupHint.Build(new[] { Lan("192.168.1.10") }, Array.Empty<LmFolderLan>(), "192.168.1.10", linux,
            noCabHello: lmNotHeard, cabNotSeen: notSeen, cardServerSawCab: saw);

    [Fact]
    public void Not_seen_banner_says_the_game_has_not_contacted_the_client_and_names_a_next_step()
    {
        foreach (var linux in new[] { false, true })
        {
            var h = Banner(linux, notSeen: true, saw: false);
            Assert.True(h.Any);
            Assert.True(h.CabNotSeen);
            Assert.False(h.NoCabHello);
            Assert.Equal(LanSetupHint.NotSeenTitle, h.Title);
            Assert.Equal(new[] { LanSetupHint.NotSeen, LanSetupHint.NotSeenStep }, h.Messages);
            var all = string.Join(" ", h.Messages);
            Assert.Contains("hasn't contacted the Client yet", all);
            Assert.Contains("Export logs", all);
            Assert.DoesNotContain("reached the card server", all);
            Assert.DoesNotContain("firewall", all, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Lm_not_heard_banner_on_windows_names_both_programs_both_networks_and_vpns()
    {
        var h = Banner(false, lmNotHeard: true, saw: true);
        Assert.True(h.NoCabHello);
        Assert.Null(h.Title);
        Assert.Equal(new[] { LanSetupHint.NoHello, LanSetupHint.NoHelloStepWindows }, h.Messages);
        var all = string.Join(" ", h.Messages);
        Assert.Contains("vsac29_Release.exe", all);
        Assert.Contains("exvs2-client.exe", all);
        Assert.Contains("Private and Public", all);
        Assert.Contains("VPN", all);
        Assert.Contains("reached the Client", all);
    }

    [Fact]
    public void Lm_not_heard_banner_on_linux_does_not_talk_about_windows_firewall()
    {
        var h = Banner(true, lmNotHeard: true, saw: true);
        var all = string.Join(" ", h.Messages);
        Assert.Contains("VPN", all);
        Assert.DoesNotContain("Windows", all);
        Assert.DoesNotContain(".exe", all);
        Assert.Equal(LanSetupHint.NoHelloStepOther, LanSetupHint.NoHelloStep(false));
        Assert.Equal(LanSetupHint.NoHelloStepWindows, LanSetupHint.NoHelloStep(true));
    }

    [Fact]
    public void Unchecked_banner_never_claims_the_cab_reached_the_card_server()
    {
        foreach (bool? saw in new bool?[] { null, false })
        {
            var h = Banner(false, lmNotHeard: true, saw: saw);
            Assert.Equal(new[] { LanSetupHint.NoHelloUnchecked }, h.Messages);
        }
        foreach (var text in new[] { LanSetupHint.NoHello, LanSetupHint.NoHelloUnchecked, LanSetupHint.NotSeen, SingleIpShare.NoLmHello(true) })
            Assert.DoesNotContain("card server", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Not_seen_wins_over_lm_not_heard_and_other_advice_keeps_the_default_heading()
    {
        var both = Banner(false, lmNotHeard: true, notSeen: true, saw: false);
        Assert.False(both.NoCabHello);
        Assert.True(both.CabNotSeen);
        Assert.DoesNotContain(LanSetupHint.NoHello, both.Messages);
        // A copied cab IP on top of it: the heading stays the general one.
        var withIp = LanSetupHint.Build(new[] { Lan("10.0.0.128") }, new[] { new LmFolderLan("192.168.1.65", "192.168.1.64", "V29") }, "10.0.0.128", false, cabNotSeen: true);
        Assert.True(withIp.CabNotSeen);
        Assert.Null(withIp.Title);
    }

    [Fact]
    public void Banner_json_carries_the_not_seen_flag_and_title()
    {
        var h = Banner(false, notSeen: true, saw: false);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ClientLanHint.Dto(h), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.True(doc.RootElement.GetProperty("any").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("cabNotSeen").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("noCabHello").GetBoolean());
        Assert.Equal(LanSetupHint.NotSeenTitle, doc.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public void Banner_text_has_no_relay_advice_no_hidden_feature_words_and_american_spelling()
    {
        var texts = new[]
        {
            LanSetupHint.NoHello, LanSetupHint.NoHelloStepWindows, LanSetupHint.NoHelloStepOther, LanSetupHint.NoHelloUnchecked,
            LanSetupHint.NotSeenTitle, LanSetupHint.NotSeen, LanSetupHint.NotSeenStep,
            SingleIpShare.NoCabHelloReached, SingleIpShare.NoCabHelloVpnTip, SingleIpShare.NoLmHello(true), SingleIpShare.NoLmHello(false),
            ClientLogExport.LmTrafficNoneNote, ClientLogExport.LmTrafficOutsideNote,
        };
        foreach (var t in texts)
        {
            Assert.DoesNotContain("roll" + "back", t, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("relay", t, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("colour", t, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("honour", t, StringComparison.OrdinalIgnoreCase);
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(t, @"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b"), t);
        }
    }

    // ---- health check ----

    static LmHealthSnapshot Snap(int heard = 0, bool known = true, DateTimeOffset? reg = null, double upSeconds = 60, string bound = "192.168.1.10", bool shared = true) =>
        new(true, "127.0.0.1:28080", LmMode.Local, LmState.Running, bound, false, heard, true, T0, T0.AddSeconds(upSeconds), null, null,
            SharedIpReuse: shared, CabRegisteredAt: reg, CabRegisteredKnown: known);

    static readonly LmHealthFolder[] OneShared = { new("Cab1", "192.168.1.10", "192.168.1.10", "127.0.0.1:28080", 1, true) };

    [Fact]
    public void Shared_address_health_asks_the_card_server_first()
    {
        var adapters = new[] { Lan("192.168.1.10") };
        var notSeen = LmHealthCheck.Run(OneShared, adapters, Snap(reg: null), windows: true).Items.Single(i => i.Id == "cab_hello");
        Assert.Equal(LmHealthLevel.Bad, notSeen.Level);
        Assert.Equal(LanSetupHint.NotSeen + " " + LanSetupHint.NotSeenStep, notSeen.Message);

        var seen = LmHealthCheck.Run(OneShared, adapters, Snap(reg: T0.AddSeconds(5)), windows: true).Items.Single(i => i.Id == "cab_hello");
        Assert.Equal(LmHealthLevel.Bad, seen.Level);
        Assert.Equal(SingleIpShare.NoLmHello(true), seen.Message);
        Assert.Equal(LmHealthCheck.FixUnifyLmIp, seen.Fix);
        Assert.Contains("vsac29_Release.exe", seen.Message);
        Assert.Contains("VPN", seen.Message);

        var linux = LmHealthCheck.Run(OneShared, adapters, Snap(reg: T0.AddSeconds(5)), windows: false).Items.Single(i => i.Id == "cab_hello");
        Assert.Equal(SingleIpShare.NoLmHello(false), linux.Message);
        Assert.DoesNotContain("Windows", linux.Message);

        // Registration unknown: the old shared-address line, which never claims the card server saw the cab.
        var unknown = LmHealthCheck.Run(OneShared, adapters, Snap(known: false), windows: true).Items.Single(i => i.Id == "cab_hello");
        Assert.Equal(SingleIpShare.NoCabHello, unknown.Message);

        // Waiting: still inside the grace time.
        var young = LmHealthCheck.Run(OneShared, adapters, Snap(reg: null, upSeconds: 20), windows: true).Items.Single(i => i.Id == "cab_hello");
        Assert.Equal(LmHealthLevel.Warn, young.Level);

        // The cab found the LM: green, whatever the registration says.
        var found = LmHealthCheck.Run(OneShared, adapters, Snap(heard: 1, reg: null), windows: true);
        Assert.True(found.Ready, string.Join(" | ", found.Items.Select(i => i.Id + "=" + i.Level + ":" + i.Message)));
    }

    [Fact]
    public void Separate_address_health_asks_the_card_server_first()
    {
        var folders = new[] { new LmHealthFolder("Cab1", "192.168.1.69", "192.168.1.245", "127.0.0.1:28080", 1, true) };
        var adapters = new[] { Lan("192.168.1.69"), Lan("192.168.1.245") };
        string Msg(LmHealthSnapshot s, bool win = true) => LmHealthCheck.Run(folders, adapters, s, windows: win).Items.Single(i => i.Id == "cab_hello").Message;
        var saw = Snap(reg: T0.AddSeconds(4), bound: "192.168.1.245", shared: false);
        Assert.Equal(LanSetupHint.NoHello + " " + LanSetupHint.NoHelloStepWindows, Msg(saw));
        Assert.Equal(LanSetupHint.NoHello + " " + LanSetupHint.NoHelloStepOther, Msg(saw, false));
        Assert.Equal(LanSetupHint.NotSeen + " " + LanSetupHint.NotSeenStep, Msg(Snap(reg: null, bound: "192.168.1.245", shared: false)));
        Assert.Equal(LanSetupHint.NoHelloUnchecked, Msg(Snap(known: false, bound: "192.168.1.245", shared: false)));
    }

    // ---- the card server stamps only a cab ----

    [Fact]
    public async Task Card_server_remembers_when_a_cabinet_registered()
    {
        await using var s = await TestServer.Start();
        Assert.Null(s.Ctx.Game.LastCabinetRegisteredAt);
        var before = DateTimeOffset.UtcNow.AddSeconds(-2);
        await s.Send(new FakeCab("CAB-REG-STAMP-0001").RegisterPcb());
        var at = s.Ctx.Game.LastCabinetRegisteredAt;
        Assert.NotNull(at);
        Assert.InRange(at!.Value, before, DateTimeOffset.UtcNow.AddSeconds(2));
    }

    [Fact]
    public async Task A_live_monitor_registering_is_not_a_cab()
    {
        await using var s = await TestServer.Start();
        var req = new FakeCab("CAB-REG-STAMP-0002").RegisterPcb();
        req.RegisterPcb.PcbType = PcbType.PcbLiveMonitor;
        await s.Send(req);
        Assert.Null(s.Ctx.Game.LastCabinetRegisteredAt);
    }

    // ---- log export: network facts ----

    static LogExportNetwork.AdapterInfo Eth(string name = "Ethernet", params string[] ips) =>
        new(name, "Ethernet", "Realtek PCIe GbE", ips.Length == 0 ? new[] { "192.168.x.x/24 (private)" } : ips, true, false, false, null);

    static string Text(LogExportNetwork.NetworkSnapshot n) { var sb = new StringBuilder(); LogExportNetwork.Append(sb, n); return sb.ToString(); }

    [Fact]
    public void Network_section_lists_firewall_profile_adapters_and_vpns()
    {
        var vpn = new LogExportNetwork.AdapterInfo("Radmin VPN", "Ethernet", "Famatech Radmin VPN Ethernet Adapter", new[] { "26.x.x.x/8 (Radmin VPN range)" }, false, false, true, "name looks like a VPN");
        var text = Text(new(new("on", "on", "off"), new[] { ("Wi-Fi", "Public") }, new[] { Eth("Wi-Fi"), vpn }, true));
        Assert.Contains("Windows Firewall: Domain on, Private on, Public off", text);
        Assert.Contains("Network profile in use: Wi-Fi = Public", text);
        Assert.Contains("Wi-Fi (Ethernet)", text);
        Assert.Contains("192.168.x.x/24 (private)", text);
        Assert.Contains("VPN adapters that are up:", text);
        Assert.Contains("Radmin VPN", text);
        Assert.Contains("(name looks like a VPN)", text);
        Assert.DoesNotContain("192.168.1.", text);

        var none = Text(new(new(null, null, null), Array.Empty<(string, string)>(), new[] { Eth() }, true));
        Assert.Contains("Domain unknown, Private unknown, Public unknown", none);
        Assert.Contains("Network profile in use: unknown", none);
        Assert.Contains("VPN adapters that are up: none", none);

        var linux = Text(new(null, Array.Empty<(string, string)>(), new[] { Eth("eth0") }, false));
        Assert.Contains("not applicable", linux);
        Assert.DoesNotContain("Network profile", linux);
    }

    [Fact]
    public void Masked_addresses_name_the_range_but_never_a_public_address()
    {
        Assert.Equal("192.168.x.x/24 (private)", LogExportNetwork.MaskV4(Ip("192.168.1.77"), 24));
        Assert.Equal("10.x.x.x/8 (private)", LogExportNetwork.MaskV4(Ip("10.1.2.3"), 8));
        Assert.Equal("172.20.x.x/16 (private)", LogExportNetwork.MaskV4(Ip("172.20.5.9"), 16));
        Assert.StartsWith("169.254.x.x", LogExportNetwork.MaskV4(Ip("169.254.3.4"), 16));
        Assert.Contains("Radmin", LogExportNetwork.MaskV4(Ip("26.4.5.6"), 8));
        Assert.Contains("Hamachi", LogExportNetwork.MaskV4(Ip("25.4.5.6"), 8));
        Assert.Contains("Tailscale", LogExportNetwork.MaskV4(Ip("100.101.102.103"), 10));
        var pub = LogExportNetwork.MaskV4(Ip("203.0.113.45"), 24);
        Assert.Equal("public address (hidden)", pub);
        Assert.DoesNotContain("203", pub);
        Assert.Equal("IPv6 (hidden)", LogExportNetwork.MaskV4(Ip("2001:db8::1"), 64));
    }

    [Fact]
    public void Vpn_adapters_are_spotted_by_name_address_range_or_ppp()
    {
        var none = Array.Empty<IPAddress>();
        Assert.NotNull(LogExportNetwork.VpnWhy("Ethernet 2", "NordLynx Tunnel", NetworkInterfaceType.Ethernet, none));
        Assert.NotNull(LogExportNetwork.VpnWhy("Local Area Connection", "TAP-Windows Adapter V9", NetworkInterfaceType.Ethernet, none));
        Assert.NotNull(LogExportNetwork.VpnWhy("WireGuard", "Wintun Userspace Tunnel", NetworkInterfaceType.Unknown, none));
        Assert.NotNull(LogExportNetwork.VpnWhy("Ethernet 3", "Some adapter", NetworkInterfaceType.Ethernet, new[] { Ip("26.1.2.3") }));
        Assert.NotNull(LogExportNetwork.VpnWhy("Ethernet 3", "Some adapter", NetworkInterfaceType.Ethernet, new[] { Ip("100.88.1.2") }));
        Assert.NotNull(LogExportNetwork.VpnWhy("Dial-up", "Link", NetworkInterfaceType.Ppp, none));
        Assert.Null(LogExportNetwork.VpnWhy("Ethernet", "Realtek PCIe GbE Family Controller", NetworkInterfaceType.Ethernet, new[] { Ip("192.168.1.9") }));
        Assert.Null(LogExportNetwork.VpnWhy("Wi-Fi", "Intel(R) Wi-Fi 6 AX200 160MHz", NetworkInterfaceType.Wireless80211, new[] { Ip("10.0.0.5") }));
    }

    [Fact]
    public void Connection_profiles_parse_from_one_object_or_an_array_and_junk_gives_nothing()
    {
        var two = LogExportNetwork.ParseProfiles("[{\"n\":\"Wi-Fi\",\"c\":\"Public\"},{\"n\":\"Ethernet\",\"c\":\"DomainAuthenticated\"}]");
        Assert.Equal(new[] { ("Wi-Fi", "Public"), ("Ethernet", "Domain") }, two);
        Assert.Equal(new[] { ("Ethernet", "Private") }, LogExportNetwork.ParseProfiles("{\"n\":\"Ethernet\",\"c\":\"Private\"}"));
        Assert.Empty(LogExportNetwork.ParseProfiles(""));
        Assert.Empty(LogExportNetwork.ParseProfiles(null));
        Assert.Empty(LogExportNetwork.ParseProfiles("not json"));
        Assert.Empty(LogExportNetwork.ParseProfiles("{\"n\":\"x\"}"));
    }

    [Fact]
    public void Collect_never_throws()
    {
        LogExportNetwork.SnapshotOverride = () => throw new InvalidOperationException("boom");
        var n = LogExportNetwork.Collect();
        Assert.Empty(n.Adapters);
        Assert.Contains("unknown", Text(n));
        LogExportNetwork.SnapshotOverride = null;
        LogExportNetwork.RunOverride = (_, _, _) => throw new InvalidOperationException("no powershell");
        LogExportNetwork.RegistryOverride = (_, _) => throw new InvalidOperationException("no registry");
        var again = LogExportNetwork.Collect();   // the real adapters, with every Windows probe failing
        Assert.NotNull(again);
    }

    [Fact]
    public void Windows_probes_read_the_firewall_policy_and_profile()
    {
        if (!OperatingSystem.IsWindows()) return;
        LogExportNetwork.RegistryOverride = (key, _) => key.EndsWith("PublicProfile") ? 0 : 1;
        LogExportNetwork.RunOverride = (_, _, _) => "{\"n\":\"Wi-Fi\",\"c\":\"Public\"}";
        var n = LogExportNetwork.Collect();
        Assert.Equal(new("on", "on", "off"), n.Firewall);
        Assert.Equal(new[] { ("Wi-Fi", "Public") }, n.Profiles);
    }

    [Fact]
    public void System_info_includes_the_network_section()
    {
        LogExportHardware.SnapshotOverride = () => LogExportHardware.Blank();
        try
        {
            LogExportNetwork.SnapshotOverride = () => new(new("on", "on", "on"), new[] { ("Ethernet", "Private") }, new[] { Eth() }, true);
            var o = new LogExportOptions { Range = "all", IncludeRender = false, RedactIps = true, MaxMb = 50 };
            var text = ClientLogExport.SystemInfoText(Array.Empty<LogExportCab>(), o, T0, null, "0.1.0-test");
            Assert.Contains("Network (for firewall and VPN problems):", text);
            Assert.Contains("Windows Firewall: Domain on, Private on, Public on", text);
            Assert.Contains("Network profile in use: Ethernet = Private", text);
        }
        finally { LogExportHardware.SnapshotOverride = null; }
    }

    [Fact]
    public void A_missing_lm_traffic_log_is_explained_in_the_system_info()
    {
        LogExportItem Item(string zip, bool included) => new(zip, null, "logs", 10, included, null, true);
        var none = ClientLogExport.LmTrafficNote(new[] { Item("system-info.txt", true), Item("logs/cardserver-1.jsonl", true) });
        Assert.Equal(ClientLogExport.LmTrafficNoneNote, none);
        Assert.Contains("no cab ever reached it", none);
        Assert.Null(ClientLogExport.LmTrafficNote(new[] { Item("logs/lm-traffic-20261214.jsonl", true) }));
        Assert.Equal(ClientLogExport.LmTrafficOutsideNote, ClientLogExport.LmTrafficNote(new[] { Item("logs/lm-traffic-20261201.jsonl", false) }));
    }
}
