using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06 room data] Cross-server rooms: each Client shares its own players' numbers through the matchmaker,
/// so both sides see full stats and both link directions. Older Clients send nothing and the page falls back.</summary>
public class RoomSharedDataTests
{
    const uint Room = 4242;
    const ulong At = 1_780_000_000;

    static MatchNet.Battle B(uint score, uint given) =>
        new(score, 1, 1, given, 300, 180, 2, true, false, 1, 1, 150, 0, 0, null, null, null, false, false, false, false, false);

    // a cross-server 1v1: "you" (cab serial S-A) here, the foe (cab serial S-B) at another Client on another server
    static MatchNet.Report Mine() => new(11, Room, 0, At, true, 1001, null, new[] { new MatchNet.Man(22, false, 334, 2, 2) },
        new MatchNet.Net(3, 4, 0, 1, 7, new[] { new MatchNet.Peer("S-B", 60, 90, 0f) }), 3, false, B(5000, 640));
    static MatchNet.Report Theirs() => new(22, Room, 0, At, false, 334, null, new[] { new MatchNet.Man(11, false, 1001, 1, 1) },
        new MatchNet.Net(5, 6, 0, 3, 40, new[] { new MatchNet.Peer("S-A", 64, 120, 0.02f) }), 3, false, B(3100, 300));

    static IReadOnlyList<MatchNet.SeatInfo> Seats() => new[]
    {
        new MatchNet.SeatInfo(SeatKeys.Pilot(Room, 11), SeatKeys.Serial(Room, "S-A"), "ALPHA", false, "Home", "NA", 5, "wired", "stable", "self"),
        new MatchNet.SeatInfo(SeatKeys.Pilot(Room, 22), SeatKeys.Serial(Room, "S-B"), "BRAVO", false, "Other", "EU", 4, "wifi", "stable", "peer"),
    };

    static SharedReport TheirShare() => MatchShare.Build(Theirs(), SeatKeys.Serial(Room, "S-B"), "Alyzeus", null);

    [Fact]
    public void Shared_report_has_only_room_keys_and_numbers()
    {
        var json = MatchShare.ToJson(TheirShare()).ToJsonString();
        Assert.DoesNotContain("S-A", json);
        Assert.DoesNotContain("S-B", json);
        Assert.DoesNotContain("\"22\"", json);
        Assert.DoesNotContain("pilotId", json);
        var back = MatchShare.Parse(JsonNode.Parse(json));
        Assert.NotNull(back);
        Assert.Equal(SeatKeys.Pilot(Room, 22), back!.Pk);
        Assert.Equal(3100u, back.Battle!.Score);
        Assert.Single(back.Links);
        Assert.Equal(SeatKeys.Serial(Room, "S-A"), back.Links[0].ToSk);
    }

    [Fact]
    public void Cross_server_summary_shows_both_sides_and_both_link_directions()
    {
        var before = MatchNet.Summarize(Mine(), Array.Empty<MatchNet.Report>(), _ => null, Seats());
        Assert.Single(before.Links);
        var foeBefore = before.Players.Single(p => !p.You);
        Assert.Null(foeBefore.Net);
        Assert.NotEqual("shared", foeBefore.Battle?.Source);

        var s = MatchNet.Summarize(Mine(), Array.Empty<MatchNet.Report>(), _ => null, Seats(), new[] { TheirShare() });
        Assert.Equal(1, s.SharedReports);
        var me = s.Players.Single(p => p.You);
        var foe = s.Players.Single(p => !p.You);
        // both directions: my cab to theirs, and theirs to mine
        Assert.Equal(2, s.Links.Count);
        Assert.Contains(s.Links, l => l.From == me.Key && l.To == foe.Key);
        Assert.Contains(s.Links, l => l.From == foe.Key && l.To == me.Key && l.MaxRtt == 120);
        // their full battle and network numbers
        Assert.Equal("shared", foe.Battle!.Source);
        Assert.Equal(3100u, foe.Battle.Score);
        Assert.Equal(300u, foe.Battle.GivenDamage);
        Assert.Equal(180u, foe.Battle.BestCombo);
        Assert.True(foe.Battle.Overlimit);
        Assert.NotNull(foe.Net);
        Assert.Equal(5u, foe.Net!.InputDelay);
        Assert.Equal(6u, foe.Net.StartDelay);
        Assert.Equal(3u, foe.Net.Stalls);
        Assert.Equal("theirs", foe.Team);
        // my own numbers stay mine
        Assert.Equal("saved", me.Battle!.Source);
    }

