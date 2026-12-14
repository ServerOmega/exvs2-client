using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-13 lag waits] The post-match flags and the room card count only the real (unrescued) waits a cab's hook reported, and show a
/// different input delay per cab as information instead of a warning.
/// </summary>
public class LagWaitTests
{
    static MatchNet.PlayerNet Net(uint delay, uint stalls, uint stallFrames, int? min = null, int? max = null) =>
        new(delay, 4, "adaptive", stalls, stallFrames, min, max);

    static MatchNet.Player P(string key, string name, MatchNet.PlayerNet? net) =>
        new(key, "yours", false, true, false, name, false, 1001, null, null, 5, "wired", net, null, null, null, Pk: "pk-" + key);

    static MatchNet.Summary Sum(params MatchNet.Player[] players) =>
        new(true, null, 1_800_000_000UL, true, "free", players.Length, players, new List<MatchNet.Link>(), new List<string> { "Ping spike: A \u2192 B peaked at 200 ms (average 90 ms)." });

    static Dictionary<string, MatchNet.HookDelayOverlay> Ov(params (string Key, int? Resc, int? Unresc, int? Min, int? Max)[] o) =>
        o.ToDictionary(x => "pk-" + x.Key, x => new MatchNet.HookDelayOverlay(x.Min, x.Max, null, "Adaptive", "adaptive", x.Max, x.Resc, x.Unresc));

    [Fact]
    public void Rescued_waits_do_not_count_and_real_waits_flag_the_cab()
    {
        // the game's own counters are high for everyone (they also count the waits the hook rescued); only the hook's unrescued number counts
        var s = Sum(P("a", "ALPHA", Net(5, 236, 405)), P("b", "BRAVO", Net(7, 224, 339)), P("c", "CHARLIE", Net(6, 80, 70)));
        var o = MatchNet.WithHookDelay(s, Ov(("a", 204, 3, 4, 5), ("b", 100, 80, 6, 7)));
        Assert.DoesNotContain(o.Flags, f => f.Contains("ALPHA"));                           // 405 game frames, but only 3 real waits
        var bravo = Assert.Single(o.Flags, f => f.StartsWith("Waits: BRAVO", StringComparison.Ordinal));
        Assert.Contains("80 times", bravo);
        Assert.Contains("100 more were rescued in time and are not counted", bravo);
        Assert.Contains(o.Flags, f => f.StartsWith("Stalls: CHARLIE's game paused 80 times", StringComparison.Ordinal));   // no hook numbers: the game's counters still apply
        Assert.Contains(o.Flags, f => f.StartsWith("Ping spike", StringComparison.Ordinal));                                // other flags stay
        Assert.DoesNotContain(o.Flags, f => f.Contains("Stalls: ALPHA") || f.Contains("Stalls: BRAVO"));
    }

    [Fact]
    public void Flag_threshold_is_ten_real_waits()
    {
        Assert.False(MatchNet.StallsBad(null));
        Assert.False(MatchNet.StallsBad(Net(5, 300, 900) with { WaitsUnrescued = 9, WaitsRescued = 291 }));
        Assert.True(MatchNet.StallsBad(Net(5, 12, 12) with { WaitsUnrescued = 10, WaitsRescued = 2 }));
        Assert.True(MatchNet.StallsBad(Net(5, 60, 60)));       // no hook number: the old game-counter rule
        Assert.False(MatchNet.StallsBad(Net(5, 59, 59)));
        var s = MatchNet.WithHookDelay(Sum(P("a", "ALPHA", Net(5, 1, 1))), Ov(("a", 0, 9, 5, 5)));
        Assert.DoesNotContain(s.Flags, f => f.StartsWith("Waits:", StringComparison.Ordinal));
        s = MatchNet.WithHookDelay(Sum(P("a", "ALPHA", Net(5, 1, 1))), Ov(("a", 0, 10, 5, 5)));
        Assert.Contains(s.Flags, f => f.StartsWith("Waits: ALPHA", StringComparison.Ordinal));
        Assert.DoesNotContain(s.Flags.Single(f => f.StartsWith("Waits:", StringComparison.Ordinal)), "rescued");   // no "0 more were rescued" noise
    }

    [Fact]
    public void Different_input_delays_are_information_not_a_flag()
    {
        var s = Sum(P("a", "ALPHA", Net(5, 0, 0)), P("b", "BRAVO", Net(7, 0, 0)));
        var o = MatchNet.WithHookDelay(s, Ov(("a", 0, 0, 4, 5), ("b", 0, 0, 7, 7)));
        Assert.DoesNotContain(o.Flags, f => f.Contains("delay", StringComparison.OrdinalIgnoreCase));
        var note = Assert.Single(o.Info!);
        Assert.Contains("ALPHA 4\u20135f", note);              // the sampled range, not just the number saved at the end
        Assert.Contains("BRAVO 7f", note);
        Assert.Contains("normal", note);
        // the same delay on every cab: nothing to say
        var same = MatchNet.WithHookDelay(Sum(P("a", "ALPHA", Net(6, 0, 0)), P("b", "BRAVO", Net(6, 0, 0))), Ov(("a", 0, 0, 6, 6), ("b", 0, 0, 6, 6)));
        Assert.Empty(same.Info!);
        Assert.Empty(MatchNet.DelayInfo(new[] { P("a", "ALPHA", Net(6, 0, 0)), P("b", "BRAVO", Net(6, 0, 0)) }));
        Assert.Single(MatchNet.DelayInfo(new[] { P("a", "ALPHA", Net(5, 0, 0)), P("b", "BRAVO", Net(7, 0, 0)) }));
    }

