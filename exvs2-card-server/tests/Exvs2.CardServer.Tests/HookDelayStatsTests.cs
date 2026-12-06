using System.Globalization;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-21] Post-match input delay label: hook traces / live samples, not the game's DelaySrcFlag=0 "fixed".</summary>
public class HookDelayStatsTests
{
    [Fact]
    public void Label_uses_adaptive_range_and_honest_keyDelay_fallback()
    {
        Assert.Equal("Adaptive (4–12f, avg 8)", HookDelayStats.Label(new HookDelay(4, 12, 8, 4, 12, 12, 12, null, null, 4, true)));
        Assert.Equal("Adaptive (6–11f, avg 8.3)", HookDelayStats.Label(new HookDelay(6, 11, 8.33, 6, 11, 12, 11, null, null, null, true)));
        Assert.Equal("Adaptive (4f, cap 12)", HookDelayStats.Label(new HookDelay(4, 4, 4, 4, 4, 12, 4, null, null, 4, true)));
        // [2026-12-06 netcode active] adaptive in the ini but no hook samples at all: the hook wasn't running its netcode
        Assert.Equal(MatchNet.HookOffLabel, HookDelayStats.Label(new HookDelay(null, null, null, null, null, 12, null, null, null, 4, true)));
        Assert.Equal("Fixed 4f (keyDelay)", HookDelayStats.Label(new HookDelay(null, null, null, null, null, null, null, null, null, 4, false)));
    }

