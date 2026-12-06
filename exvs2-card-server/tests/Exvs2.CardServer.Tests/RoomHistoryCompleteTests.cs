using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06 room data] Match history keeps both sides of a cross-server match, labels rematches, filters
/// them, and the Client shares its own result (room keys and numbers only).</summary>
public class RoomHistoryCompleteTests
{
    private const uint Room = 3396861957, Played = 1795208781;
    private static readonly string[] Serials = { "SERIAL-AAAA-0001", "SERIAL-BBBB-0002", "SERIAL-CCCC-0003", "SERIAL-DDDD-0004" };
    private static readonly (string, uint, uint, float)[] Peers =
        { (Serials[0], 16u, 21u, 0f), (Serials[1], 30u, 40u, 0f), (Serials[2], 40u, 60u, 0f), (Serials[3], 41u, 60u, 0f) };

    [Fact]
    public async Task Rematches_are_labeled_and_filtered()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var ctx = c.Rt.Server!.Context;
        var a = await CurrentRoomTests.MakeCard(c, 601, "ALPHA");
        var at = DateTimeOffset.FromUnixTimeSeconds(Played);
        ctx.Cards.RecordResult(a.Id, a.Uid, "vsm-on", CurrentRoomTests.Payload(a.Pilot, 9003, 9001, 9002, 1001, true, Serials[0], Peers), at, 2, true, "Server A", apply: null);
        ctx.Cards.RecordResult(a.Id, a.Uid, "vsm-on", CurrentRoomTests.Payload(a.Pilot, 9003, 9001, 9002, 1001, false, Serials[0], Peers, played: Played + 300, revenge: 1), at.AddMinutes(5), 2, false, "Server A", apply: null);

        var all = await c.Get($"api/card/combat?cardId={a.Id}");
        var rows = all["history"]!.AsArray();
        Assert.Equal(2, rows.Count);
        Assert.Equal(1, all["rematches"]!.GetValue<int>());
        Assert.True(rows[0]!["rematch"]!.GetValue<bool>());     // newest first
        Assert.False(rows[1]!["rematch"]!.GetValue<bool>());
        var only = (await c.Get($"api/card/combat?cardId={a.Id}&rematch=only"))["history"]!.AsArray();
        Assert.Single(only);
        Assert.True(only[0]!["rematch"]!.GetValue<bool>());
        var first = (await c.Get($"api/card/combat?cardId={a.Id}&rematch=first"))["history"]!.AsArray();
        Assert.Single(first);
        Assert.False(first[0]!["rematch"]!.GetValue<bool>());
        // no replay folder: no link, never a guess
        Assert.Null(rows[0]!["replay"]);

        var play = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("cardplay.js")!);
        Assert.Contains("Rematch", play);
        Assert.Contains("/api/replays/download?folder=", play);
        var hist = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("history.js")!);
        Assert.Contains("q.set(\"rematch\"", hist);
    }

    [Fact]
    public async Task A_saved_result_is_shared_with_room_keys_only_and_the_others_reports_fill_the_summary()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var ctx = c.Rt.Server!.Context;
        var a = await CurrentRoomTests.MakeCard(c, 602, "ALPHA");
        var at = DateTimeOffset.UtcNow;
        var played = (ulong)at.ToUnixTimeSeconds();
        ctx.Cards.RecordResult(a.Id, a.Uid, "vsm-on", CurrentRoomTests.Payload(a.Pilot, 9003, 9001, 9002, 1001, true, Serials[0], Peers, played: played, battle: CurrentRoomTests.Winner), at, 2, true, "Server A", apply: null);
        c.Rt.Parity.Room.Snapshots.Note(new RoomSnap(Room, "free", true, "Server A", 5, new[]
        {
            new RoomSeat(1, false, false, "self", "Server A", "ALPHA", false, "NA", 5, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, a.Pilot), SeatKeys.Serial(Room, Serials[0])),
            new RoomSeat(1, false, false, "peer", "Server B", "MATE", false, "NA", 5, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, 9003), SeatKeys.Serial(Room, Serials[1])),
            new RoomSeat(2, false, false, "peer", "Server B", "PIERRE", false, "EU", 2, "wifi", "unstable", 0, 0, 0, SeatKeys.Pilot(Room, 9001), SeatKeys.Serial(Room, Serials[2])),
            new RoomSeat(2, false, false, "peer", "Server B", "QUINN", false, "EU", 3, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, 9002), SeatKeys.Serial(Room, Serials[3])),
        }), at);

        // the Client shares its own result when it is saved
        var sent = new List<(long Card, uint Room, SharedReport Report)>();
        c.Rt.Parity.Room.ShareOverride = (card, room, rep) => sent.Add((card, room, rep));
        c.Rt.Parity.Room.ResultSaved(a.Id);
        var (card, room, mine) = Assert.Single(sent);
        Assert.Equal(a.Id, card);
        Assert.Equal(Room, room);
        Assert.Equal(SeatKeys.Pilot(Room, a.Pilot), mine.Pk);
        Assert.Equal(SeatKeys.Serial(Room, Serials[0]), mine.Sk);
        var json = MatchShare.ToJson(mine).ToJsonString();
        foreach (var s in Serials) Assert.DoesNotContain(s, json);
        Assert.DoesNotContain("\"" + a.Pilot + "\"", json);
        Assert.Equal(3, mine.Links.Count);

        // the opponent's Client (another server) shares theirs; the matchmaker hands it back
        var theirs = MatchShare.Build(MatchNet.Decode(CurrentRoomTests.Payload(9001, 9002, a.Pilot, 9003, 2001, false, Serials[2], Peers, played: played, inputDelay: 7))!,
            SeatKeys.Serial(Room, Serials[2]), "Alyzeus", null);
        c.Rt.Parity.Room.ReportsOverride = (r, pk) => r == Room ? new[] { theirs } : null;
        await c.Rt.Parity.Room.FetchWantedReportsAsync(CancellationToken.None);
        Assert.Single(c.Rt.Parity.Room.SharedReports.ForRoom(Room));

        var fa = FakeCard.Make(602);
        await c.Post("api/card/login", new { accessCode = fa.AccessCode, chipId = fa.ChipId });
        var rid = (await c.Get("api/card/combat"))["history"]!.AsArray()[0]!["resultId"]!.GetValue<long>();
        var raw = await c.Http.GetStringAsync($"api/card/match/{rid}/net");
        foreach (var s in Serials) Assert.DoesNotContain(s, raw);
        var sum = JsonNode.Parse(raw)!["summary"]!;
        Assert.Equal(1, sum["sharedReports"]!.GetValue<int>());
        var pierre = sum["players"]!.AsArray().First(p => p!["name"]!.GetValue<string>() == "PIERRE")!;
        Assert.Equal(7, pierre["net"]!["inputDelay"]!.GetValue<int>());
        Assert.Equal("shared", pierre["battle"]!["source"]!.GetValue<string>());
        var me = sum["players"]!.AsArray().First(p => p!["you"]!.GetValue<bool>())!["key"]!.GetValue<string>();
        var pk = pierre["key"]!.GetValue<string>();
        var links = sum["links"]!.AsArray();
        Assert.Contains(links, l => l!["from"]!.GetValue<string>() == me && l["to"]!.GetValue<string>() == pk);
        Assert.Contains(links, l => l!["from"]!.GetValue<string>() == pk && l["to"]!.GetValue<string>() == me);
        // the suit name came along and is learned for pages without an image folder
        Assert.Equal("Alyzeus", SuitNames.Of(SuitNames.Learned(c.Rt.Config.DataDir), 2001));
    }
}
