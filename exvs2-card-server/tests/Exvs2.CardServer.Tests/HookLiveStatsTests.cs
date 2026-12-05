using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-21 live ping] Hook live-stats file and seat-key merge for the Current room page.</summary>
public class HookLiveStatsTests
{
    private const uint Room = 42;
    private static readonly string CabA = "TESTCAB0001", CabB = "TESTCAB0002", CabC = "TESTCAB0003";

    private static string FileFor(DateTimeOffset now, int phase, string? self, params (string S, int Rtt, int Max)[] peers)
    {
        var ts = now.ToUnixTimeMilliseconds();
        var list = string.Join(",", peers.Select(p => $"{{\"s\":\"{p.S}\",\"rtt\":{p.Rtt},\"max\":{p.Max},\"loss\":0}}"));
        var ser = self is null ? "" : $",\"serial\":\"{self}\"";
        return $"{{\"v\":1,\"ts\":{ts},\"pid\":1,\"phase\":{phase},\"delay\":8,\"stalls\":3,\"maxRtt\":320{ser},\"peers\":[{list}]}}";
    }

    [Fact]
    public void Parse_rejects_stale_or_bad_json_and_keeps_fresh_peers()
    {
        var now = DateTimeOffset.UtcNow;
        var fresh = HookLiveStats.Parse(FileFor(now, 4, CabA, (CabB, 42, 80), (CabC, 320, 335)), now);
        Assert.NotNull(fresh);
        Assert.Equal(4, fresh!.Phase);
        Assert.Equal(8, fresh.Delay);
        Assert.Equal(320, fresh.MaxRtt);
        Assert.Equal(CabA, fresh.Serial);
        Assert.Equal(2, fresh.Peers.Count);
        Assert.Equal(320, fresh.Peers.Single(p => p.Serial == CabC).Rtt);

        Assert.Null(HookLiveStats.Parse(FileFor(now.AddSeconds(-8), 4, CabA, (CabB, 1, 1)), now));
        Assert.Null(HookLiveStats.Parse("{not json", now));
        Assert.Null(HookLiveStats.Parse("{\"v\":2,\"ts\":1}", now));
        Assert.Null(HookLiveStats.Parse(FileFor(now, 4, "bad\"x", ("no", 1, 1)), now)?.Serial);
    }

    [Fact]
    public void Parse_reads_hook_125_rows_and_skips_hash_only_peers()
    {
        var now = DateTimeOffset.UtcNow;
        var ts = now.ToUnixTimeMilliseconds();
        var json = $"{{\"v\":1,\"ts\":{ts},\"pid\":9,\"phase\":3,\"delay\":6,\"stalls\":0,\"maxRtt\":190,\"serial\":\"{CabA}\",\"peers\":[" +
                   $"{{\"s\":\"{CabB}\",\"h\":\"a1b2c3d4\",\"rtt\":151,\"max\":170,\"loss\":1.5,\"src\":\"pkt\",\"n\":900,\"game\":155,\"gmax\":190}}," +
                   "{\"h\":\"0badf00d\",\"rtt\":30,\"max\":33,\"src\":\"pkt\"}," +
                   $"{{\"s\":\"{CabC}\",\"h\":\"11112222\",\"rtt\":155,\"max\":190,\"src\":\"game\",\"n\":120}}]}}";
        var snap = HookLiveStats.Parse(json, now);
        Assert.NotNull(snap);
        Assert.Equal(2, snap!.Peers.Count); // the hash-only row is not a seat
        var b = snap.Peers.Single(p => p.Serial == CabB);
        Assert.Equal((151, 170, "pkt", 900, 155, 190), (b.Rtt, b.Max, b.Src, b.Samples, b.GameRtt, b.GameMax));
        Assert.Equal(1.5f, b.Loss);
        var c = snap.Peers.Single(p => p.Serial == CabC);
        Assert.Equal("game", c.Src);
        Assert.Null(c.Loss);
        Assert.Null(c.GameRtt);

        // unknown src / out-of-range values are dropped, the row stays
        var odd = json.Replace("\"src\":\"pkt\",\"n\":900", "\"src\":\"10.0.0.2\",\"n\":-4").Replace("\"loss\":1.5", "\"loss\":250");
        var ob = HookLiveStats.Parse(odd, now)!.Peers.Single(p => p.Serial == CabB);
        Assert.Null(ob.Src);
        Assert.Null(ob.Samples);
        Assert.Null(ob.Loss);
        Assert.Equal(151, ob.Rtt);
    }

