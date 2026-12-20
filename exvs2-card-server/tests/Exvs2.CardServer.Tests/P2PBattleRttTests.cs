using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class P2PBattleRttTests
{
    private const uint Room = 42;
    private static readonly P2PPingCapability Capability = new(true, true, 10, 600, new[] { 80, 120, 160, 200 }, new[] { 30d, 45, 60 });
    private static string Snapshot(DateTimeOffset at, int phase = 4, string identity = "serial", bool recent = true, int samples = 20) =>
        JsonSerializer.Serialize(new
        {
            v = 1, pid = 123, ts = at.ToUnixTimeMilliseconds(), phase, serial = "LOCAL0001", peers = Array.Empty<object>(),
            lh = new
            {
                lv = 1, bat = 1, bst = at.AddSeconds(-1).ToUnixTimeMilliseconds(), fr = 100,
                peers = new[] { new Dictionary<string, object?>
                {
                    ["idq"] = identity, ["s"] = "PEER0001", ["seat"] = 2, ["rtt"] = 55,
                    ["rtt3"] = recent ? 50 : null, ["n"] = samples, ["h"] = "1234abcd",
                } },
            },
        });
    private static RoomSeat Seat(uint pilot, string serial) =>
        new(1, false, false, "peer", "Server", "Player", false, "NA", 4, "wired", "stable", 0, 0, 0,
            SeatKeys.Pilot(Room, pilot), SeatKeys.Serial(Room, serial));
    private static RoomSnap Snap(uint pilot) => new(Room, "mix", true, "Foreign host", 5,
        new[] { Seat(pilot, "LOCAL0001"), Seat(9000, "PEER0001") });

    [Fact]
    public void Avoidance_can_collect_RTT_independently_of_the_maximum_ping_gate()
    {
        var now = DateTimeOffset.UtcNow;
        var capability = Capability with { Enabled = false,
            AvoidLag = new(true, new[] { "off", "on" }, 290, "p50", 30, 60) };
        var snapshot = HookP2PRtt.Parse(Snapshot(now), null, now)!;
        Assert.Single(CurrentRoomWatch.MeasuredPeers(Snap(1), 1, snapshot, now.AddSeconds(-5), capability, null));
        Assert.Empty(CurrentRoomWatch.MeasuredPeers(Snap(1), 1, snapshot, now.AddSeconds(-5), capability with { PeerRtt = false }, null));
    }

    [Theory]
    [InlineData("serial", true, 1)]
    [InlineData("seat", true, 0)]
    [InlineData("none", true, 0)]
    [InlineData("serial", false, 0)]
    public void Reports_use_strict_serial_identity_and_a_provable_recent_sample_only(string identity, bool recent, int count)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var snapshot = HookP2PRtt.Parse(Snapshot(now, identity: identity, recent: recent), null, now)!;
        var measured = CurrentRoomWatch.MeasuredPeers(Snap(1), 1, snapshot, now.AddSeconds(-5), Capability, null);
        Assert.Equal(count, measured.Count);
        if (count == 0) return;
        var wire = Assert.Single(CurrentRoomWatch.PeerRttWire(measured, Capability, now.AddSeconds(5)));
        Assert.Equal(55, wire.P50Ms); // do not send the 3-second average as p50
        Assert.Equal(8d, wire.AgeSeconds); // elapsed 5 seconds + conservative sample-age bound 3
        Assert.Equal(SeatKeys.Serial(Room, "PEER0001"), wire.Sk);
        var text = JsonSerializer.Serialize(wire);
        foreach (var forbidden in new[] { "LOCAL0001", "PEER0001", "1234abcd", "seat", "serial" })
            Assert.DoesNotContain(forbidden, text);
        Assert.Empty(CurrentRoomWatch.PeerRttWire(measured, Capability, now.AddSeconds(601)));
    }

    [Fact]
    public void Wrong_room_session_missing_identity_low_samples_and_stale_battle_do_not_report()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var snapshot = HookP2PRtt.Parse(Snapshot(now), null, now)!;
        Assert.Empty(CurrentRoomWatch.MeasuredPeers(Snap(1), 2, snapshot, now.AddSeconds(-5), Capability, null));
        Assert.Empty(CurrentRoomWatch.MeasuredPeers(Snap(1), 1, snapshot, now, Capability, null));
        Assert.Empty(CurrentRoomWatch.MeasuredPeers(Snap(1), 1, snapshot with { Session = "000000000000000a" }, now.AddSeconds(-5), Capability, null));
        Assert.Empty(CurrentRoomWatch.MeasuredPeers(Snap(1), 1, snapshot, now.AddSeconds(-5), Capability with { Enabled = false }, null));
        Assert.Empty(CurrentRoomWatch.MeasuredPeers(Snap(1), 1,
            HookP2PRtt.Parse(Snapshot(now, samples: 9), null, now)!, now.AddSeconds(-5), Capability, null));
        var duplicate = Snap(1) with { Seats = Snap(1).Seats.Append(Seat(9001, "PEER0001")).ToArray() };
        Assert.Empty(CurrentRoomWatch.MeasuredPeers(duplicate, 1, snapshot, now.AddSeconds(-5), Capability, null));
        Assert.Null(HookP2PRtt.Parse(Snapshot(now.AddSeconds(-10)), null, now));
        Assert.Null(HookP2PRtt.Parse(Snapshot(now, phase: 5), null, now));
        var old = JsonNode.Parse(Snapshot(now))!;
        old.AsObject().Remove("lh");
        Assert.Null(HookP2PRtt.Parse(old.ToJsonString(), null, now));
    }

    [Theory]
    [InlineData(true, true, 1, "phase")]
    [InlineData(false, true, 0, "phase")]
    [InlineData(true, false, 0, "phase")]
    [InlineData(true, true, 1, "rejected")]
    [InlineData(true, true, 1, "failure")]
    [InlineData(true, true, 0, "source-changed")]
    [InlineData(false, true, 1, "avoid-only")]
    public async Task Watch_reports_once_after_phase_end_to_own_home_not_cross_server_host(bool enabled, bool peerRtt, int expected, string completion)
    {
        var (c, _) = await ParityWebTests.Start();
        await using var disposable = c;
        var card = await CurrentRoomTests.MakeCard(c, 580, "LOCAL");
        c.Rt.Parity.Here.Seen(card.Id);
        var folder = ParityFixtures.GameFolder(c.Dir, "CAB1");
        c.Rt.Games.Add(folder, "CAB1");
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var watch = c.Rt.Parity.Room;
        watch.Now = () => now;
        watch.FetchOverride = (_, _, _) => Task.FromResult((RoomAnswer.InRoom, (RoomSnap?)Snap(card.Pilot)));
        watch.PeerRttCapabilityOverride = (_, _) => Capability with { Enabled = enabled, PeerRtt = peerRtt,
            AvoidLag = completion == "avoid-only" ? new(true, new[] { "off", "on" }, 290, "p50", 30, 60) : null };
        var sent = new List<(string Url, uint Room, string Pk, IReadOnlyList<P2PPeerRtt> Peers)>();
        watch.PeerRttReportOverride = (url, room, pk, peers, _) =>
        { sent.Add((url, room, pk, peers)); return Task.FromResult(completion != "rejected"); };
        File.WriteAllText(Path.Combine(folder, HookLiveStats.FileName), Snapshot(now));
        await watch.PollOnceAsync(CancellationToken.None);
        Assert.Empty(sent);
        now = now.AddSeconds(2);
        File.WriteAllText(Path.Combine(folder, HookLiveStats.FileName), Snapshot(now, recent: false));
        await watch.PollOnceAsync(CancellationToken.None); // retain earlier recency evidence, do not invent a newer sample
        now = now.AddSeconds(3);
        if (completion == "failure")
            watch.FailedBattle(new(card.Pilot, Room, false, Array.Empty<uint>(), now));
        else
        {
            File.WriteAllText(Path.Combine(folder, HookLiveStats.FileName), Snapshot(now, phase: 5));
            watch.FetchOverride = (_, _, _) => Task.FromResult((RoomAnswer.NotInRoom, (RoomSnap?)null));
        }
        if (completion == "source-changed") c.Rt.Config.Config.Matchmaking.MatchUrl = "https://other.invalid/mms";
        await watch.PollOnceAsync(CancellationToken.None);
        await watch.PollOnceAsync(CancellationToken.None);
        Assert.Equal(expected, sent.Count);
        if (expected == 0) return;
        var item = Assert.Single(sent);
        Assert.Equal(c.Rt.Parity.PresenceTarget(card.Id)!.Value.Url, item.Url);
        Assert.DoesNotContain("Foreign", item.Url);
        Assert.Equal(Room, item.Room);
        Assert.Equal(SeatKeys.Pilot(Room, card.Pilot), item.Pk);
        Assert.Equal(8d, Assert.Single(item.Peers).AgeSeconds);
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Path, Body, Secret;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri!.AbsolutePath;
            Body = await request.Content!.ReadAsStringAsync(ct);
            Secret = request.Headers.GetValues("X-Tag-Secret").Single();
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"n\":1}", Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Report_wire_has_only_the_agreed_whitelisted_fields_and_existing_authentication()
    {
        using var capture = new Capture();
        var client = new CurrentRoomClient(capture);
        Assert.True(await client.ReportPeerRttAsync("https://home.invalid/mms", "test-secret", Room,
            "0123456789abcdef", new[] { new P2PPeerRtt("1123456789abcdef", 55, 20, 8) }, CancellationToken.None));
        Assert.Equal("/mms/tag/room/peer-rtt", capture.Path);
        Assert.Equal("test-secret", capture.Secret);
        var body = JsonNode.Parse(capture.Body!)!;
        Assert.Equal(new[] { "peers", "pk", "roomId", "v" }, body.AsObject().Select(p => p.Key).Order());
        Assert.Equal(new[] { "ageSeconds", "n", "p50Ms", "sk" }, body["peers"]![0]!.AsObject().Select(p => p.Key).Order());
    }
}
