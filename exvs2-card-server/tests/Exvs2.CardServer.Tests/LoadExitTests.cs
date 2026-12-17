using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-16 load exit] Current room tells a quit or a process end during loading apart from a connection failure,
/// and a repeat only from those same reports.</summary>
public class LoadExitTests
{
    private static readonly DateTimeOffset ExitAt = DateTimeOffset.Parse("2026-12-16T12:00:00Z");

    private static string? Kind(int? phase, int? code, bool byClient = false, int ageSeconds = 1) =>
        LoadExit.Kind(phase, phase is null ? null : ExitAt.AddSeconds(-ageSeconds), ExitAt, code, null, byClient);

    [Theory]
    [InlineData(3, 0, false, "quit")]
    [InlineData(2, 1, false, "killed")]
    [InlineData(3, null, false, "closed")]
    [InlineData(3, 0, true, null)]
    [InlineData(4, 0, false, null)]
    [InlineData(0, 0, false, null)]
    public void A_quit_or_process_end_needs_the_versus_screen_and_is_not_a_client_stop(int? phase, int? code, bool byClient, string? kind)
        => Assert.Equal(kind, Kind(phase, code, byClient));

    [Fact]
    public void A_crash_a_hang_or_a_stale_phase_is_not_a_quit()
    {
        Assert.Null(LoadExit.Kind(3, ExitAt.AddSeconds(-1), ExitAt, 1, 0xC0000005, false));
        Assert.Null(Kind(3, unchecked((int)0xC0000005)));
        Assert.Null(Kind(3, unchecked((int)CabWatch.HangExitCode)));
        Assert.Null(Kind(3, 0, ageSeconds: 21));
        Assert.Null(LoadExit.Kind(3, ExitAt.AddSeconds(6), ExitAt, 0, null, false));
        Assert.Null(LoadExit.Kind(null, ExitAt, ExitAt, 0, null, false));
    }

    [Fact]
    public void The_phase_file_needs_a_timestamp_and_a_fresh_reading_becomes_a_quit()
    {
        Assert.Null(HookExitContext.ParsePhase("{\"v\":1,\"phase\":3}"));
        Assert.Null(HookExitContext.ParsePhase("{\"phase\":3,\"ts\":1}"));
        var at = DateTimeOffset.UtcNow;
        var folder = Directory.CreateTempSubdirectory("exvs2-load-exit-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "xinput-hook-live.json"),
                "{\"v\":1,\"phase\":3,\"ts\":" + at.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture) + "}");
            Assert.Equal(LoadExit.Quit, LoadExit.Kind(HookExitContext.ReadPhase(folder)?.Phase, HookExitContext.ReadPhase(folder)?.At, at, 0, null, false));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void Unknown_words_and_a_count_of_one_are_ignored()
    {
        var (_, room) = CurrentRoomClient.Parse(JsonNode.Parse("""
            {"inRoom":true,"room":{"roomId":42,"mode":"free","seats":[
              {"side":1,"home":"peer","name":"MATE","pk":"bbbbbbbbbbbbbbbb","loadExit":"killed","loadExitCount":3},
              {"side":2,"home":"peer","name":"OLD","pk":"cccccccccccccccc","loadExit":"rage","loadExitCount":1},
              {"side":2,"home":"peer","name":"NO","pk":"dddddddddddddddd","loadExitCount":100}
            ]}}
            """)!.AsObject());
        Assert.Equal("killed", room!.Seats[0].LoadExit);
        Assert.Equal(3, room.Seats[0].LoadExitCount);
        Assert.Null(room.Seats[1].LoadExit);
        Assert.Null(room.Seats[1].LoadExitCount);
        Assert.Null(room.Seats[2].LoadExitCount);
        Assert.Equal("killed", room.Seats[0].WithoutLive().LoadExit);
    }

    [Fact]
    public void A_connection_failure_keeps_its_own_words()
    {
        Assert.Equal("Couldn't connect", ClientRoomIssues.Describe("MATE", false, new[] { "dead" }, "unreachable")!.Pill);
        Assert.Equal("Left the room", ClientRoomIssues.Describe("MATE", false, new[] { "dead" }, "left")!.Pill);
        Assert.Contains("before loading", ClientRoomIssues.PrepareCheck(1)!.Tip);
        Assert.Null(ClientRoomIssues.PrepareCheck(1)!.Pill);
    }

