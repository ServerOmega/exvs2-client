using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

// [2026-11-20] Connection filter: game-route adapter detection, the probe answerer, the per-card filter and its owner-only API.
public sealed class GameLinkTests
{
    [Theory]
    [InlineData(NetworkInterfaceType.Ethernet, "Realtek PCIe GbE Family Controller", false, false, false, "wired")]
    [InlineData(NetworkInterfaceType.Ethernet, "Realtek USB GbE Family Controller", false, false, false, "wired")]
    [InlineData(NetworkInterfaceType.GigabitEthernet, "Intel(R) Ethernet Connection I219-V", false, false, false, "wired")]
    [InlineData(NetworkInterfaceType.Ethernet, "Generic USB adapter", true, false, false, "wifi")]          // wlanapi knows it: USB Wi-Fi dongle saying Ethernet
    [InlineData(NetworkInterfaceType.Ethernet, "TP-Link Wireless USB Adapter", false, false, false, "wifi")]
    [InlineData(NetworkInterfaceType.Ethernet, "802.11ac Wireless LAN Card", false, false, false, "wifi")]
    [InlineData(NetworkInterfaceType.Wireless80211, "Intel(R) Wi-Fi 6 AX201", false, false, false, "wifi")]
    [InlineData(NetworkInterfaceType.Tunnel, "Teredo Tunneling Pseudo-Interface", false, false, false, "unknown")]
    [InlineData(NetworkInterfaceType.Ppp, "WAN Miniport (PPPOE)", false, false, false, "unknown")]
    [InlineData(NetworkInterfaceType.Ethernet, "TAP-Windows Adapter V9", false, false, false, "unknown")]
    [InlineData(NetworkInterfaceType.Ethernet, "WireGuard Tunnel", false, false, false, "unknown")]
    [InlineData(NetworkInterfaceType.Ethernet, "Hyper-V Virtual Ethernet Adapter", false, false, false, "unknown")]
    [InlineData(NetworkInterfaceType.Ethernet, "Remote NDIS based Internet Sharing Device", false, false, false, "unknown")]
    [InlineData(NetworkInterfaceType.Ethernet, "Apple Mobile Device Ethernet", false, false, false, "unknown")]
    [InlineData(NetworkInterfaceType.Ethernet, "", false, true, false, "unknown")]   // Linux: virtual (no device / tun)
    [InlineData(NetworkInterfaceType.Ethernet, "", false, false, true, "unknown")]   // Linux: rndis_host / ipheth tethering
    [InlineData(NetworkInterfaceType.Ethernet, "", true, false, false, "wifi")]      // Linux: sysfs wireless
    [InlineData(NetworkInterfaceType.Wwanpp, "Mobile Broadband", false, false, false, "unknown")]
    [InlineData(NetworkInterfaceType.Unknown, "Something", false, false, false, "unknown")]
    public void Classify(NetworkInterfaceType type, string desc, bool wlan, bool virt, bool tether, string want) =>
        Assert.Equal(want, GameLink.Classify(new NicFacts(type, desc, wlan, virt, tether)));

