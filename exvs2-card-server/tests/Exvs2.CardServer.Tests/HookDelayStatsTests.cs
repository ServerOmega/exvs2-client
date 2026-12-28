using System.Globalization;
using System.Text.Json;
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
        Assert.Equal("Adaptive (4–4f, avg 4)", HookDelayStats.Label(new HookDelay(4, 4, 4, 4, 4, 12, 4, null, null, 4, true)));
        // Missing observations are not evidence that the hook was disabled.
        Assert.Equal("Not reported", HookDelayStats.Label(new HookDelay(null, null, null, null, null, 12, null, null, null, 4, true)));
        Assert.Equal("Fixed 4f (keyDelay)", HookDelayStats.Label(new HookDelay(null, null, null, null, null, null, null, null, null, 4, false)));
    }

    [Fact]
    public void Label_says_Adaptive_when_enabled_or_the_delay_changed()
    {
        Assert.Equal("Adaptive (4–12f, avg 11.5)", HookDelayStats.Label(new HookDelay(4, 12, 11.5, 4, 12, null, 12, null, null, 4, false)));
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
            Assert.Equal("Adaptive (4–12f, avg 11.5)", d.Label);
            Assert.Equal("adaptive", HookDelayStats.Overlay(d).Source);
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

            File.WriteAllText(Path.Combine(root, HookDllSettings.IniName), "[hook]\r\nEnabled=1\r\nTrace=0\r\n");
            var unsampled = HookDelayStats.ForMatch(root, 9, 121, 288, null, keyDelay: 4);
            Assert.True(unsampled.Adaptive); // the locked netcode key is absent, not off
            Assert.Equal("9f", unsampled.Label);
            Assert.Equal("9f", HookDelayStats.Overlay(unsampled, netActive: true).Label);
            Assert.Null(unsampled.Min);
            Assert.Null(unsampled.Max);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Theory]
    [InlineData(7, 7, 9)]
    [InlineData(10, 8, 10)]
    public void Saved_final_delay_extends_the_observed_range_without_inventing_average_samples(int final, int min, int max)
    {
        var dir = Directory.CreateTempSubdirectory("hookdelay-final-");
        try
        {
            var live = new HookDelay(8, 9, 8.5, null, null, null, null, null, null, null, true);
            var actual = HookDelayStats.ForMatch(dir.FullName, final, 10, 20, live, keyDelay: 4);
            Assert.Equal(min, actual.Min);
            Assert.Equal(max, actual.Max);
            Assert.Equal(8.5, actual.Avg);
        }
        finally { dir.Delete(true); }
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
    public async Task Background_poll_records_own_delay_without_a_room_page_and_keeps_cabs_separate()
    {
        await using var c = await TestClient.Start();
        var card = await CurrentRoomTests.MakeCard(c, 831, "Amuro");
        const uint room = 4244, otherRoom = 4245;
        const string serial = "28951428FAKE", otherSerial = "28951428OTHER";
        var root = BindsFixtures.Folder(Path.Combine(c.Dir, "CabA"), "EXVS2IB_V29", snow: false);
        var other = BindsFixtures.Folder(Path.Combine(c.Dir, "CabB"), "EXVS2IB_V29", snow: false);
        foreach (var (folder, id) in new[] { (root, serial), (other, otherSerial) })
        {
            File.WriteAllText(Path.Combine(folder, "config.ini"),
                BindsFixtures.ConfigIni.Replace("serial=FAKE", "serial=" + id, StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(folder, HookDllSettings.IniName), "[hook]\nDynamicInputDelay=1\nTrace=0\n");
            await c.Post("api/op/games/add", new { path = folder, name = id == serial ? "Cab A" : "Cab B", devMenu = "0", hook = "0" });
        }
        RoomSnap Snap(uint rid, string id) => new(rid, "free", false, "Sample Arcade", 1, new[]
        {
            new RoomSeat(1, true, false, "self", "Sample Arcade", "Amuro", false, "NA", 5, "wired", "stable",
                1, 0, 0, SeatKeys.Pilot(rid, card.Pilot), SeatKeys.Serial(rid, id)),
        });
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var start = now;
        var watch = c.Rt.Parity.Room;
        var snap = Snap(room, serial);
        watch.Now = () => now;
        watch.FetchOverride = (_, _, _) => Task.FromResult((RoomAnswer.InRoom, (RoomSnap?)snap));
        watch.ReportsOverride = (_, _) => Array.Empty<SharedReport>();
        watch.Apply(card.Id, RoomAnswer.InRoom, snap, now);
        watch.Apply(card.Id + 1000, RoomAnswer.InRoom, Snap(otherRoom, otherSerial), now);
        void Live(string folder, string id, int delay, int phase = 4) =>
            File.WriteAllText(Path.Combine(folder, HookLiveStats.FileName), JsonSerializer.Serialize(new
            {
                v = 1, ts = now.ToUnixTimeMilliseconds(), serial = id, phase, delay, peers = Array.Empty<object>(),
            }));
        foreach (var delay in new[] { 9, 8, 7 })
        {
            Live(root, serial, delay);
            Live(other, otherSerial, 3);
            await watch.PollOnceAsync(CancellationToken.None);
            now = now.AddSeconds(5);
        }
        Live(root, serial, 7);
        for (var i = 0; i < 10; i++) watch.HookPings(room);
        Assert.Null(watch.Delays.ForFolder(room, other));
        Assert.Null(watch.Delays.ForFolder(otherRoom, root));
        Assert.Equal(3, watch.Delays.ForFolder(otherRoom, other)!.Avg);
        var observed = watch.Delays.ForFolder(room, root)!;
        Assert.Equal(7, observed.Min);
        Assert.Equal(9, observed.Max);
        Assert.Equal(8, observed.Avg);
        Live(root, serial, 1, phase: 7);
        await watch.PollOnceAsync(CancellationToken.None);
        Assert.Equal(8, watch.Delays.ForFolder(room, root)!.Avg);

        var ctx = c.Rt.Server!.Context;
        ctx.Cards.RecordResult(card.Id, card.Uid, "vsm-on",
            CurrentRoomTests.Payload(card.Pilot, 832, 9001, 9002, 1, true, serial,
                Array.Empty<(string, uint, uint, float)>(), inputDelay: 7, room: room, played: (ulong)start.ToUnixTimeSeconds()),
            now, 2, true, "Sample Arcade", apply: null);
        var shared = watch.ShareResult(card.Id)!;
        Assert.Equal("adaptive", shared.Net!.DelaySource);
        Assert.Equal("Adaptive (7–9f, avg 8)", shared.Net.DelayLabel);
        Assert.Equal(7, shared.Net.DelayMin);
        Assert.Equal(9, shared.Net.DelayMax);
        Assert.Equal(8, shared.Net.DelayAvg);
        Assert.Equal("Adaptive (7–9f, avg 8)", Assert.Single(new SharedReportStore(c.Data).ForRoom(room)).Net!.DelayLabel);
        watch.Delays.ForgetOlderThan(now.AddHours(1), TimeSpan.Zero);
        Assert.Null(watch.ShareResult(card.Id)!.Net!.DelayAvg);
        Assert.Equal("Adaptive (7–9f, avg 8)", Assert.Single(new SharedReportStore(c.Data).ForRoom(room)).Net!.DelayLabel);
    }

    [Fact]
    public void Live_delay_read_shares_the_hooks_open_file()
    {
        var dir = Directory.CreateTempSubdirectory("hookdelay-shared-");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var path = Path.Combine(dir.FullName, HookLiveStats.FileName);
            File.WriteAllText(path, JsonSerializer.Serialize(new { v = 1, ts = now.ToUnixTimeMilliseconds(), phase = 4, delay = 9, serial = "FAKE" }));
            using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            Assert.Equal(9, HookLiveStats.Read(dir.FullName, now)!.Delay);
            Assert.Equal("FAKE", HookLiveStats.FolderFullSerial(dir.FullName));
        }
        finally { dir.Delete(true); }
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Historical_own_delay_survives_a_later_live_file_without_the_serial_prefix(bool conflictingSharedGameFields)
    {
        await using var c = await TestClient.Start();
        var card = await CurrentRoomTests.MakeCard(c, 811, "Amuro");
        const uint room = 4243;
        var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var played = (ulong)at.ToUnixTimeSeconds();
        const string shortSerial = "FAKE", fullSerial = "28951428FAKE";
        var pk = SeatKeys.Pilot(room, card.Pilot);
        var sk = SeatKeys.Serial(room, fullSerial);
        var root = BindsFixtures.Folder(Path.Combine(c.Dir, "Games"), "EXVS2IB_V29", snow: false);
        File.WriteAllText(Path.Combine(root, "config.ini"),
            BindsFixtures.ConfigIni.Replace("serial=FAKE", "serial=" + shortSerial, StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(root, HookDllSettings.IniName), "[hook]\nDynamicInputDelay=1\nTrace=0\n");
        await c.Post("api/op/games/add", new { path = root, name = "Cab 1", devMenu = "0", hook = "0" });
        var payload = CurrentRoomTests.Payload(card.Pilot, 812, 9001, 9002, 1, true, fullSerial,
            new[] { ("PEER-SERIAL", 193u, 217u, 0f) }, inputDelay: 7, stalls: 84, stallFrames: 110, room: room, played: played);
        var ctx = c.Rt.Server!.Context;
        ctx.Cards.RecordResult(card.Id, card.Uid, "vsm-on", payload, at, 2, true, "Sample Arcade", apply: null);
        var store = new MatchNetStore(ctx.Db);
        var row = store.Latest(card.Id, at.ToUnixTimeSeconds() - 1)!;
        var snap = new RoomSnap(room, "free", false, "Sample Arcade", 1, new[]
        {
            new RoomSeat(1, true, false, "self", "Sample Arcade", "Amuro", false, "NA", 5, "wired", "stable",
                1, 0, 0, pk, sk),
        });
        c.Rt.Parity.Room.Apply(card.Id, RoomAnswer.InRoom, snap, at);
        c.Rt.Parity.Room.Apply(card.Id, RoomAnswer.NotInRoom, null, at.AddMinutes(3));
        var seats = snap.Seats.Select(s => s.Info()).ToList();
        c.Rt.Parity.Room.Delays.Sample(room, root, 4, at);
        c.Rt.Parity.Room.Delays.Sample(room, root, 9, at.AddSeconds(1));
        var liveFile = Path.Combine(root, HookLiveStats.FileName);
        File.WriteAllText(liveFile, "{\"serial\":\"" + fullSerial + "\"}");
        Assert.Contains(pk, ClientCurrentRoom.HookOverlays(c.Rt, room, seats, new[] { row.Report }).Keys);

        var saved = MatchShare.Build(row.Report, sk, null,
            new MatchNet.HookDelayOverlay(4, 9, 7.43, "Adaptive (4–9f, avg 7.4)", "adaptive", 9));
        if (conflictingSharedGameFields)
            saved = saved with
            {
                Net = saved.Net! with { StartDelay = 99, Stalls = 999, StallFrames = 999 },
                Battle = new SharedBattle { Score = 99999, GivenDamage = 99999 },
            };
        var persisted = new SharedReportStore(c.Data);
        persisted.Note(room, new[] { saved }, at.AddMinutes(3));
        Assert.Equal(7.43, Assert.Single(new SharedReportStore(c.Data).ForRoom(room)).Net!.DelayAvg);
        var current = ClientCurrentRoom.Summary(ctx, store, c.Rt, row, _ => false, true);
        Assert.Equal(6.5, Assert.Single(current.Players, p => p.You).Net!.DelayAvg);
        File.WriteAllText(liveFile, "{\"phase\":-1,\"delay\":4}");
        Assert.DoesNotContain(pk, ClientCurrentRoom.HookOverlays(c.Rt, room, seats, new[] { row.Report }).Keys);
        Assert.NotNull(c.Rt.Parity.Room.Delays.ForFolder(room, root));
        Assert.False(File.Exists(Path.Combine(root, HookDelayStats.TraceFileName)));
        var gameOnly = MatchNet.Summarize(row.Report, Array.Empty<MatchNet.Report>(), _ => null, seats);
        var result = ClientCurrentRoom.Summary(ctx, store, c.Rt, row, _ => false, true);
        var actual = Assert.Single(result.Players, p => p.You);
        var original = Assert.Single(gameOnly.Players, p => p.You);
        Assert.Equal(original.Net, actual.Net! with { DelayMin = null, DelayMax = null, DelayAvg = null,
            DelaySource = original.Net!.DelaySource, DelayLabel = original.Net.DelayLabel });
        Assert.Equal(7u, actual.Net!.InputDelay);
        Assert.Equal("adaptive", actual.Net.DelaySource);
        Assert.Equal(4, actual.Net.DelayMin);
        Assert.Equal(9, actual.Net.DelayMax);
        Assert.Equal(7.43, actual.Net.DelayAvg);
        Assert.Equal("Adaptive (4–9f, avg 7.4)", actual.Net.DelayLabel);
        Assert.Equal(JsonSerializer.Serialize(original.Battle), JsonSerializer.Serialize(actual.Battle));
        Assert.Equal(gameOnly.Links, result.Links);
    }

    [Theory]
    [InlineData("same-result", true)]
    [InlineData("pilot", false)]
    [InlineData("room", false)]
    [InlineData("rematch", false)]
    [InlineData("start", false)]
    [InlineData("unknown-start", false)]
    [InlineData("other-cab", false)]
    [InlineData("no-cab-key", false)]
    [InlineData("range", false)]
    [InlineData("average", false)]
    [InlineData("source", false)]
    public async Task Historical_own_delay_needs_the_same_result_and_cab_with_valid_metadata(string variant, bool recovered)
    {
        await using var c = await TestClient.Start();
        var card = await CurrentRoomTests.MakeCard(c, 821, "Amuro");
        const uint room = 4253;
        const ulong played = 1_795_208_781;
        var at = DateTimeOffset.FromUnixTimeSeconds((long)played);
        var payload = CurrentRoomTests.Payload(card.Pilot, 822, 9001, 9002, 1, true, "SELF-SERIAL",
            new[] { ("PEER-SERIAL", 193u, 217u, 0f) }, inputDelay: 7, stalls: 84, stallFrames: 110, room: room, played: played);
        var ctx = c.Rt.Server!.Context;
        ctx.Cards.RecordResult(card.Id, card.Uid, "vsm-on", payload, at, 2, true, "Sample Arcade", apply: null);
        var store = new MatchNetStore(ctx.Db);
        var row = store.Latest(card.Id, at.ToUnixTimeSeconds() - 1)!;
        // The room view remembered for this match gives the seat its player key and its cab key, so each variant below
        // differs from the matching saved copy in exactly one way.
        var pk = SeatKeys.Pilot(room, card.Pilot);
        var sk = SeatKeys.Serial(room, "SELF-SERIAL");
        var snap = new RoomSnap(room, "free", false, "Sample Arcade", 1, new[]
        {
            new RoomSeat(1, true, false, "self", "Sample Arcade", "Amuro", false, "NA", 5, "wired", "stable",
                1, 0, 0, pk, sk),
        });
        c.Rt.Parity.Room.Apply(card.Id, RoomAnswer.InRoom, snap, at);
        c.Rt.Parity.Room.Apply(card.Id, RoomAnswer.NotInRoom, null, at.AddMinutes(3));
        var saved = MatchShare.Build(row.Report, sk, null,
            new MatchNet.HookDelayOverlay(4, 9, 7.43, "Adaptive (4–9f, avg 7.4)", "adaptive", 9));
        Assert.Equal(sk, saved.Sk);
        saved = variant switch
        {
            "same-result" => saved,
            "pilot" => saved with { Pk = SeatKeys.Pilot(room, 999) },
            "rematch" => saved with { Revenge = saved.Revenge + 1 },
            "start" => saved with { PlayedAt = saved.PlayedAt + 1 },
            "unknown-start" => saved with { PlayedAt = 0 },
            "other-cab" => saved with { Sk = SeatKeys.Serial(room, "OTHER-SERIAL") },
            "no-cab-key" => saved with { Sk = null },
            "range" => saved with { Net = saved.Net! with { DelayMin = 10 } },
            "average" => saved with { Net = saved.Net! with { DelayAvg = 30 } },
            "source" => saved with { Net = saved.Net! with { DelaySource = "unknown" } },
            "room" => saved,
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };
        c.Rt.Parity.Room.SharedReports.Note(variant == "room" ? room + 1 : room, new[] { saved }, at);
        var result = ClientCurrentRoom.Summary(ctx, store, c.Rt, row, _ => false, true);
        var actual = Assert.Single(result.Players, p => p.You);
        Assert.Equal(7u, actual.Net!.InputDelay);
        if (recovered)
        {
            Assert.Equal(4, actual.Net.DelayMin);
            Assert.Equal(9, actual.Net.DelayMax);
            Assert.Equal(7.43, actual.Net.DelayAvg);
            Assert.Equal("adaptive", actual.Net.DelaySource);
            return;
        }
        Assert.Null(actual.Net.DelayMin);
        Assert.Null(actual.Net.DelayMax);
        Assert.Null(actual.Net.DelayAvg);
        Assert.Equal("7f", actual.Net.DelayLabel);
    }
}