    [Fact]
    public void The_page_uses_short_labels_and_keeps_disconnected_for_a_plain_drop()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("room.js")!);
        Assert.Contains("data-load-exit", js);
        Assert.Contains("data-load-repeat", js);
        Assert.Contains("data-room-load-exit", js);
        Assert.Contains("text: \"Disconnected\"", js);
        Assert.Contains("Match cancelled. ", js);
    }

    [Fact]
    public async Task A_local_quit_during_loading_is_shown_and_a_connection_failure_on_another_seat_stays()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 801, "ALPHA");
        var watch = c.Rt.Parity.Room;
        var posts = new List<(uint Room, string Pk, string Kind)>();
        watch.LoadExitReportOverride = (_, room, pk, kind) => { posts.Add((room, pk, kind)); return Task.FromResult(true); };
        const uint room = 0x6C10_0001;
        var now = DateTimeOffset.UtcNow;
        var alpha = SeatKeys.Pilot(room, a.Pilot);
        var mate = SeatKeys.Pilot(room, 9001);
        watch.Apply(a.Id, RoomAnswer.InRoom, new RoomSnap(room, "free", false, "Server A", 4, new[]
        {
            new RoomSeat(1, true, false, "self", "Server A", "ALPHA", false, "NA", 4, "wired", "stable", 0, 0, 0, alpha, null),
            new RoomSeat(2, false, false, "peer", "Server A", "MATE", false, "NA", 4, "wired", "stable", 0, 0, 0, mate, null)
                { Issues = new[] { RoomIssueWire.Dead }, DeadKind = RoomIssueWire.DeadUnreachable },
        }), now);
        watch.NoteLocalLoadExit(new[] { a.Id }, LoadExit.Quit, now);
        watch.NoteLocalLoadExit(new[] { a.Id }, LoadExit.Quit, now);

        Assert.Equal((room, alpha, LoadExit.Quit), Assert.Single(posts));
        var view = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        var me = Seat(view, "ALPHA");
        var other = Seat(view, "MATE");
        Assert.Equal("quit", me["loadExit"]!["kind"]!.GetValue<string>());
        Assert.Equal("Quit loading", me["loadExit"]!["pill"]!.GetValue<string>());
        Assert.Contains("Detected:", me["loadExit"]!["tip"]!.GetValue<string>());
        Assert.Contains("not a connection problem", me["loadExit"]!["tip"]!.GetValue<string>());
        Assert.Equal("ALPHA quit while the match was loading.", view["loadExitText"]!.GetValue<string>());
        Assert.Null(me["loadRepeat"]);
        Assert.Equal("Couldn't connect", other["issue"]!["pill"]!.GetValue<string>());
        Assert.Null(other["loadExit"]);
        Assert.DoesNotContain("couldn't connect to ALPHA", view["issueText"]?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Repeats_count_quit_and_process_end_only_and_a_played_match_hides_the_current_label()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 802, "ALPHA");
        var watch = c.Rt.Parity.Room;
        watch.LoadExitReportOverride = (_, _, _, _) => Task.FromResult(true);
        var now = DateTimeOffset.UtcNow;
        Note(watch, a.Id, a.Pilot, 0x6C10_0002, LoadExit.Quit, now, "ALPHA");
        Note(watch, a.Id, a.Pilot, 0x6C10_0003, LoadExit.Closed, now.AddMinutes(1), "ALPHA");
        var mid = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Equal("Stopped loading", Seat(mid, "ALPHA")["loadExit"]!["pill"]!.GetValue<string>());
        Assert.Null(Seat(mid, "ALPHA")["loadRepeat"]);

        Note(watch, a.Id, a.Pilot, 0x6C10_0004, LoadExit.Killed, now.AddMinutes(2), "ALPHA");
        var again = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        var seat = Seat(again, "ALPHA");
        Assert.Equal("Process ended", seat["loadExit"]!["pill"]!.GetValue<string>());
        Assert.Equal(2, seat["loadRepeat"]!["count"]!.GetValue<int>());
        Assert.Equal("Left loading 2 times", seat["loadRepeat"]!["pill"]!.GetValue<string>());
        Assert.Contains("does not show that they meant to dodge", seat["loadRepeat"]!["tip"]!.GetValue<string>());

        var played = new RoomSnap(0x6C10_0005, "free", false, "Server A", 4, new[]
        {
            new RoomSeat(1, true, false, "self", "Server A", "ALPHA", false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(0x6C10_0005, a.Pilot), null),
        }) { EndReason = "played" };
        watch.Apply(a.Id, RoomAnswer.InRoom, played, now.AddMinutes(3));
        watch.NoteLocalLoadExit(new[] { a.Id }, LoadExit.Quit, now.AddMinutes(3));
        var done = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        var after = done["seats"]!.AsArray().Single()!;
        Assert.Null(after["loadExit"]);
        Assert.True(after["loadRepeat"]!["count"]!.GetValue<int>() >= 2);
        Assert.Null(done["loadExitText"]);
    }

    [Fact]
    public async Task A_server_report_is_shown_for_another_player_and_its_count_is_not_treated_as_a_guess()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 803, "ALPHA");
        var (_, room) = CurrentRoomClient.Parse(JsonNode.Parse("""
            {"inRoom":true,"room":{"roomId":77,"mode":"free","ageSeconds":12,"seats":[
              {"side":1,"you":true,"home":"self","name":"ALPHA","pk":"aaaaaaaaaaaaaaaa"},
              {"side":2,"home":"peer","name":"MATE","pk":"bbbbbbbbbbbbbbbb","loadExit":"quit","loadExitCount":4,"issues":["dead"],"deadKind":"unreachable"}
            ]}}
            """)!.AsObject());
        c.Rt.Parity.Room.Apply(a.Id, RoomAnswer.InRoom, room, DateTimeOffset.UtcNow);
        var view = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        var mate = Seat(view, "MATE");
        Assert.Equal("Quit loading", mate["loadExit"]!["pill"]!.GetValue<string>());
        Assert.Equal("Left loading 4 times", mate["loadRepeat"]!["pill"]!.GetValue<string>());
        Assert.Contains("The server counted 4 reports", mate["loadRepeat"]!["tip"]!.GetValue<string>());
        Assert.Null(mate["issue"]);
        Assert.Contains("MATE quit while the match was loading.", view["loadExitText"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_cab_watcher_reports_the_exit_after_it_knows_whether_this_client_closed_it()
    {
        var root = Directory.CreateTempSubdirectory("exvs2-load-exit-").FullName;
        try
        {
            var folder = Path.Combine(root, "EXVS2IB_V29");
            Directory.CreateDirectory(folder);
            var folders = new List<GameFolderEntry> { new() { Name = "EXVS2IB_V29", Path = folder } };
            var probe = new Probe();
            var stops = new List<CabWatch.CabStop>();
            var watch = new CabWatch(() => folders, new Exvs2.CardServer.Local.Logging.LogFeed(), probe, () => ExitAt.UtcDateTime, TimeZoneInfo.Utc);
            watch.Stopped += stops.Add;
            probe.Procs.Add(new(5, Path.Combine(folder, "vsac29_Release.exe")));
            await watch.TickAsync();
            probe.Procs.Clear();
            probe.Codes[5] = 1;
            ClientEnded.Clear();
            await watch.TickAsync();
            var stop = Assert.Single(stops);
            Assert.Equal(1, stop.ExitCode);
            Assert.False(stop.ClosedByClient);
            Assert.Null(stop.CrashCode);

            stops.Clear();
            probe.Procs.Add(new(6, Path.Combine(folder, "vsac29_Release.exe")));
            await watch.TickAsync();
            probe.Procs.Clear();
            probe.Codes[6] = 0;
            ClientEnded.Clear();
            ClientEnded.Asked(6);
            await watch.TickAsync();
            Assert.True(Assert.Single(stops).ClosedByClient);
        }
        finally { ClientEnded.Clear(); Directory.Delete(root, true); }
    }


    private static string? Connecting(int? phase, int? code, bool inRoom, bool byClient = false, uint? crash = null, int ageSeconds = 1) =>
        LoadExit.ConnectingKind(phase, phase is null ? null : ExitAt.AddSeconds(-ageSeconds), ExitAt, code, crash, byClient, inRoom);

    [Theory]
    [InlineData(0, 0, "quit")]
    [InlineData(-1, 0, "quit")]
    [InlineData(0, 1, "killed")]
    [InlineData(-1, 1, "killed")]
    [InlineData(0, null, "closed")]
    public void A_close_while_connecting_to_a_formed_room_counts_as_a_quit_during_loading(int phase, int? code, string kind)
        => Assert.Equal(kind, Connecting(phase, code, inRoom: true));

    [Fact]
    public void A_close_while_searching_with_no_formed_room_is_not_counted()
    {
        Assert.Null(Connecting(0, 0, inRoom: false));
        Assert.Null(Connecting(-1, 0, inRoom: false));
    }

    [Fact]
    public void A_connecting_close_keeps_the_crash_client_stop_and_freshness_rules()
    {
        Assert.Null(Connecting(0, 1, inRoom: true, crash: 0xC0000005));
        Assert.Null(Connecting(-1, unchecked((int)0xC0000005), inRoom: true));
        Assert.Null(Connecting(0, unchecked((int)CabWatch.HangExitCode), inRoom: true));
        Assert.Null(Connecting(0, 0, inRoom: true, byClient: true));
        Assert.Null(Connecting(0, 0, inRoom: true, ageSeconds: 21));
        Assert.Null(Connecting(null, 0, inRoom: true));
        // the loading screen itself stays with Kind, and the battle or results are never counted here
        Assert.Null(Connecting(3, 0, inRoom: true));
        Assert.Null(Connecting(4, 0, inRoom: true));
        Assert.Null(Connecting(6, 0, inRoom: true));
    }

    [Fact]
    public async Task The_room_state_says_when_a_closed_cab_was_connecting_to_a_formed_room()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 804, "ALPHA");
        var watch = c.Rt.Parity.Room;
        var now = DateTimeOffset.UtcNow;
        const uint room = 0x6C10_0006;
        var folder = Directory.CreateTempSubdirectory("exvs2-load-exit-").FullName;
        try
        {
            Assert.False(watch.LocalLoadExitRoomState(new[] { a.Id }, folder, now, now).ConnectingInFormedRoom);
            Assert.Equal("no room", watch.LocalLoadExitRoomState(new[] { a.Id }, folder, now, now).Text);

            var snap = new RoomSnap(room, "free", false, "Server A", 4, new[]
            {
                new RoomSeat(1, true, false, "self", "Server A", "ALPHA", false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(room, a.Pilot), null),
            });
            watch.Apply(a.Id, RoomAnswer.InRoom, snap, now);
            var live = watch.LocalLoadExitRoomState(new[] { a.Id }, folder, now, now);
            Assert.True(live.ConnectingInFormedRoom);
            Assert.Contains("live", live.Text);
            Assert.Contains("battle not started", live.Text);

            // the room ends a moment after the cab closed (this Client's leave, seen after the crash lookup)
            watch.Apply(a.Id, RoomAnswer.NotInRoom, null, now.AddSeconds(2));
            Assert.True(watch.LocalLoadExitRoomState(new[] { a.Id }, folder, now.AddSeconds(4), now).ConnectingInFormedRoom);
            // a room that ended well before the close is not a formed room the cab was connecting to
            Assert.False(watch.LocalLoadExitRoomState(new[] { a.Id }, folder, now.AddMinutes(1), now.AddSeconds(30)).ConnectingInFormedRoom);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task A_room_whose_battle_started_is_not_a_close_while_connecting()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 805, "ALPHA");
        var watch = c.Rt.Parity.Room;
        var now = DateTimeOffset.UtcNow;
        const uint room = 0x6C10_0007;
        var played = new RoomSnap(room, "free", false, "Server A", 4, new[]
        {
            new RoomSeat(1, true, false, "self", "Server A", "ALPHA", false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(room, a.Pilot), null),
        }) { EndReason = "played" };
        watch.Apply(a.Id, RoomAnswer.InRoom, played, now);
        var st = watch.LocalLoadExitRoomState(new[] { a.Id }, "", now, now);
        Assert.True(st.BattleStarted);
        Assert.False(st.ConnectingInFormedRoom);
    }

    private static JsonNode Seat(JsonNode room, string name) =>
        room["seats"]!.AsArray().Single(s => s!["name"]!.GetValue<string>() == name)!;

    private static void Note(CurrentRoomWatch watch, long cardId, uint pilot, uint room, string kind, DateTimeOffset at, string name)
    {
        watch.Apply(cardId, RoomAnswer.InRoom, new RoomSnap(room, "free", false, "Server A", 4, new[]
        {
            new RoomSeat(1, true, false, "self", "Server A", name, false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(room, pilot), null),
        }), at);
        watch.NoteLocalLoadExit(new[] { cardId }, kind, at);
    }

    private sealed class Probe : IProcessProbe
    {
        public List<WatchedProc> Procs { get; } = new();
        public Dictionary<int, int?> Codes { get; } = new();
        public IEnumerable<WatchedProc> Running(string exeName) => Procs.Where(p => Path.GetFileName(p.Path.Replace('\\', '/')).Equals(exeName, StringComparison.OrdinalIgnoreCase)).ToList();
        public void Track(int pid) { }
        public int? ExitCode(int pid) => Codes.GetValueOrDefault(pid);
        public Task<uint?> CrashCodeAsync(int pid, string exePath, DateTime exitedUtc, CancellationToken ct) => Task.FromResult<uint?>(null);
    }
}