    [Fact]
    public void Old_wired_or_unknown_saves_load_as_wired_first_and_strict_stays_strict()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cf-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "connection-filter.json"),
                """{"1":"wired-or-unknown","2":{"filter":"wired-or-unknown","minBars":3,"noWiden":false,"sameRegion":true},"3":{"filter":"wired-only","strictWired":true},"4":{"filter":"wired-or-unknown","strictWired":true}}""");
            var s = new ConnFilterStore(dir);
            Assert.Equal(new ConnPrefs("wired-only", 0, false), s.Prefs(1));
            Assert.Equal(new ConnPrefs("wired-only", 3, false, true), s.Prefs(2));     // bars and region kept as they were
            Assert.True(s.Prefs(3).StrictWired);
            Assert.False(s.Prefs(4).StrictWired);                                      // strict was never valid with it: Wired first
            Assert.Equal("wired-only", ConnFilters.Clean("Wired-Or-Unknown"));
            Assert.True(ConnFilters.Valid("wired-or-unknown"));                        // an older page can still save
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void WorstRouteWins()
    {
        Assert.Equal("wifi", GameLink.Worst(new[] { "wired", "wifi", "unknown" }));
        Assert.Equal("unknown", GameLink.Worst(new[] { "wired", "unknown" }));
        Assert.Equal("wired", GameLink.Worst(new[] { "wired", "wired" }));
    }

    [Fact]
    public void DetectChecksEveryGameRouteAndCachesUntilAChange()
    {
        // matchmaker goes out the wired NIC, the relay hub's route goes out a Wi-Fi NIC (e.g. a split route)
        var wiredLocal = IPAddress.Parse("10.0.0.2");
        var wifiLocal = IPAddress.Parse("10.0.1.2");
        var calls = 0;
        var hubOnWifi = true;
        using var link = new GameLink(
            localFor: remote => { calls++; return remote.Equals(IPAddress.Parse("198.51.100.20")) && hubOnWifi ? wifiLocal : wiredLocal; },
            factsFor: local => local.Equals(wifiLocal) ? new NicFacts(NetworkInterfaceType.Ethernet, "USB adapter", IsWlan: true) : new NicFacts(NetworkInterfaceType.Ethernet, "Realtek PCIe GbE"),
            resolve: _ => null, watch: false);
        var targets = new (string, string?)[] { ("matchmaker", "198.51.100.10"), ("relay hub", "198.51.100.20"), ("internet (players)", "192.0.2.1"), ("dns name", "mm.invalid") };
        Assert.Equal("wifi", link.Detect(targets, out var routes));
        Assert.Equal(new[] { "wired", "wifi", "wired", "unresolved" }, routes.Select(r => r.Kind));
        var before = calls;
        hubOnWifi = false;
        Assert.Equal("wifi", link.Detect(targets, out _));     // cached
        Assert.Equal(before, calls);
        link.Invalidate();                                      // what an adapter change does
        Assert.Equal("wired", link.Detect(targets, out _));
        // [2026-11-22] nothing resolvable for a moment: the last real answer is kept (see ConnTypeDetectionTests)
        Assert.Equal("wired", link.Detect(new (string, string?)[] { ("x", "mm.invalid") }, out _));
        using var fresh = new GameLink(localFor: _ => wiredLocal, factsFor: _ => new NicFacts(NetworkInterfaceType.Ethernet, "Realtek PCIe GbE"), resolve: _ => null, watch: false);
        Assert.Equal("unknown", fresh.Detect(new (string, string?)[] { ("x", "mm.invalid") }, out _));   // never had an answer
    }

    [Fact]
    public void LinuxSysfsFacts()
    {
        var root = Path.Combine(Path.GetTempPath(), "sysnet-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "eth0", "device"));
            Directory.CreateDirectory(Path.Combine(root, "wlan0", "device"));
            Directory.CreateDirectory(Path.Combine(root, "wlan0", "wireless"));
            Directory.CreateDirectory(Path.Combine(root, "tun0"));
            File.WriteAllText(Path.Combine(root, "tun0", "tun_flags"), "0x1001");
            Directory.CreateDirectory(Path.Combine(root, "usb0", "device"));
            Directory.CreateDirectory(Path.Combine(root, "drivers", "rndis_host"));
            Directory.CreateSymbolicLink(Path.Combine(root, "usb0", "device", "driver"), Path.Combine(root, "drivers", "rndis_host"));
            Directory.CreateDirectory(Path.Combine(root, "wlx1", "device"));
            File.WriteAllText(Path.Combine(root, "wlx1", "uevent"), "INTERFACE=wlx1\nDEVTYPE=wlan\n");
            Assert.Equal(new LinuxSysfs.Facts(false, false, false), LinuxSysfs.Read("eth0", root));
            Assert.True(LinuxSysfs.Read("wlan0", root).IsWlan);
            Assert.True(LinuxSysfs.Read("wlx1", root).IsWlan);
            Assert.True(LinuxSysfs.Read("tun0", root).IsVirtual);
            Assert.True(LinuxSysfs.Read("usb0", root).IsTether);
            Assert.True(LinuxSysfs.Read("../etc", root).IsVirtual);   // never walks out of the folder
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}

public sealed class LinkProbeClientTests
{
    [Fact]
    public async Task SaysHelloAndEchoesOnlyItsOwnPings()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var session = "00112233445566778899aabbccddeeff";
        var token = Convert.FromHexString(session);
        await using var client = new LinkProbeClient("127.0.0.1", port, session, TimeSpan.FromMilliseconds(200));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var hello = await server.ReceiveAsync(cts.Token);
        Assert.Equal(LinkProbeClient.PacketSize, hello.Buffer.Length);
        Assert.Equal(1, hello.Buffer[4]);
        Assert.Equal(token, hello.Buffer[5..21]);
        var from = hello.RemoteEndPoint;
        // a ping for another session is ignored; ours comes back as a pong with the same nonce
        await server.SendAsync(LinkProbeClient.Packet(2, new byte[16], 7), from);
        await server.SendAsync(LinkProbeClient.Packet(2, token, 0xCAFEBABE), from);
        while (true)
        {
            var r = await server.ReceiveAsync(cts.Token);
            if (r.Buffer[4] != 3) continue;
            Assert.Equal(token, r.Buffer[5..21]);
            Assert.Equal(0xCAFEBABEu, BinaryPrimitives.ReadUInt32BigEndian(r.Buffer.AsSpan(21)));
            break;
        }
        for (var i = 0; i < 100 && client.Echoed == 0; i++) await Task.Delay(10);   // the counter moves just after the send
        Assert.Equal(1, client.Echoed);
        Assert.False(LinkProbeClient.ValidSession("nothex"));
        Assert.Throws<ArgumentException>(() => new LinkProbeClient("127.0.0.1", port, "abcd"));
    }
}