    [Fact]
    public void Collect_maps_peers_to_seat_keys_keeps_worst_and_self_unknown()
    {
        var now = DateTimeOffset.UtcNow;
        var root = Path.Combine(Path.GetTempPath(), "exvs2-hooklive-" + Guid.NewGuid().ToString("n")[..8]);
        var a = Path.Combine(root, "cab-a");
        var b = Path.Combine(root, "cab-b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        try
        {
            File.WriteAllText(Path.Combine(a, HookLiveStats.FileName), FileFor(now, 4, CabA, (CabB, 40, 50), (CabC, 300, 320)));
            File.WriteAllText(Path.Combine(b, HookLiveStats.FileName), FileFor(now, 4, CabB, (CabA, 45, 55), (CabC, 310, 335)));
            File.WriteAllText(Path.Combine(a, GameFolderService.ConfigIni), "[config]\nserial=" + CabA + "\n");
            var got = HookLiveStats.Collect(Room, new[] { (a, (string?)null), (b, (string?)null) }, now);
            Assert.Equal(45, got[SeatKeys.Serial(Room, CabA)].Ms);
            Assert.Equal(40, got[SeatKeys.Serial(Room, CabB)].Ms);
            Assert.Equal(310, got[SeatKeys.Serial(Room, CabC)].Ms); // worse of 300 and 310
            Assert.Equal(LivePingSource.Game, got[SeatKeys.Serial(Room, CabC)].Source);
            Assert.Equal(335, got[SeatKeys.Serial(Room, CabC)].MaxMs);
            // [2026-11-22] a lone self that no one else measures is unknown (no entry), not 0 ms
            var onlyA = Path.Combine(root, "cab-only");
            Directory.CreateDirectory(onlyA);
            File.WriteAllText(Path.Combine(onlyA, HookLiveStats.FileName), FileFor(now, 4, "ONLYCAB01"));
            var self = HookLiveStats.Collect(Room, new[] { (onlyA, (string?)null) }, now);
            Assert.False(self.ContainsKey(SeatKeys.Serial(Room, "ONLYCAB01")));
            Assert.Empty(self);
            // phase 0 (searching) is ignored
            File.WriteAllText(Path.Combine(onlyA, HookLiveStats.FileName), FileFor(now, 0, "ONLYCAB01", (CabC, 1, 1)));
            Assert.Empty(HookLiveStats.Collect(Room, new[] { (onlyA, (string?)null) }, now));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Prefer_game_over_server_and_worse_keeps_higher()
    {
        var game = new LivePing(42, 80, LivePingSource.Game);
        var server = new LivePing(12, null, LivePingSource.Server);
        Assert.Equal(42, LivePing.Prefer(game, server).Ms);
        Assert.Equal(LivePingSource.Game, LivePing.Prefer(game, server).Source);
        Assert.Equal(12, LivePing.Prefer(LivePing.Unknown, server).Ms);
        Assert.Equal(LivePingSource.Server, LivePing.Prefer(LivePing.Unknown, server).Source);
        Assert.Null(LivePing.Prefer(LivePing.Unknown, LivePing.Unknown).Ms);
        Assert.Equal(320, LivePing.Worse(new LivePing(300, 310, LivePingSource.Game), new LivePing(320, 335, LivePingSource.Game)).Ms);
        Assert.Null(LivePing.ClampMs(-1));
        Assert.Null(LivePing.ClampMs(5001));
        Assert.Equal(0, LivePing.ClampMs(0));
    }

    // [2026-11-22 netcode panel] hook 1.3.0-dev2: per-peer jit / input loss and the "net" block
    private static string File13(DateTimeOffset now, string self, int phase = 4) =>
        $"{{\"v\":1,\"ts\":{now.ToUnixTimeMilliseconds()},\"pid\":1,\"phase\":{phase},\"delay\":9,\"stalls\":2,\"maxRtt\":170,\"serial\":\"{self}\",\"peers\":[" +
        $"{{\"s\":\"{CabB}\",\"h\":\"a1b2c3d4\",\"rtt\":151,\"max\":170,\"loss\":1.5,\"src\":\"pkt\",\"n\":900,\"jit\":19,\"il\":0.8,\"rsc\":41,\"cp\":120,\"grs\":3,\"grms\":212}}," +
        $"{{\"s\":\"{CabC}\",\"rtt\":155,\"max\":190,\"src\":\"game\",\"game\":155,\"gmax\":190,\"rsc\":0,\"cp\":0,\"grs\":0}}]," +
        "\"net\":{\"nv\":1,\"pacer\":1,\"ts\":1,\"sd\":1,\"asd\":9,\"ir\":2,\"start\":9,\"fps\":59.94,\"ft\":16.68,\"ftMax\":21.30,\"sf\":12,\"se\":3,\"spm\":6.0,\"buf\":2}}";

    [Fact]
    public void Parse_reads_hook_13_net_block_and_peer_fields()
    {
        var now = DateTimeOffset.UtcNow;
        var snap = HookLiveStats.Parse(File13(now, CabA), now)!;
        var n = snap.Net!;
        Assert.True(n.Pacer && n.TimeSync && n.SmartDelay);
        Assert.Equal((9, 2, 9), (n.Asd!.Value, n.Redundancy, n.Start!.Value));
        Assert.Equal(59.94f, n.Fps!.Value, 2);
        Assert.Equal(21.3f, n.FrameMaxMs!.Value, 2);
        Assert.Equal((12L, 3L, 2), (n.StallFrames!.Value, n.StallEvents!.Value, n.Buffered!.Value));
        var b = snap.Peers.Single(p => p.Serial == CabB);
        Assert.Equal((19, 41L, 120L, 3L, 212), (b.Jitter!.Value, b.Rescued!.Value, b.Copies!.Value, b.GameResends!.Value, b.GameResendMs!.Value));
        Assert.Equal(0.8f, b.InputLoss!.Value, 3);
        var c = snap.Peers.Single(p => p.Serial == CabC);
        Assert.Null(c.Jitter); Assert.Null(c.InputLoss); Assert.Null(c.GameResendMs);

        // asd: 0 = off -> null, -1 = on without a plan -> 0; unknown nv ignored; junk numbers dropped
        Assert.Null(HookLiveStats.Parse(File13(now, CabA).Replace("\"asd\":9", "\"asd\":0"), now)!.Net!.Asd);
        Assert.Equal(0, HookLiveStats.Parse(File13(now, CabA).Replace("\"asd\":9", "\"asd\":-1"), now)!.Net!.Asd);
        Assert.Null(HookLiveStats.Parse(File13(now, CabA).Replace("\"nv\":1", "\"nv\":2"), now)!.Net);
        var junk = HookLiveStats.Parse(File13(now, CabA).Replace("\"fps\":59.94", "\"fps\":-3").Replace("\"sf\":12", "\"sf\":\"x\"").Replace("\"buf\":2", "\"buf\":9999").Replace("\"jit\":19", "\"jit\":-4"), now)!;
        Assert.Null(junk.Net!.Fps); Assert.Null(junk.Net.StallFrames); Assert.Null(junk.Net.Buffered);
        Assert.Null(junk.Peers.Single(p => p.Serial == CabB).Jitter);
        // a 1.2.5 file has no net block and still parses
        Assert.Null(HookLiveStats.Parse(FileFor(now, 4, CabA, (CabB, 1, 2)), now)!.Net);
    }

    [Fact]
    public void CollectNet_gives_local_seats_their_own_numbers_and_peers_the_worst_measured()
    {
        var root = Path.Combine(Path.GetTempPath(), "hooknet-" + Guid.NewGuid().ToString("N"));
        try
        {
            var now = DateTimeOffset.UtcNow;
            var a = Path.Combine(root, "a"); var b = Path.Combine(root, "b");
            Directory.CreateDirectory(a); Directory.CreateDirectory(b);
            File.WriteAllText(Path.Combine(a, HookLiveStats.FileName), File13(now, CabA));
            // cab B is local too and also sees C (worse jitter, higher loss)
            var ts = now.ToUnixTimeMilliseconds();
            File.WriteAllText(Path.Combine(b, HookLiveStats.FileName),
                $"{{\"v\":1,\"ts\":{ts},\"pid\":2,\"phase\":4,\"delay\":8,\"stalls\":0,\"maxRtt\":160,\"serial\":\"{CabB}\",\"peers\":[" +
                $"{{\"s\":\"{CabC}\",\"rtt\":160,\"max\":200,\"loss\":2.5,\"src\":\"pkt\",\"n\":800,\"il\":2.1,\"rsc\":5,\"cp\":9,\"grs\":1,\"grms\":230}}]}}");
            var got = HookLiveStats.CollectNet(Room, new[] { (a, (string?)null), (b, (string?)null) }, now);
            var sa = got[SeatKeys.Serial(Room, CabA)];
            Assert.True(sa.Local); Assert.Equal(9, sa.Delay); Assert.Equal(2, sa.Stalls180); Assert.True(sa.Net!.Pacer); Assert.Null(sa.Rtt);
            var sb = got[SeatKeys.Serial(Room, CabB)];
            Assert.True(sb.Local); Assert.Equal(8, sb.Delay); Assert.Null(sb.Net); // 1.2.x-style file: no net block
            Assert.Equal((151, 19), (sb.Rtt!.Value, sb.Jitter!.Value));
            var sc = got[SeatKeys.Serial(Room, CabC)];
            Assert.False(sc.Local);
            Assert.Equal((160, 200, 40, 2), (sc.Rtt!.Value, sc.MaxRtt!.Value, sc.Jitter!.Value, sc.Reporters)); // jit from max-rtt on the pkt row
            Assert.Equal(2.5f, sc.Loss!.Value, 2); Assert.Equal(2.1f, sc.InputLoss!.Value, 2); Assert.Equal(230, sc.GameResendMs);
            // not in battle: nothing
            File.WriteAllText(Path.Combine(a, HookLiveStats.FileName), File13(now, CabA, phase: 6));
            File.Delete(Path.Combine(b, HookLiveStats.FileName));
            Assert.Empty(HookLiveStats.CollectNet(Room, new[] { (a, (string?)null), (b, (string?)null) }, now));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
    // [2026-11-22 cross-server 2v2] hook 1.3.0-dev3 writes roster entry 0 as "serial" - another player in a 2v2 - and
    // config.ini holds only the short serial. Real layout of the test: cab1 server, cab2 Amuro (the only cab with
    // LivePingOrdinal=1), cab3 Sayla, cab4 Kamille; every hook claimed a neighbour's seat.
    [Fact]
    public void Cross_server_2v2_seats_use_config_serial_not_hook_roster_entry_0()
    {
        const string Pre = "10000001";
        string S1 = Pre + "AbCd", S2 = Pre + "WxYz", S3 = Pre + "p8SH", S4 = Pre + "p8SI";
        var root = Path.Combine(Path.GetTempPath(), "hook2v2-" + Guid.NewGuid().ToString("N"));
        try
        {
            var now = DateTimeOffset.UtcNow;
            var ts = now.ToUnixTimeMilliseconds();
            string Net(int pacer, double fps) => $"\"net\":{{\"nv\":1,\"pacer\":{pacer},\"ts\":0,\"sd\":0,\"asd\":0,\"ir\":0,\"start\":7,\"fps\":{fps.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"sf\":118,\"se\":91,\"spm\":79.7}}";
            string Cab(string dir, string shortSerial, string hookSerial, int delay, int pacer, string peers)
            {
                var d = Path.Combine(root, dir); Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, GameFolderService.ConfigIni), "[config]\nserial =" + shortSerial + "\n");
                File.WriteAllText(Path.Combine(d, HookLiveStats.FileName),
                    $"{{\"v\":1,\"ts\":{ts},\"pid\":1,\"phase\":4,\"delay\":{delay},\"stalls\":0,\"maxRtt\":-1,\"serial\":\"{hookSerial}\",\"peers\":[{peers}],{Net(pacer, 60.5)}}}");
                return d;
            }
            var c1 = Cab("cab1", "AbCd", S2, 8, 1, "");
            // cab 2 (LivePingOrdinal=1) lists itself under the wrong name too, plus a hash-only peer
            var c2 = Cab("cab2", "WxYz", S1, 9, 1,
                $"{{\"s\":\"{S4}\",\"rtt\":183,\"max\":183,\"src\":\"pkt\",\"n\":481,\"il\":2.61}},{{\"s\":\"{S3}\",\"rtt\":167,\"max\":183,\"src\":\"pkt\",\"n\":27021,\"loss\":2.3,\"il\":2.77}},{{\"h\":\"0e8545d5\",\"rtt\":166,\"max\":167,\"src\":\"pkt\",\"n\":39585}}");
            var c3 = Cab("cab3", "p8SH", S4, 7, 0, "");
            var c4 = Cab("cab4", "p8SI", S3, 6, 0, "");
            var cabs = new[] { (c1, (string?)null), (c2, (string?)null), (c3, (string?)null), (c4, (string?)null) };

            var net = HookLiveStats.CollectNet(Room, cabs, now);
            Assert.Equal(4, net.Count);
            var n1 = net[SeatKeys.Serial(Room, S1)]; var n2 = net[SeatKeys.Serial(Room, S2)];
            var n3 = net[SeatKeys.Serial(Room, S3)]; var n4 = net[SeatKeys.Serial(Room, S4)];
            Assert.All(new[] { n1, n2, n3, n4 }, x => Assert.True(x.Local));
            // each seat gets its own cab's delay and Pacer switch
            Assert.Equal((8, true), (n1.Delay!.Value, n1.Net!.Pacer));
            Assert.Equal((9, true), (n2.Delay!.Value, n2.Net!.Pacer));
            Assert.Equal((7, false), (n3.Delay!.Value, n3.Net!.Pacer));
            Assert.Equal((6, false), (n4.Delay!.Value, n4.Net!.Pacer));
            // only cab 2 measures, so only its peers have a ping; cab 1 and cab 2 themselves are unknown
            Assert.Equal(183, n4.Rtt); Assert.Equal(167, n3.Rtt);
            Assert.Null(n1.Rtt); Assert.Null(n2.Rtt);

            var ping = HookLiveStats.Collect(Room, cabs, now);
            Assert.Equal(2, ping.Count);
            Assert.Equal(183, ping[SeatKeys.Serial(Room, S4)].Ms);
            Assert.Equal(167, ping[SeatKeys.Serial(Room, S3)].Ms);
            Assert.DoesNotContain(ping.Values, p => p.Ms == 0);
            // post-match lookups (delay overlay) resolve the full serial from the folder, even from a stale hook file
            Assert.Equal(S1, HookLiveStats.FolderFullSerial(c1));
            Assert.Equal(S4, HookLiveStats.FolderFullSerial(c4));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void OwnSerial_prefers_config_and_borrows_the_hook_prefix()
    {
        Assert.Equal("10000001AbCd", HookLiveStats.OwnSerial("10000001WxYz", "AbCd"));   // dev3: hook names a neighbour
        Assert.Equal("10000001AbCd", HookLiveStats.OwnSerial("10000001AbCd", "AbCd"));
        Assert.Equal("10000001AbCd", HookLiveStats.OwnSerial("10000001WxYz", "10000001AbCd"));
        Assert.Equal("10000001WxYz", HookLiveStats.OwnSerial("10000001WxYz", null));        // no config: the hook's
        Assert.Equal("AbCd", HookLiveStats.OwnSerial(null, "AbCd"));
        Assert.Null(HookLiveStats.OwnSerial(null, null));
        Assert.Equal("10000001WxYz", HookLiveStats.OwnSerial("10000001WxYz", "bad\"x"));
    }

    [Fact]
    public void A_peer_row_naming_the_cab_itself_is_ignored()
    {
        var root = Path.Combine(Path.GetTempPath(), "hookself-" + Guid.NewGuid().ToString("N"));
        try
        {
            var now = DateTimeOffset.UtcNow;
            var a = Path.Combine(root, "a"); Directory.CreateDirectory(a);
            File.WriteAllText(Path.Combine(a, GameFolderService.ConfigIni), "[config]\nserial=" + CabA + "\n");
            File.WriteAllText(Path.Combine(a, HookLiveStats.FileName), FileFor(now, 4, CabB, (CabA, 12, 12), (CabC, 90, 95)));
            var got = HookLiveStats.Collect(Room, new[] { (a, (string?)null) }, now);
            Assert.False(got.ContainsKey(SeatKeys.Serial(Room, CabA)));
            Assert.Equal(90, got[SeatKeys.Serial(Room, CabC)].Ms);
            Assert.False(HookLiveStats.CollectNet(Room, new[] { (a, (string?)null) }, now)[SeatKeys.Serial(Room, CabA)].Rtt.HasValue);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