    [Fact]
    public void Summary_json_carries_the_info_and_the_wait_counts()
    {
        var o = MatchNet.WithHookDelay(Sum(P("a", "ALPHA", Net(5, 236, 405)), P("b", "BRAVO", Net(7, 1, 1))), Ov(("a", 204, 3, 4, 5), ("b", 0, 0, 7, 7)));
        var json = JsonSerializer.SerializeToNode(ClientCurrentRoom.SummaryJson(o, new FlairLabels.Labels(new Dictionary<string, string>(), new Dictionary<string, string>())), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Single(json["info"]!.AsArray());
        var a = json["players"]!.AsArray()[0]!["net"]!;
        Assert.Equal(204, a["waitsRescued"]!.GetValue<int>());
        Assert.Equal(3, a["waitsUnrescued"]!.GetValue<int>());
    }

    // ---- hook log ----
    const string Wait1 = "2026-12-13 12:59:12.250 REPORT-WAITS battle 1 (results) peers=3 stalled_frames=284 rescued=204 unrescued=80 charged_to_pads=300 (a stalled frame is charged to every pad whose input was missing; pads are matched to roster seats by list order)";
    const string Wait2 = "2026-12-13 13:20:40.100 REPORT-WAITS battle 2 (battle over) peers=3 stalled_frames=12 rescued=11 unrescued=1 charged_to_pads=12 (x)";
    const string Swr1 = "2026-12-13 12:59:12.100 REPORT-SWR battle 1 (results) ShortWaitRescueMs=5 (auto, profile Mid, max 5) swr_attempts=284 swr_rescued=204 swr_timed_out=80 swr_wait_p50_us=600";

    static DateTimeOffset Local(string s) => new(DateTime.SpecifyKind(DateTime.ParseExact(s, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), DateTimeKind.Local));

    [Fact]
    public void ParseWaits_picks_the_battle_nearest_the_match_and_prefers_the_newer_line()
    {
        var log = string.Join("\r\n", "2026-12-13 12:00:00.000 something else", Wait1, Wait2, "");
        Assert.Equal((204, 80), HookDelayStats.ParseWaits(log, Local("2026-12-13 12:59:11")));
        Assert.Equal((11, 1), HookDelayStats.ParseWaits(log, Local("2026-12-13 13:20:30")));
        Assert.Equal((11, 1), HookDelayStats.ParseWaits(log, null));                        // no time: the last battle in the log
        Assert.Null(HookDelayStats.ParseWaits(log, Local("2026-12-13 15:00:00")));          // no battle near that match
        Assert.Null(HookDelayStats.ParseWaits("", null));
        Assert.Null(HookDelayStats.ParseWaits("nothing here\n", Local("2026-12-13 12:59:11")));
        // both kinds in one log: REPORT-WAITS wins
        var both = string.Join("\n", Swr1.Replace("swr_rescued=204 swr_timed_out=80", "swr_rescued=1 swr_timed_out=1"), Wait1);
        Assert.Equal((204, 80), HookDelayStats.ParseWaits(both, Local("2026-12-13 12:59:11")));
    }

    [Fact]
    public void ParseWaits_falls_back_to_the_older_REPORT_SWR_line()
    {
        Assert.Equal((204, 80), HookDelayStats.ParseWaits(Swr1, Local("2026-12-13 12:59:11")));
        Assert.Null(HookDelayStats.ParseWaits(Swr1, Local("2026-12-13 14:00:00")));
    }

    [Fact]
    public void ForMatch_reads_the_cab_hook_log_and_the_overlay_carries_the_counts()
    {
        var dir = Directory.CreateTempSubdirectory("lagwait-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "xinput-hook.log"), Wait1 + "\r\n");
            var d = HookDelayStats.ForMatch(dir.FullName, 5, 236, 405, null, 4, Local("2026-12-13 12:59:11"));
            Assert.Equal(204, d.WaitsRescued);
            Assert.Equal(80, d.WaitsUnrescued);
            var o = HookDelayStats.Overlay(d with { Min = 4, Max = 7, Avg = 5.5 });
            Assert.Equal(204, o.WaitsRescued);
            Assert.Equal(80, o.WaitsUnrescued);
            // a log from another match: no counts (the game's own numbers stay)
            var other = HookDelayStats.ForMatch(dir.FullName, 5, 236, 405, null, 4, Local("2026-12-13 16:00:00"));
            Assert.Null(other.WaitsUnrescued);
            // no log at all
            Assert.Null(HookDelayStats.ForMatch(Directory.CreateTempSubdirectory("lagwait-none-").FullName, 5, 1, 1, null, 4).WaitsUnrescued);
        }
        finally { dir.Delete(true); }
    }
}