    [Fact]
    public void A_report_from_another_match_in_the_room_is_ignored()
    {
        var other = TheirShare() with { Revenge = 1 };
        var s = MatchNet.Summarize(Mine(), Array.Empty<MatchNet.Report>(), _ => null, Seats(), new[] { other });
        Assert.Equal(0, s.SharedReports);
        Assert.Single(s.Links);
    }

    [Fact]
    public void A_saved_result_here_wins_over_a_shared_one()
    {
        var lie = TheirShare() with { Battle = new SharedBattle { Score = 99999 } };
        var s = MatchNet.Summarize(Mine(), new[] { Theirs() }, _ => null, Seats(), new[] { lie });
        var foe = s.Players.Single(p => !p.You);
        Assert.Equal("saved", foe.Battle!.Source);
        Assert.Equal(3100u, foe.Battle.Score);
    }

    [Fact]
    public void Room_view_seats_carry_shared_reports_and_live_numbers_for_their_own_key_only()
    {
        var pk = SeatKeys.Pilot(Room, 22);
        var sk = SeatKeys.Serial(Room, "S-B");
        var shared = MatchShare.ToJson(TheirShare());
        var wrong = MatchShare.ToJson(TheirShare() with { Pk = SeatKeys.Pilot(Room, 33) });
        var o = new JsonObject
        {
            ["inRoom"] = true,
            ["room"] = new JsonObject
            {
                ["roomId"] = Room, ["mode"] = "fes", ["crossServer"] = true,
                ["seats"] = new JsonArray(
                    new JsonObject { ["side"] = 1, ["home"] = "self", ["name"] = "ALPHA", ["pk"] = SeatKeys.Pilot(Room, 11), ["sk"] = SeatKeys.Serial(Room, "S-A"), ["shared"] = wrong },
                    new JsonObject { ["side"] = 2, ["home"] = "peer", ["name"] = "BRAVO", ["pk"] = pk, ["sk"] = sk, ["shared"] = shared,
                        ["live"] = new JsonObject { ["sk"] = sk, ["delay"] = 5, ["startDelay"] = 6, ["stallEvents"] = 2, ["stallFrames"] = 30 } }),
            },
        };
        var (answer, room) = CurrentRoomClient.Parse(o);
        Assert.Equal(RoomAnswer.InRoom, answer);
        Assert.Null(room!.Seats[0].Shared);
        Assert.NotNull(room.Seats[1].Shared);
        Assert.Equal(5, room.Seats[1].LiveShared!.Delay);
        Assert.Equal(30L, room.Seats[1].LiveShared!.StallFrames);
        Assert.Null(CurrentRoomClient.ParseLive(new JsonObject { ["sk"] = "0000000000000000", ["delay"] = 5 }, sk));
        // the snapshot file stays as before (shared numbers live in their own store)
        Assert.DoesNotContain("\"shared\"", JsonSerializer.Serialize(room));
    }

