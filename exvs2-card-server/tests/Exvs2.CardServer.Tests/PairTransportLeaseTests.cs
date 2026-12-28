using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class PairTransportLeaseTests
{
    private const string SelfSk = "0123456789abcdef", PartnerSk = "fedcba9876543210";
    private const string LeaseId = "queued-pair-lease-0001";
    private static string Text(long expires) =>
        $"v=1\nrelay=198.51.100.1:28093\nsession=0123456789abcdef\nslot=0\nkey=000102030405060708090a0b0c0d0e0f\nexpires={expires}\npeer=1,12,203.0.113.2:50000\n";

    private sealed class Reply(string json, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json) });
    }

    [Fact]
    public async Task Room_reply_accepts_only_explicit_versioned_queued_pair_authorization()
    {
        var now = DateTimeOffset.UtcNow;
        var grant = new RelayGrantInfo(42, SelfSk, Text(now.AddSeconds(9).ToUnixTimeSeconds()));
        var pair = new JsonObject
        {
            ["v"] = 1, ["state"] = "queued", ["leaseId"] = LeaseId,
            ["roomId"] = 42, ["selfSk"] = SelfSk, ["selfPk"] = "1111111111111111", ["partnerPk"] = "2222222222222222",
            ["expiresAtUnixMs"] = now.AddSeconds(9).ToUnixTimeMilliseconds(),
            ["relay"] = new JsonObject { ["roomId"] = 42, ["sk"] = SelfSk, ["grant"] = grant.Grant },
        };
        async Task<RelayGrantInfo?> Fetch(JsonNode? lease, HttpStatusCode status = HttpStatusCode.OK)
        {
            var json = new JsonObject { ["inRoom"] = false, ["pairTransport"] = lease?.DeepClone() }.ToJsonString();
            var response = await new CurrentRoomClient(new Reply(json, status)).FetchWithRelayAsync("http://mm.example/match", "test-secret", 1, default);
            return response.Relay;
        }
        Assert.Equal(LeaseId, (await Fetch(pair))!.PairTransport!.LeaseId);
        Assert.Null(await Fetch(null));                       // legacy server: no inferred grace period
        Assert.Null(await Fetch(pair, HttpStatusCode.Forbidden));
        pair["v"] = 2;
        Assert.Null(await Fetch(pair));
        pair["v"] = 1; pair["state"] = "solo";
        Assert.Null(await Fetch(pair));
        pair["state"] = "queued"; pair["selfSk"] = PartnerSk;
        Assert.Null(await Fetch(pair));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required TestClient Client { get; init; }
        public required long Card { get; init; }
        public required string Folder { get; init; }
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        public CurrentRoomWatch Watch => Client.Rt.Parity.Room;
        public RoomAnswer Answer { get; set; } = RoomAnswer.InRoom;
        public RoomSnap? Room { get; set; }
        public RelayGrantInfo? Grant { get; set; }
        public required RelayGrantInfo Original { get; set; }
        public string SelfPk { get; init; } = "1111111111111111";
        public string PartnerPk { get; init; } = "2222222222222222";
        public string FilePath => Path.Combine(Folder, HookRelayGrant.FileName);
        public uint Pilot => Client.Rt.Server!.Context.Cards.FindById(Card)!.PilotId;

        public void SaveResult(uint room = 42, bool notify = true)
        {
            var ctx = Client.Rt.Server!.Context;
            var card = ctx.Cards.FindById(Card)!;
            var payload = CurrentRoomTests.Payload(Pilot, 9000, 9001, 9002, 1001, true, "LOCAL",
                new[] { ("REMOTE", 30u, 40u, 0f) }, room: room, played: (ulong)Now.ToUnixTimeSeconds());
            ctx.Cards.RecordResult(Card, card.Uid, "vsm-on", payload, Now, 2, true, "Server A", apply: null);
            Watch.ShareOverride = (_, _, _) => { };
            Watch.ReportsOverride = (_, _) => Array.Empty<SharedReport>();
            if (notify) Watch.ResultSaved(Card);
            else Watch.ShareResult(Card);
        }

        public void EmptyCheck(bool? found = false, int udp = 1, uint? pilot = null) =>
            Client.Rt.Server!.Context.Game.PreBattle.Note(
                new(Now, pilot ?? Pilot, 0, 0, 0, Array.Empty<PreBattleStore.Peer>(), udp) { FoundPlayer = found });

        public static async Task<Fixture> Start()
        {
            var (c, _) = await ParityWebTests.Start();
            var folder = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
            File.AppendAllText(Path.Combine(folder, "config.ini"), "IpAddress=127.0.0.1\r\n");
            c.Rt.Games.Add(folder, "CAB1");
            var pilot = await ParityWebTests.CardIn(c, FakeCard.Make(987));
            var id = c.Rt.Server!.Context.Cards.FindByPilot(pilot)!.CardId;
            var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var f = new Fixture { Client = c, Card = id, Folder = folder, Now = now, Original = new(42, SelfSk, Text(now.AddMinutes(10).ToUnixTimeSeconds())) };
            var pair = CurrentRoomTests.Snap(42, ("self", f.SelfPk), ("partner", f.PartnerPk));
            f.Room = pair with
            {
                Seats = pair.Seats.Select((s, i) => s with { Sk = i == 0 ? SelfSk : PartnerSk }).ToList(),
            };
            f.Grant = f.Original;
            f.Watch.Now = () => f.Now;
            f.Watch.FetchOverride = (_, _, _) => Task.FromResult<(RoomAnswer, RoomSnap?)>((f.Answer, f.Room));
            f.Watch.RelayOverride = _ => f.Grant;
            await f.Poll();
            Assert.Equal(f.Original.Grant, File.ReadAllText(f.FilePath));
            return f;
        }

        public RelayGrantInfo Queued() => Original with
        {
            Grant = string.Join('\n', Original.Grant.Split('\n').Select(l => l.StartsWith("expires=", StringComparison.Ordinal)
                ? "expires=" + Now.AddSeconds(9).ToUnixTimeSeconds() : l)),
            PairTransport = new(LeaseId, SelfPk, PartnerPk, Now.AddSeconds(9).ToUnixTimeMilliseconds()),
        };
        public void Queue()
        {
            Answer = RoomAnswer.NotInRoom; Room = null; Grant = Queued();
        }
        public Task Poll() => Watch.PollOnceAsync(default);
        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    [Fact]
    public async Task Completed_pair_hands_off_to_fresh_lease_without_deleting_the_grant()
    {
        await using var f = await Fixture.Start();
        f.SaveResult(notify: false);
        f.Now = f.Now.AddSeconds(1);
        f.EmptyCheck();
        f.Queue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<(RoomAnswer, RoomSnap?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Watch.FetchOverride = (_, _, ct) => { entered.SetResult(); return reply.Task.WaitAsync(ct); };
        var poll = f.Poll();
        await entered.Task;
        var presentDuringFetch = File.Exists(f.FilePath);
        var liveDuringFetch = f.Watch.Cards().Single().Room.Live;
        reply.SetResult((f.Answer, f.Room));
        await poll;
        Assert.True(presentDuringFetch);
        Assert.False(liveDuringFetch);
        Assert.Equal(f.Grant!.Grant, File.ReadAllText(f.FilePath));
        Assert.False(f.Watch.Cards().Single().Room.Live);
        f.Now = f.Now.AddSeconds(5);
        f.Queue();
        f.Watch.FetchOverride = (_, _, _) => Task.FromResult<(RoomAnswer, RoomSnap?)>((f.Answer, f.Room));
        await f.Poll();
        Assert.Equal(f.Grant!.Grant, File.ReadAllText(f.FilePath));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-partner")]
    [InlineData("wrong-room")]
    [InlineData("expired")]
    [InlineData("failed")]
    [InlineData("stale-room")]
    public async Task Completed_pair_without_fresh_authorization_releases_transport(string reason)
    {
        await using var f = await Fixture.Start();
        var originalRoom = f.Room;
        f.SaveResult(notify: false);
        f.Now = f.Now.AddSeconds(1);
        f.EmptyCheck();
        f.Queue();
        if (reason == "missing") f.Grant = null;
        if (reason == "wrong-partner") f.Grant = f.Grant! with { PairTransport = f.Grant.PairTransport! with { PartnerPk = "3333333333333333" } };
        if (reason == "wrong-room") f.Grant = f.Grant! with { RoomId = 43 };
        if (reason == "expired") f.Grant = f.Grant! with { Grant = Text(f.Now.ToUnixTimeSeconds()) };
        if (reason == "failed") f.Answer = RoomAnswer.Failed;
        if (reason == "stale-room") { f.Answer = RoomAnswer.InRoom; f.Room = originalRoom; f.Grant = f.Original; }
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
        Assert.False(f.Watch.Cards().Single().Room.Live);
        f.Queue();
        await f.Poll();
        Assert.False(File.Exists(f.FilePath)); // a rejected handoff cannot be restarted
    }

    [Theory]
    [InlineData("close")]
    [InlineData("cancel")]
    [InlineData("expire")]
    [InlineData("timeout")]
    public async Task Pending_completed_pair_never_survives_close_cancellation_expiry_or_timeout(string reason)
    {
        await using var f = await Fixture.Start();
        f.SaveResult(notify: false);
        f.Now = f.Now.AddSeconds(1);
        f.EmptyCheck();
        f.Queue();
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<(RoomAnswer, RoomSnap?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Watch.FetchOverride = (_, _, ct) => { entered.SetResult(); return reply.Task.WaitAsync(ct); };
        var poll = f.Watch.PollOnceAsync(cancel.Token);
        await entered.Task;
        if (reason == "close") f.Watch.CabClosed(new[] { f.Card });
        if (reason == "cancel") cancel.Cancel();
        if (reason == "expire") f.Now = f.Now.AddMinutes(11);
        if (reason != "timeout") reply.TrySetResult((f.Answer, f.Room));
        if (reason == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
        else await poll;
        reply.TrySetResult((f.Answer, f.Room));
        Assert.False(File.Exists(f.FilePath));
        f.Queue();
        f.Watch.FetchOverride = (_, _, _) => Task.FromResult<(RoomAnswer, RoomSnap?)>((f.Answer, f.Room));
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
    }

    [Fact]
    public async Task New_room_wins_over_an_older_pending_pair_handoff()
    {
        await using var f = await Fixture.Start();
        f.SaveResult(notify: false);
        f.Now = f.Now.AddSeconds(1);
        f.EmptyCheck();
        f.Queue();
        var oldLease = f.Grant;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<(RoomAnswer, RoomSnap?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Watch.FetchOverride = (_, _, ct) => { entered.SetResult(); return reply.Task.WaitAsync(ct); };
        var pending = f.Poll();
        await entered.Task;
        f.Answer = RoomAnswer.InRoom;
        f.Room = CurrentRoomTests.Snap(43, ("self", f.SelfPk), ("partner", f.PartnerPk)) with
        {
            Seats = CurrentRoomTests.Snap(43, ("self", f.SelfPk), ("partner", f.PartnerPk)).Seats
                .Select((s, i) => s with { Sk = i == 0 ? SelfSk : PartnerSk }).ToArray(),
        };
        var newGrant = f.Original with { RoomId = 43 };
        f.Grant = newGrant;
        f.Watch.FetchOverride = (_, _, _) => Task.FromResult<(RoomAnswer, RoomSnap?)>((f.Answer, f.Room));
        await f.Poll();
        f.Grant = oldLease;
        reply.SetResult((RoomAnswer.NotInRoom, null));
        await pending;
        Assert.Equal(newGrant.Grant, File.ReadAllText(f.FilePath));
        Assert.Equal(43u, f.Watch.Cards().Single().Room.Room!.RoomId);
        Assert.True(f.Watch.Cards().Single().Room.Live);
    }

    [Fact]
    public async Task Elapsed_round_time_does_not_consume_a_cards_handoff_deadline()
    {
        await using var f = await Fixture.Start();
        f.SaveResult(notify: false);
        f.Now = f.Now.AddSeconds(1);
        f.EmptyCheck();
        var roundStarted = f.Now;
        f.Now = f.Now.AddSeconds(5);
        f.Queue();
        var reads = 0;
        f.Watch.Now = () => reads++ == 0 ? roundStarted : f.Now;
        await f.Poll();
        Assert.Equal(f.Grant!.Grant, File.ReadAllText(f.FilePath));
        Assert.False(f.Watch.Cards().Single().Room.Live);
    }

    [Fact]
    public async Task Pending_expiry_runs_during_fetch_even_if_the_wall_clock_moves_back()
    {
        await using var f = await Fixture.Start();
        f.Original = f.Original with { Grant = Text(f.Now.AddSeconds(2).ToUnixTimeSeconds()) };
        f.Grant = f.Original;
        await f.Poll();
        f.SaveResult(notify: false);
        f.Now = f.Now.AddSeconds(1);
        f.EmptyCheck();
        f.Queue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<(RoomAnswer, RoomSnap?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Watch.FetchOverride = (_, _, ct) => { entered.SetResult(); return reply.Task.WaitAsync(ct); };
        var pending = f.Poll();
        await entered.Task;
        f.Now = f.Now.AddMinutes(-1);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (File.Exists(f.FilePath) && elapsed.Elapsed < TimeSpan.FromSeconds(2))
            await Task.Delay(10);
        var removedWhileBlocked = !File.Exists(f.FilePath) && !pending.IsCompleted;
        f.Grant = f.Original with { RoomId = 43, Grant = Text(f.Now.AddMinutes(10).ToUnixTimeSeconds()) };
        reply.SetResult((RoomAnswer.InRoom, CurrentRoomTests.Snap(43, ("self", f.SelfPk), ("partner", f.PartnerPk))));
        await pending;
        Assert.True(removedWhileBlocked);
        Assert.Equal(f.Grant.Grant, File.ReadAllText(f.FilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expiring_pending_transport_does_not_reject_an_independent_new_room(bool originalExpired)
    {
        await using var f = await Fixture.Start();
        f.SaveResult(notify: false);
        f.Now = f.Now.AddSeconds(1);
        f.EmptyCheck();
        f.Queue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<(RoomAnswer, RoomSnap?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Watch.FetchOverride = (_, _, ct) => { entered.SetResult(); return reply.Task.WaitAsync(ct); };
        var pending = f.Poll();
        await entered.Task;
        f.Now = originalExpired ? f.Now.AddMinutes(11) : f.Now.AddSeconds(4);
        f.Watch.UpdateRelayGrants();
        var removedAtDeadline = !File.Exists(f.FilePath);
        var next = CurrentRoomTests.Snap(43, ("self", f.SelfPk), ("partner", f.PartnerPk));
        f.Grant = f.Original with { RoomId = 43, Grant = Text(f.Now.AddMinutes(10).ToUnixTimeSeconds()) };
        reply.SetResult((RoomAnswer.InRoom, next));
        await pending;
        Assert.True(removedAtDeadline);
        Assert.Equal(f.Grant.Grant, File.ReadAllText(f.FilePath));
        Assert.True(f.Watch.Cards().Single().Room.Live);
        Assert.Equal(43u, f.Watch.Cards().Single().Room.Room!.RoomId);
    }

    [Fact]
    public async Task Saved_four_player_room_followed_by_empty_search_retires_stale_view_grant_and_overlay()
    {
        await using var f = await Fixture.Start();
        f.Room = f.Room! with { Seats = f.Room!.Seats.Concat(new[]
        {
            f.Room.Seats[0] with { Side = 2, Pk = "3333333333333333", Sk = "3333333333333333" },
            f.Room.Seats[0] with { Side = 2, Pk = "4444444444444444", Sk = "4444444444444444" },
        }).ToArray() };
        File.WriteAllText(Path.Combine(f.Folder, HookDllSettings.IniName), HookDllSettings.DefaultIni());
        f.Watch.Ipv6ReportOverride = (_, _, _) => { };
        await f.Poll();
        f.SaveResult();
        await f.Poll();
        Assert.True(File.Exists(f.FilePath)); // a saved result is not a leave
        f.Now = f.Now.AddSeconds(26); // leave, followed by an empty canceled-self check
        f.EmptyCheck();
        HookOverlayFeed.Write(f.Folder, HookOverlayFeed.Text(new[] { new HookOverlayRow("opp", "Opp 1", "REMOTE", 168) }, f.Now));
        await f.Poll(); // server still returns the same live four-player room and normal grant
        Assert.False(File.Exists(f.FilePath));
        Assert.False(File.Exists(Path.Combine(f.Folder, HookOverlayFeed.FileName)));
        Assert.False(f.Watch.Cards().Single().Room.Live);
        Assert.Equal("played", f.Watch.Cards().Single().Room.Room!.EndReason);
        var view = await f.Client.Get("api/room/current");
        Assert.Equal("searching", view["you"]!["state"]!.GetValue<string>());
        var old = Assert.Single(view["rooms"]!.AsArray())!;
        Assert.Equal("finished", old["state"]!.GetValue<string>());
        Assert.False(old["neverStarted"]!.GetValue<bool>());
        for (var i = 0; i < 40; i++)
        {
            f.Now = f.Now.AddSeconds(8);
            f.EmptyCheck();
            await f.Poll();
            Assert.False(File.Exists(f.FilePath));
            Assert.False(f.Watch.Cards().Single().Room.Live);
        }
        f.Queue(); // delayed authorization cannot resurrect that completed room
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
    }

    [Theory]
    [InlineData("no-result")]
    [InlineData("different-room")]
    [InlineData("old-check")]
    [InlineData("found-player")]
    [InlineData("missing-flag")]
    [InlineData("timeout")]
    public async Task Unproven_leave_never_retires_live_transport(string missing)
    {
        await using var f = await Fixture.Start();
        f.EmptyCheck();
        if (missing != "no-result") f.SaveResult(missing == "different-room" ? 41u : 42u);
        if (missing != "old-check")
        {
            f.Now = f.Now.AddSeconds(1);
            f.EmptyCheck(missing == "missing-flag" ? null : missing == "found-player", missing == "timeout" ? 3 : 1);
        }
        await f.Poll();
        Assert.True(File.Exists(f.FilePath));
        Assert.True(f.Watch.Cards().Single().Room.Live);
    }

    [Fact]
    public async Task Return_match_in_the_same_room_gets_its_transport_back_after_a_check_with_players()
    {
        await using var f = await Fixture.Start();
        f.SaveResult();
        f.Now = f.Now.AddSeconds(26);
        f.EmptyCheck();
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
        f.Now = f.Now.AddSeconds(5);
        f.Client.Rt.Server!.Context.Game.PreBattle.Note(
            new(f.Now, f.Pilot, 0, 0, 0, new[] { new PreBattleStore.Peer(9001, "", 0, 40, 0, 0) }, 0) { FoundPlayer = true });
        await f.Poll(); // the server still returns the same room: the return match is played there
        Assert.True(File.Exists(f.FilePath));
        Assert.True(f.Watch.Cards().Single().Room.Live);
        Assert.Null(ClientCurrentRoom.SearchingNow(f.Client.Rt, null));
    }

    [Fact]
    public async Task New_pair_room_supersedes_the_finished_room_and_its_queued_lease_still_renews()
    {
        await using var f = await Fixture.Start();
        f.SaveResult();
        f.Now = f.Now.AddSeconds(26);
        f.EmptyCheck();
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
        f.Original = f.Original with { RoomId = 43, Grant = f.Original.Grant.Replace("session=0123456789abcdef", "session=fedcba9876543210", StringComparison.Ordinal) };
        f.Grant = f.Original;
        f.Room = f.Room! with { RoomId = 43 };
        await f.Poll();
        Assert.Equal(f.Original.Grant, File.ReadAllText(f.FilePath));
        Assert.True(f.Watch.Cards().Single().Room.Live);
        Assert.Null(ClientCurrentRoom.SearchingNow(f.Client.Rt, null));
        for (var i = 0; i < 40; i++)
        {
            f.Now = f.Now.AddSeconds(8);
            f.Queue();
            await f.Poll();
            Assert.Equal(f.Grant!.Grant, File.ReadAllText(f.FilePath));
        }
    }

    [Fact]
    public async Task Empty_search_while_a_stale_live_reply_is_in_flight_cannot_restore_the_completed_room()
    {
        await using var f = await Fixture.Start();
        f.SaveResult();
        var pending = new TaskCompletionSource<(RoomAnswer, RoomSnap?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Watch.FetchOverride = (_, _, _) => { started.TrySetResult(); return pending.Task; };
        var poll = f.Poll();
        await started.Task;
        f.Now = f.Now.AddSeconds(26);
        f.EmptyCheck();
        pending.SetResult((RoomAnswer.InRoom, f.Room));
        await poll;
        Assert.False(File.Exists(f.FilePath));
        Assert.False(f.Watch.Cards().Single().Room.Live);
    }

    [Fact]
    public async Task Authorized_handoff_keeps_transport_without_keeping_the_room_live_and_outage_expires_it()
    {
        await using var f = await Fixture.Start();
        f.Queue();
        await f.Poll();
        Assert.Equal(f.Grant!.Grant, File.ReadAllText(f.FilePath));
        Assert.False(f.Watch.Cards().Single(c => c.CardId == f.Card).Room.Live);
        f.Now = f.Now.AddSeconds(10);
        f.Answer = RoomAnswer.Failed; f.Grant = null;
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
    }

    [Fact]
    public async Task Renewal_has_no_fixed_ceiling_while_the_server_keeps_authorizing_the_same_pair()
    {
        await using var f = await Fixture.Start();
        f.Queue(); await f.Poll();
        var start = f.Now;
        for (var i = 1; i <= 40; i++)                        // 320 s, well past the old 120-second cap
        {
            f.Now = start.AddSeconds(i * 8);
            f.Queue();
            await f.Poll();
            Assert.Equal(f.Grant!.Grant, File.ReadAllText(f.FilePath));
        }
    }

    [Fact]
    public async Task A_missed_check_lets_the_short_lease_run_out_and_the_same_lease_comes_back()
    {
        await using var f = await Fixture.Start();
        f.Queue(); await f.Poll();
        f.Now = f.Now.AddSeconds(12);                        // the 9-second lease ran out during a failed check
        f.Answer = RoomAnswer.Failed; f.Grant = null;
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
        f.Now = f.Now.AddSeconds(3);
        f.Queue(); await f.Poll();                           // the server still authorizes the same lease for the same pair
        Assert.Equal(f.Grant!.Grant, File.ReadAllText(f.FilePath));
        f.Now = f.Now.AddSeconds(5);
        f.Queue(); await f.Poll();
        Assert.True(File.Exists(f.FilePath));
    }

    [Theory]
    [InlineData("lease")]
    [InlineData("partner")]
    [InlineData("legacy")]
    public async Task After_the_short_lease_runs_out_only_the_same_authorized_pair_comes_back(string change)
    {
        await using var f = await Fixture.Start();
        f.Queue(); await f.Poll();
        f.Now = f.Now.AddSeconds(12);
        f.Answer = RoomAnswer.Failed; f.Grant = null;
        await f.Poll();
        f.Now = f.Now.AddSeconds(3);
        f.Queue();
        switch (change)
        {
            case "lease": f.Grant = f.Grant! with { PairTransport = f.Grant.PairTransport! with { LeaseId = "different-lease-0001" } }; break;
            case "partner": f.Grant = f.Grant! with { PairTransport = f.Grant.PairTransport! with { PartnerPk = "3333333333333333" } }; break;
            case "legacy": f.Grant = null; break;
        }
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
        f.Now = f.Now.AddSeconds(5);
        f.Queue(); await f.Poll();                           // the pair was forgotten: nothing comes back
        Assert.False(File.Exists(f.FilePath));
    }

    [Fact]
    public async Task A_lease_too_far_ahead_of_this_clock_is_refused_but_a_slightly_slow_clock_is_accepted()
    {
        await using var f = await Fixture.Start();
        f.Queue();
        f.Grant = f.Grant! with
        {
            Grant = Text(f.Now.AddSeconds(40).ToUnixTimeSeconds()),
            PairTransport = f.Grant.PairTransport! with { ExpiresAtUnixMs = f.Now.AddSeconds(40).ToUnixTimeMilliseconds() },
        };
        await f.Poll();
        Assert.True(File.Exists(f.FilePath));                // 30 s from the server, this PC's clock 10 s behind
        f.Now = f.Now.AddSeconds(5);
        f.Queue();
        f.Grant = f.Grant! with
        {
            Grant = Text(f.Now.AddSeconds(50).ToUnixTimeSeconds()),
            PairTransport = f.Grant.PairTransport! with { ExpiresAtUnixMs = f.Now.AddSeconds(50).ToUnixTimeMilliseconds() },
        };
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
    }

    [Fact]
    public async Task Original_authorization_expiry_and_issuer_change_cannot_be_bypassed_by_a_pair_lease()
    {
        await using var f = await Fixture.Start();
        f.Original = f.Original with { Grant = Text(f.Now.AddSeconds(6).ToUnixTimeSeconds()) };
        f.Grant = f.Original;
        await f.Poll();
        f.Queue(); await f.Poll();                           // 9-second queued grant cannot extend a 6-second original
        Assert.False(File.Exists(f.FilePath));

        f.Answer = RoomAnswer.InRoom;
        f.Room = CurrentRoomTests.Snap(42, ("self", f.SelfPk), ("partner", f.PartnerPk)) with
        {
            Seats = CurrentRoomTests.Snap(42, ("self", f.SelfPk), ("partner", f.PartnerPk)).Seats
                .Select((s, i) => s with { Sk = i == 0 ? SelfSk : PartnerSk }).ToList(),
        };
        f.Original = f.Original with { Grant = Text(f.Now.AddMinutes(10).ToUnixTimeSeconds()) };
        f.Grant = f.Original; await f.Poll();
        f.Queue(); await f.Poll();
        Assert.True(File.Exists(f.FilePath));
        f.Watch.FetchOverride = (_, _, _) =>
        {
            f.Client.Rt.Config.Config.Matchmaking.MatchUrl = "http://127.0.0.1:10/match";
            return Task.FromResult<(RoomAnswer, RoomSnap?)>((f.Answer, f.Room));
        };
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
    }

    [Theory]
    [InlineData("partner")]
    [InlineData("lease")]
    [InlineData("credentials")]
    [InlineData("long-expiry")]
    [InlineData("legacy")]
    [InlineData("refused")]
    [InlineData("unsupported")]
    public async Task Changed_pair_revocation_and_invalid_authorization_remove_the_grant(string change)
    {
        await using var f = await Fixture.Start();
        f.Queue(); await f.Poll();
        switch (change)
        {
            case "partner": f.Grant = f.Grant! with { PairTransport = f.Grant.PairTransport! with { PartnerPk = "3333333333333333" } }; break;
            case "lease": f.Grant = f.Grant! with { PairTransport = f.Grant.PairTransport! with { LeaseId = "different-lease-0001" } }; break;
            case "credentials": f.Grant = f.Grant! with { Grant = f.Grant.Grant.Replace("slot=0", "slot=1", StringComparison.Ordinal) }; break;
            case "long-expiry": f.Grant = f.Grant! with { Grant = f.Original.Grant }; break;
            case "legacy": f.Grant = null; break;
            case "refused": f.Answer = RoomAnswer.Refused; break;
            case "unsupported": f.Answer = RoomAnswer.Unsupported; break;
        }
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
        f.Queue(); await f.Poll();                           // a later lease cannot resurrect revoked credentials
        Assert.False(File.Exists(f.FilePath));
    }

    [Fact]
    public async Task Battle_grant_supersedes_the_pair_and_an_opponent_room_cannot_seed_a_pair_lease()
    {
        await using var f = await Fixture.Start();
        f.Queue(); await f.Poll();
        var battle = new RelayGrantInfo(43, SelfSk, f.Original.Grant.Replace("session=0123456789abcdef", "session=fedcba9876543210", StringComparison.Ordinal));
        var old = f.Watch.Cards().Single(c => c.CardId == f.Card).Room.Room!;
        f.Answer = RoomAnswer.InRoom;
        f.Room = CurrentRoomTests.Snap(43, ("self", f.SelfPk), ("partner", f.PartnerPk), ("foe", "3333333333333333")) with
        {
            Seats = new[]
            {
                old.Seats[0],
                old.Seats[1] with { Side = 2 },
            },
        };
        f.Grant = battle;
        await f.Poll();
        Assert.Equal(battle.Grant, File.ReadAllText(f.FilePath));
        f.Queue(); f.Grant = battle with { PairTransport = f.Queued().PairTransport };
        await f.Poll();
        Assert.False(File.Exists(f.FilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_the_cab_removes_the_lease_and_a_delayed_reply_cannot_restore_it(bool liveReply)
    {
        await using var f = await Fixture.Start();
        var oldRoom = f.Room;
        f.Queue(); await f.Poll();
        var pending = new TaskCompletionSource<(RoomAnswer, RoomSnap?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Watch.FetchOverride = (_, _, _) => { started.TrySetResult(); return pending.Task; };
        var poll = f.Poll();
        await started.Task;
        f.Watch.CabClosed(new[] { f.Card });
        Assert.False(File.Exists(f.FilePath));
        if (liveReply) f.Grant = f.Original;
        pending.SetResult(liveReply ? (RoomAnswer.InRoom, oldRoom) : (RoomAnswer.NotInRoom, null));
        await poll;
        Assert.False(File.Exists(f.FilePath));
    }
}