public sealed class ConnFilterUnitTests
{
    [Fact]
    public void StoreKeepsOnlyKnownFilters()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cf-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var s = new ConnFilterStore(dir);
            Assert.Equal("anyone", s.Get(5));
            s.Set(5, "wired-only");
            s.Set(6, "WIRED-OR-UNKNOWN");
            s.Set(7, "<script>");
            var t = new ConnFilterStore(dir);
            Assert.Equal("wired-only", t.Get(5));
            Assert.Equal("wired-only", t.Get(6));   // [2026-11-22] old "wired-or-unknown" = Wired first
            Assert.Equal("anyone", t.Get(7));
            Assert.True(t.AnyStrict(new long[] { 7, 5 }));
            Assert.False(t.AnyStrict(new long[] { 7 }));
            t.Set(5, "anyone");
            Assert.Equal("anyone", new ConnFilterStore(dir).Get(5));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ParsesOnlyTheFilterFieldsOfAPresenceReply()
    {
        // [2026-11-20 quality] bug 5: an answer without filters is "off", not "no answer"
        Assert.False(PlayerListClient.ParseConn(JsonNode.Parse("{\"ok\":true}")!.AsObject())!.Enabled);
        Assert.False(PlayerListClient.ParseConn(JsonNode.Parse("{\"ok\":true,\"connFilter\":{\"enabled\":false}}")!.AsObject())!.Enabled);
        Assert.Null(PlayerListClient.ParseConn(null));
        var r = PlayerListClient.ParseConn(JsonNode.Parse("""
            {"ok":true,"connFilter":{"enabled":true,"widenAfterSeconds":45},
             "probe":{"port":28091,"session":"00112233445566778899aabbccddeeff","intervalMs":200,"host":"10.9.9.9"},
             "connection":{"reported":"wired","effective":"unknown","pref":"wired-only","probe":"wireless-like","jitterMs":9.5,"spikeMs":41,"lossPercent":0.5,"samples":120,"ip":"10.1.1.1"}}
            """)!.AsObject())!;
        Assert.Equal(28091, r.ProbePort);
        Assert.Equal("00112233445566778899aabbccddeeff", r.ProbeSession);
        Assert.Equal("unknown", r.Effective);
        Assert.Equal("wireless-like", r.Probe);
        Assert.Equal("wired-only", r.Pref);
        Assert.Equal(45, r.WidenAfterSeconds);
        var junk = PlayerListClient.ParseConn(JsonNode.Parse("""{"connFilter":{"enabled":true},"probe":{"port":99999,"session":"zz"},"connection":{"effective":"<b>"}}""")!.AsObject())!;
        Assert.Equal(0, junk.ProbePort);
        Assert.Null(junk.ProbeSession);
        Assert.Equal("unknown", junk.Effective);
    }
}