    [Fact]
    public void Shared_reports_are_kept_and_found_by_room()
    {
        var dir = Directory.CreateTempSubdirectory("rhc-shared-").FullName;
        try
        {
            var store = new SharedReportStore(dir);
            Assert.True(store.Note(Room, new[] { TheirShare() }, DateTimeOffset.UtcNow));
            Assert.False(store.Note(Room, new[] { TheirShare() }, DateTimeOffset.UtcNow));
            var again = new SharedReportStore(dir);
            Assert.Single(again.ForRoom(Room));
            Assert.Empty(again.ForRoom(Room + 1));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Own_cabs_send_their_live_delay_and_stalls()
    {
        var net = new Dictionary<string, SeatNetLive>
        {
            ["aaaaaaaaaaaaaaaa"] = new(true, 4, 2, null, 50, 70, 3, 0f, 0f, null, null, 1),
            ["bbbbbbbbbbbbbbbb"] = new(false, 6, 1, null, 50, 70, 3, 0f, 0f, null, null, 1),
        };
        var self = CurrentRoomWatch.SelfLive(net);
        Assert.Single(self);
        Assert.Equal("aaaaaaaaaaaaaaaa", self[0].Sk);
        Assert.Equal(4, self[0].Live.Delay);
    }

    [Fact]
    public void Suit_names_cover_every_id_without_an_image_folder()
    {
        var dir = Directory.CreateTempSubdirectory("rhc-suits-").FullName;
        try
        {
            Assert.Equal(1, SuitNames.Learn(dir, new[] { KeyValuePair.Create("334", "Alyzeus"), KeyValuePair.Create("335", "MS #335"), KeyValuePair.Create("x", "bad") }));
            Assert.Equal(0, SuitNames.Learn(dir, new[] { KeyValuePair.Create("334", "Other name") }));
            var names = SuitNames.Learned(dir);
            Assert.Equal("Alyzeus", SuitNames.Label(names, 334));
            Assert.Equal("MS #999", SuitNames.Label(names, 999));
            Assert.Equal("", SuitNames.Label(names, 0));
            var cat = SuitNames.ParseCatalog("\uFEFF[{\"Id\":334,\"Value\":\"Alyzeus\"},{\"Id\":0,\"Value\":\"x\"},{\"Id\":5,\"Value\":\"-\"},{\"Id\":6,\"Value\":\"<b>\"}]");
            Assert.Equal(2, cat.Count);
            Assert.Equal("Alyzeus", cat["334"]);
            Assert.Equal("b", cat["6"]);   // markup characters are dropped
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Bundled_suit_names_are_small_and_cover_the_catalog_without_any_image_folder()
    {
        var raw = ClientWeb.Asset("suit-names.json")!;
        Assert.InRange(raw.Length, 1000, 20_000);   // id and name only
        var json = System.Text.Encoding.UTF8.GetString(raw);
        Assert.DoesNotContain("Pilot", json);
        Assert.DoesNotContain("Series", json);
        var names = SuitNames.Bundled();
        Assert.True(names.Count > 250);
        Assert.Equal("TX-ff104 Alyzeus", SuitNames.Label(names, 334));
        Assert.Equal("MS #99999", SuitNames.Label(names, 99999));
        // the image folder's catalog, then the user's labels, win over the bundled list
        var dir = Directory.CreateTempSubdirectory("rhc-bundled-").FullName;
        try
        {
            SuitNames.Learn(dir, new[] { KeyValuePair.Create("334", "Learned name"), KeyValuePair.Create("99998", "Only learned") });
            var merged = new Dictionary<string, string>(SuitNames.Bundled(), StringComparer.Ordinal);
            foreach (var kv in SuitNames.Learned(dir)) merged[kv.Key] = kv.Value;
            Assert.Equal("Only learned", SuitNames.Label(merged, 99998));   // learned adds ids the list lacks
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Suit_names_endpoint_answers_with_the_bundled_list_when_no_image_folder_is_set()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var all = SuitNames.All(c.Rt);
        Assert.Equal("TX-ff104 Alyzeus", all["334"]);
    }

    [Fact]
    public void Pages_use_shared_data_and_plain_ping_labels()
    {
        var room = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("room.js")!);
        Assert.Contains("cab to cab", room);
        Assert.Contains("to their server", room);
        Assert.DoesNotContain("to matchmaker", room);
        Assert.Contains("Suit pictures need the game's image folder", room);
        var app = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("/api/suit-names", app);
        Assert.Contains("source === \"shared\"", app);
        Assert.DoesNotContain("Players at other Clients have only the ping their opponents here measured.", app);
    }
}