    [Fact]
    public void Label_says_Adaptive_only_when_DynamicInputDelay_was_on()
    {
        // stock netcode (DynamicInputDelay=0) raises the delay on its own: show the numbers, not the word
        Assert.Equal("4–12f, avg 11.5", HookDelayStats.Label(new HookDelay(4, 12, 11.5, 4, 12, null, 12, null, null, 4, false)));
        Assert.Equal("12f", HookDelayStats.Label(new HookDelay(12, 12, 12, 12, 12, 12, 12, null, null, 4, false)));
        Assert.Equal("9f, avg 9.4", HookDelayStats.Label(new HookDelay(9, 9, 9.4, 9, 9, null, 9, null, null, null, false)));
        Assert.Equal("Adaptive (4–12f, avg 11.5)", HookDelayStats.Label(new HookDelay(4, 12, 11.5, 4, 12, 12, 12, null, null, 4, true)));
        var dir = Directory.CreateTempSubdirectory("hookdelay-off-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "xinput-hook.ini"), "[hook]\nDynamicInputDelay=0\n");
            var (adaptive, _) = HookDelayStats.ReadHookIni(dir.FullName);
            Assert.False(adaptive);
            var live = new HookDelay(4, 12, 11.5, 4, 12, null, null, null, null, null, true);
            var d = HookDelayStats.Merge(null, live, 4, adaptive, null);
            Assert.Equal("4–12f, avg 11.5", d.Label);
            Assert.Equal("fixed", HookDelayStats.Overlay(d).Source);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AvgWord_rounds_to_one_decimal()
    {
        Assert.Equal("8", HookDelayStats.AvgWord(8.0));
        Assert.Equal("8.3", HookDelayStats.AvgWord(8.33));
    }

    [Fact]
    public void ParseTrace_reads_SaveResult_controller_start_last_cap_and_pad_samples()
    {
        var log = """
            12:09:00.000 PAD +1 caller=+0x1 delay(before)=4 peers=4 exceed=1 freeze=0
            12:09:05.000 PAD +1 caller=+0x1 delay(before)=5 peers=4 exceed=2 freeze=0
            12:10:00.000 PAD +1 caller=+0x1 delay(before)=10 peers=4 exceed=3 freeze=0
            12:13:05.730 REPORT SaveResult=00000001 pad_input_delay=11 delay_src_flag=0 stalls=243 stall_frames=338 | controller start=6 last=11 cap=12 stalltrig=8 maxPeerRTT=-1
            12:13:05.800 PAD -1 caller=+0x1 delay(before)=11 peers=4 exceed=1 freeze=0
            """;
        var d = HookDelayStats.ParseTrace(log, 11, 243, 338);
        Assert.NotNull(d);
        Assert.Equal(4, d!.Min);
        Assert.Equal(11, d.Max);
        Assert.Equal(6, d.Start);
        Assert.Equal(11, d.Last);
        Assert.Equal(12, d.Cap);
        Assert.Equal(11, d.Reported);
        Assert.Equal(243, d.Stalls);
        Assert.True(d.Adaptive);
        Assert.Contains("Adaptive (4–11f, avg", d.Label, StringComparison.Ordinal);
        Assert.DoesNotContain("fixed", d.Label, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseTrace_picks_the_report_that_matches_stalls_and_ignores_later_matches()
    {
        var log = """
            10:00:00.000 REPORT SaveResult=1 pad_input_delay=4 delay_src_flag=0 stalls=10 stall_frames=20 | controller start=4 last=4 cap=12
            11:00:00.000 PAD +1 caller=+0x1 delay(before)=4 peers=4 exceed=1 freeze=0
            11:00:01.000 PAD +1 caller=+0x1 delay(before)=7 peers=4 exceed=2 freeze=0
            11:05:00.000 REPORT SaveResult=2 pad_input_delay=8 delay_src_flag=0 stalls=50 stall_frames=80 | controller start=4 last=8 cap=12
            """;
        var first = HookDelayStats.ParseTrace(log, 4, 10, 20);
        Assert.Equal(4, first!.Reported);
        Assert.Equal(4, first.Max); // first match stayed at 4; later +1 belongs to the second report
        var second = HookDelayStats.ParseTrace(log, 8, 50, 80);
        Assert.Equal(8, second!.Reported);
        Assert.Equal(8, second.Max);
        Assert.Equal(4, second.Min);
    }

    [Fact]
    public void ForMatch_reads_ini_and_trace_from_a_folder_and_falls_back_to_keyDelay()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-hookdelay-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, HookDllSettings.IniName), "[hook]\r\nDynamicInputDelay=1\r\nMaxInputDelay=12\r\n");
            File.WriteAllText(Path.Combine(root, HookDelayStats.TraceFileName),
                "12:13:05.730 REPORT SaveResult=1 pad_input_delay=11 delay_src_flag=0 stalls=243 stall_frames=338 | controller start=6 last=11 cap=12\n");
            var d = HookDelayStats.ForMatch(root, 11, 243, 338, null, keyDelay: 4);
            Assert.True(d.Adaptive);
            Assert.Equal(6, d.Min);
            Assert.Equal(11, d.Max);
            Assert.Equal(12, d.Cap);
            Assert.StartsWith("Adaptive (6", d.Label, StringComparison.Ordinal);
            Assert.Contains("11f", d.Label, StringComparison.Ordinal);
            Assert.DoesNotContain("fixed", d.Label, StringComparison.OrdinalIgnoreCase);

            File.WriteAllText(Path.Combine(root, HookDllSettings.IniName), "[hook]\r\nDynamicInputDelay=0\r\n");
            File.Delete(Path.Combine(root, HookDelayStats.TraceFileName));
            var off = HookDelayStats.ForMatch(root, 4, 10, 20, null, keyDelay: 4);
            Assert.False(off.Adaptive);
            Assert.Equal("Fixed 4f (keyDelay)", off.Label);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Sampler_tracks_min_max_avg_during_a_match()
    {
        var s = new HookDelaySampler();
        var now = DateTimeOffset.UtcNow;
        s.Sample(7, @"C:\Games\EXVS2IB_V29", 4, now);
        s.Sample(7, @"C:\Games\EXVS2IB_V29", 8, now.AddSeconds(1));
        s.Sample(7, @"C:\Games\EXVS2IB_V29", 12, now.AddSeconds(2));
        var d = s.ForFolder(7, @"C:\Games\EXVS2IB_V29");
        Assert.NotNull(d);
        Assert.Equal(4, d!.Min);
        Assert.Equal(12, d.Max);
        Assert.Equal(8, d.Avg);
        Assert.Null(s.ForFolder(7, @"C:\Games\other"));
    }

    [Fact]
    public void Merge_prefers_live_average_and_widens_the_range()
    {
        var trace = new HookDelay(6, 11, 9, 6, 11, 12, 11, 10, 20, 4, true);
        var live = new HookDelay(4, 12, 7.5, null, null, null, null, null, null, null, true);
        var m = HookDelayStats.Merge(trace, live, 4, true, 12);
        Assert.Equal(4, m.Min);
        Assert.Equal(12, m.Max);
        Assert.Equal(7.5, m.Avg);
        Assert.Equal("Adaptive (4–12f, avg 7.5)", m.Label);
    }

    [Fact]
    public void DelaySourceName_still_names_the_game_flag_but_summary_label_is_not_fixed_when_hook_is_adaptive()
    {
        Assert.Equal("fixed", MatchNet.DelaySourceName(0));
        var overlay = HookDelayStats.Overlay(new HookDelay(4, 12, 8, 4, 12, 12, 12, null, null, 4, true));
        Assert.Equal("adaptive", overlay.Source);
        Assert.Equal("Adaptive (4–12f, avg 8)", overlay.Label);
        Assert.DoesNotContain("fixed", overlay.Label, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Post_match_ui_uses_delayLabel_not_fixed_input()
    {
        var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        var room = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("room.js")!);
        Assert.Contains("function netDelayLabel", js);
        Assert.Contains("netDelayLabel(p.net)", js);
        Assert.DoesNotContain("${p.net.inputDelay}f (${p.net.delaySource})", js);
        Assert.Contains("const delayLabel = n =>", room);
        Assert.Contains("delayLabel(n)", room);
        Assert.DoesNotContain("Start delay ${n.startDelay}f, ${n.delaySource}", room);
    }

    [Fact]
    public async Task Current_room_summary_uses_hook_trace_instead_of_fixed()
    {
        await using var c = await TestClient.Start();
        var amuro = await CurrentRoomTests.MakeCard(c, 801, "Amuro");
        const uint room = 4242;
        const ulong played = 1795208781;
        var at = DateTimeOffset.FromUnixTimeSeconds((long)played);
        var serials = new[] { "SERIAL-HOOK-0001", "SERIAL-HOOK-0002", "SERIAL-HOOK-0003", "SERIAL-HOOK-0004" };
        var peers = serials.Select(s => (s, 20u, 30u, 0f)).ToArray();
        var root = BindsFixtures.Folder(Path.Combine(c.Dir, "Games"), "EXVS2IB_V29", snow: false);
        File.WriteAllText(Path.Combine(root, "config.ini"), BindsFixtures.ConfigIni.Replace("serial=FAKE", "serial=" + serials[0], StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(root, HookDllSettings.IniName), "[hook]\r\nDynamicInputDelay=1\r\nMaxInputDelay=12\r\n");
        File.WriteAllText(Path.Combine(root, HookDelayStats.TraceFileName),
            "12:13:05.730 REPORT SaveResult=1 pad_input_delay=11 delay_src_flag=0 stalls=10 stall_frames=20 | controller start=6 last=11 cap=12\n");
        await c.Post("api/op/games/add", new { path = root, name = "Cab 1", devMenu = "0", hook = "0" });

        var ctx = c.Rt.Server!.Context;
        ctx.Cards.RecordResult(amuro.Id, amuro.Uid, "vsm-on",
            CurrentRoomTests.Payload(amuro.Pilot, 802, 9001, 9002, 1, true, serials[0], peers, inputDelay: 11, stalls: 10, stallFrames: 20, room: room, played: played),
            at, 2, true, "Sample Arcade", apply: null);
        var snap = new RoomSnap(room, "free", false, "Sample Arcade", 2, new[]
        {
            new RoomSeat(1, true, false, "self", "Sample Arcade", "Amuro", false, "NA", 5, "wired", "stable", 1, 0, 0, SeatKeys.Pilot(room, amuro.Pilot), SeatKeys.Serial(room, serials[0])),
            new RoomSeat(2, false, false, "peer", "Server B", "Char", false, "EU", 4, "wired", "stable", 8, 0, 0, SeatKeys.Pilot(room, 802), SeatKeys.Serial(room, serials[1])),
        });
        c.Rt.Parity.Room.Apply(amuro.Id, RoomAnswer.InRoom, snap, at);
        c.Rt.Parity.Room.Apply(amuro.Id, RoomAnswer.NotInRoom, null, at.AddMinutes(3));

        var rooms = await c.Get("api/room/current");
        var players = rooms["rooms"]![0]!["summary"]!["players"]!.AsArray();
        var me = players.Single(p => p!["name"]!.GetValue<string>() == "Amuro")!;
        var net = me["net"]!;
        Assert.Equal("adaptive", net["delaySource"]!.GetValue<string>());
        var label = net["delayLabel"]!.GetValue<string>();
        Assert.Contains("Adaptive", label, StringComparison.Ordinal);
        Assert.Contains("6", label);
        Assert.Contains("11", label);
        Assert.DoesNotContain("fixed", label, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fixed", net.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }
}