public sealed class ConnQualityUnitTests
{
    [Fact]
    public void StoreReadsOldStringsAndKeepsMinBarsAndNoWiden()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cq-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "connection-filter.json"), "{\"5\":\"wired-only\",\"6\":{\"filter\":\"anyone\",\"minBars\":4,\"noWiden\":true},\"7\":{\"minBars\":2}}");
            var s = new ConnFilterStore(dir);
            Assert.Equal(new ConnPrefs("wired-only", 0, false), s.Prefs(5));
            Assert.Equal(new ConnPrefs("anyone", 4, true), s.Prefs(6));
            Assert.Equal(ConnPrefs.Default, s.Prefs(7));                    // 2 is not a choice: back to any
            Assert.True(s.AnyStrict(new long[] { 6 }));
            s.Set(5, new ConnPrefs("wired-only", 5, false));
            s.Set(6, "wired-or-unknown");                                    // the old setter keeps bars / never widen
            var t = new ConnFilterStore(dir);
            Assert.Equal(new ConnPrefs("wired-only", 5, false), t.Prefs(5));
            Assert.Equal(new ConnPrefs("wired-only", 4, true), t.Prefs(6));
            t.Set(6, ConnPrefs.Default);
            Assert.Equal(ConnPrefs.Default, new ConnFilterStore(dir).Prefs(6));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ParsesBarsWideningAndSearch()
    {
        var r = PlayerListClient.ParseConn(JsonNode.Parse("""
            {"ok":true,"connFilter":{"enabled":true,"widenAfterSeconds":0,"widenSteps":[60,120],"allowNeverWiden":true,"bars":true},
             "probe":{"port":28091,"session":"00112233445566778899aabbccddeeff","intervalMs":200},
             "connection":{"reported":"wired","effective":"wired","pref":"wired-only","probe":"stable","jitterMs":1,"spikeMs":2,"lossPercent":0,"samples":150,"rttMs":37.5,"bars":9,"minBars":4,"noWiden":true},
             "search":{"waitedSeconds":71.2,"level":1,"steps":2,"nextStepSeconds":120}}
            """)!.AsObject())!;
        Assert.Equal(5, r.Bars);                      // clamped
        Assert.Equal(37.5, r.RttMs);
        Assert.Equal(4, r.MinBars);
        Assert.True(r.NoWiden && r.BarsFilter && r.AllowNeverWiden);
        Assert.Equal(new[] { 60.0, 120.0 }, r.WidenSteps);
        Assert.Equal(new ConnSearch(71.2, 1, 2, 120), r.Search);
    }

    [Fact]
    public void PlayerRowsCarryOnlyClampedBars()
    {
        var row = PlayerListClient.Clean(JsonNode.Parse("""{"name":"A","state":"idle","connection":"wired","quality":"stable","bars":4,"rttMs":20,"jitterMs":1}""")!.AsObject());
        Assert.Equal(4, row.Bars);
        Assert.Equal(5, PlayerListClient.Clean(JsonNode.Parse("""{"name":"B","state":"idle","bars":77}""")!.AsObject()).Bars);
        var json = System.Text.Json.JsonSerializer.Serialize(row);
        // [2026-11-22 ping] the last probe round trip is shown in the bars tooltip ("20 ms to server"); jitter stays private
        Assert.Equal(20, row.RttMs);
        Assert.DoesNotContain("jitter", json, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class ConnFilterWebTests
{
    private const string Reply = """
        {"ok":true,"connFilter":{"enabled":true,"widenAfterSeconds":0,"requireVerifiedWired":true},
         "probe":{"port":28091,"session":"aabbccddeeff00112233445566778899","intervalMs":200},
         "connection":{"reported":"wired","effective":"wired","pref":"wired-only","probe":"stable","jitterMs":0.8,"spikeMs":3,"lossPercent":0,"samples":150}}
        """;

    [Fact]
    public async Task OwnerOnly_SentWithPresence_SessionEchoed_StatusShown()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        c.Rt.Parity.AnswerProbes = false;
        mm.PresenceReply = Reply;
        var card = FakeCard.Make(61);
        await ParityWebTests.CardIn(c, card);
        // operator (no card session) can't read or change it
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.Http.GetAsync("api/card/connfilter")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/connfilter", new { filter = "wired-only" })).StatusCode);
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId })).IsSuccessStatusCode);
        var g = await c.Get("api/card/connfilter");
        Assert.Equal("anyone", g["filter"]!.GetValue<string>());
        Assert.Equal("wired", g["thisPc"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/card/connfilter", new { filter = "nobody" })).StatusCode);
        using (var raw = new HttpClient { BaseAddress = c.Http.BaseAddress })
            Assert.Equal(HttpStatusCode.Forbidden, (await raw.PostAsync("api/card/connfilter", new StringContent("{\"filter\":\"wired-only\"}", Encoding.UTF8, "application/json"))).StatusCode);
        await c.Post("api/card/connfilter", new { filter = "wired-only" });
        await ParityWebTests.Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence" && x.Body.Contains("\"connFilter\":\"wired-only\"")));
        // the next report carries the session the matchmaker issued
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        Assert.Contains(mm.Snapshot(), x => x.Path == "/tag/presence" && x.Body.Contains("\"probeSession\":\"aabbccddeeff00112233445566778899\""));
        var after = await c.Get("api/card/connfilter");
        Assert.Equal("wired-only", after["filter"]!.GetValue<string>());
        Assert.Equal("stable", after["server"]!["probe"]!.GetValue<string>());
        Assert.Equal("wired", after["server"]!["effective"]!.GetValue<string>());
        var text = after.ToJsonString();
        foreach (var bad in new[] { "127.0.0.1", card.AccessCode, "aabbccddeeff", "pilot" }) Assert.DoesNotContain(bad, text, StringComparison.OrdinalIgnoreCase);
        // presence bodies never carry adapter names, MACs or addresses
        foreach (var call in mm.Snapshot().Where(x => x.Path == "/tag/presence"))
            Assert.Equal(new[] { "badgeId", "classId", "clientVersion", "connection", "connFilter", "favMsId", "gameVersion", "grade", "hidden", "matchesDone", "minBars", "name", "netcodeProfile", "noWiden", "pilotId", "portMap", "probeSession", "profile", "quality", "region", "regionFilter", "shareProfile", "strictWired" },
                JsonNode.Parse(call.Body)!.AsObject().Select(kv => kv.Key).Where(k => !k.StartsWith("hook") && !k.StartsWith("netProto") && k is not "cardDllKey" and not "lmDllKey" and not "exeKey" and not "exeOk" and not "netActive").Order());
    }

    [Fact]
    public async Task PlayerListOff_ButFilterSet_SendsHiddenPresence()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        c.Rt.Parity.AnswerProbes = false;
        await c.Post("api/op/parity", new { playerList = false });
        var card = FakeCard.Make(62);
        await ParityWebTests.CardIn(c, card);
        await Task.Delay(200);
        Assert.DoesNotContain(mm.Snapshot(), x => x.Path == "/tag/presence");   // filter "anyone": nothing sent, as before
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId })).IsSuccessStatusCode);
        await c.Post("api/card/connfilter", new { filter = "wired-or-unknown" });
        await ParityWebTests.Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence"));
        var body = JsonNode.Parse(mm.Snapshot().First(x => x.Path == "/tag/presence").Body)!;
        Assert.True(body["hidden"]!.GetValue<bool>());                             // never listed
        Assert.Equal("wired-only", body["connFilter"]!.GetValue<string>());   // an old value is sent as Wired first
        Assert.Equal(0u, body["favMsId"]!.GetValue<uint>());
    }

    [Fact]
    public async Task OlderMatchmaker_NoFilterReply_NoSession()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        var card = FakeCard.Make(63);
        await ParityWebTests.CardIn(c, card);
        await ParityWebTests.Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence"));
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        Assert.All(mm.Snapshot().Where(x => x.Path == "/tag/presence"), x => Assert.Contains("\"probeSession\":null", x.Body));
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId })).IsSuccessStatusCode);
        var g = await c.Get("api/card/connfilter");
        Assert.Null(g["server"]);
        Assert.Equal("off", g["serverState"]!.GetValue<string>());   // answered, no filters (bug 5)
        Assert.Equal(0, c.Rt.Parity.ProbeAnswerers);
    }

    private const string QReply = """
        {"ok":true,"connFilter":{"enabled":true,"widenAfterSeconds":0,"requireVerifiedWired":true,"widenSteps":[60,120],"allowNeverWiden":true,"bars":true},
         "probe":{"port":28091,"session":"aabbccddeeff00112233445566778899","intervalMs":200},
         "connection":{"reported":"wired","effective":"wired","pref":"anyone","probe":"stable","jitterMs":0.8,"spikeMs":3,"lossPercent":0,"samples":150,"rttMs":22,"bars":5,"minBars":4,"noWiden":false},
         "search":{"waitedSeconds":65,"level":1,"steps":2,"nextStepSeconds":120}}
        """;

    [Fact]
    public async Task MinBarsAndNeverWiden_SavedSentAndShown()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        c.Rt.Parity.AnswerProbes = false;
        mm.PresenceReply = QReply;
        var card = FakeCard.Make(64);
        await ParityWebTests.CardIn(c, card);
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId })).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/card/connfilter", new { minBars = 2 })).StatusCode);
        await c.Post("api/card/connfilter", new { minBars = 4, noWiden = true });
        await ParityWebTests.Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence" && x.Body.Contains("\"minBars\":4") && x.Body.Contains("\"noWiden\":true")));
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        var g = await c.Get("api/card/connfilter");
        Assert.Equal(4, g["minBars"]!.GetValue<int>());
        Assert.True(g["noWiden"]!.GetValue<bool>());
        Assert.Equal("on", g["serverState"]!.GetValue<string>());
        Assert.Equal(5, g["server"]!["bars"]!.GetValue<int>());
        Assert.Equal(1, g["server"]!["search"]!["level"]!.GetValue<int>());
        // the cards-in rows show the measured bars
        var players = await c.Get("api/players");
        Assert.Equal(5, players["here"]![0]!["bars"]!.GetValue<int>());
    }
}
