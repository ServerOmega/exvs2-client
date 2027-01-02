using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Google.Protobuf;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-20 current room / post-match summary] The room view, the game's network report read back from the
/// result ledger, and the match-history summary.</summary>
public class CurrentRoomTests
{
    private const uint Room = 3396861957, Played = 1795208781;
    private static readonly string[] Serials = { "SERIAL-AAAA-0001", "SERIAL-BBBB-0002", "SERIAL-CCCC-0003", "SERIAL-DDDD-0004" };

    /// <summary>One cab's SaveVsmOnResult: partner + two foes, and a network report listing the OTHER cabs.</summary>
    internal static byte[] Payload(uint pilot, uint partner, uint foe1, uint foe2, uint suit, bool win, string mySerial, (string Serial, uint Rtt, uint Max, float Loss)[] peers,
        uint inputDelay = 4, uint stalls = 10, uint stallFrames = 20, bool withNet = true, uint room = Room, ulong played = Played, uint revenge = 0,
        Action<Request.Types.SaveVsmOnResult.Types.PlayResultGroup>? battle = null, uint partnerSuit = 0, uint foeSuit1 = 2001, uint foeSuit2 = 2002)
    {
        var res = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult.Types.PlayResultGroup
        {
            PlayedAt = played, WinFlag = win, RoomId = room, RevengeNum = revenge, MstMobileSuitId = suit, OnlineMatchingMode = OnlineMatchingMode.OmmFree,
        });
        res.Partner = ProtoRequired.Fill(new AdversaryManGroup { PilotId = partner, MstMobileSuitId = partnerSuit != 0 ? partnerSuit : suit + 1 });
        res.Foes.Add(ProtoRequired.Fill(new AdversaryManGroup { PilotId = foe1, MstMobileSuitId = foeSuit1 }));
        res.Foes.Add(ProtoRequired.Fill(new AdversaryManGroup { PilotId = foe2, MstMobileSuitId = foeSuit2 }));
        battle?.Invoke(res);
        var m = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult { PilotId = pilot, SessionId = "", ShuffleFlag = false, Result = res });
        if (withNet)
        {
            var n = ProtoRequired.Fill(new NetworkReport { BattlePadInputDelayFrame = inputDelay, BattleStartDelayFrame = 4, DelaySrcFlag = 0, TotalPosedNum = stalls, TotalPosedFrame = stallFrames });
            foreach (var p in peers.Where(p => p.Serial != mySerial))
                n.PcbData.Add(new NetworkReport.Types.NetworkReportPcbData { PcbSerial = p.Serial, LocId = "JPN0JPN1", Rtt = p.Rtt, MaxRtt = p.Max, PacketLostRate = p.Loss });
            m.NetworkReport = n;
        }
        else m.NetworkReport = new NetworkReport();
        return m.ToByteArray();
    }

    private static (string, uint, uint, float)[] Peers(params int[] spike) =>
        Serials.Select((s, i) => (s, 16u, spike.Contains(i) ? 565u : 21u, 0f)).ToArray();

    // ------------------------------------------------------------------ MatchNet (pure)

    [Fact]
    public void Seat_keys_match_the_matchmaker_hash()
    {
        // sha256("exvs2-seat-v1|p|42|7")[..16] — exvs2-lobbies Matchmaker.SeatPilotKey must give the same
        Assert.Equal("3eb99ba28e7628c8", SeatKeys.Pilot(42, 7));
        Assert.Equal("412520cc76725737", SeatKeys.Serial(42, "ABC123"));
    }

    [Fact]
    public void Four_cabs_here_every_serial_is_placed_by_elimination_and_no_serial_leaks()
    {
        // pilots 1+2 vs 3+4, all four cabs at this Client; cab 4 (serial D) had a 565 ms spike seen by 1 and 3
        var reports = new[]
        {
            MatchNet.Decode(Payload(1, 2, 3, 4, 1001, true, Serials[0], Peers(3)))!,
            MatchNet.Decode(Payload(2, 1, 3, 4, 1002, true, Serials[1], Peers()))!,
            MatchNet.Decode(Payload(3, 4, 1, 2, 1003, false, Serials[2], Peers(3)))!,
            MatchNet.Decode(Payload(4, 3, 1, 2, 1004, false, Serials[3], Peers(), stallFrames: 184, stalls: 59))!,
        };
        var names = new Dictionary<uint, string> { [1] = "ALPHA", [2] = "BRAVO", [3] = "CHARLIE", [4] = "DELTA" };
        var s = MatchNet.Summarize(reports[0], reports.Skip(1).ToList(), p => names.GetValueOrDefault(p), Array.Empty<MatchNet.SeatInfo>());

        Assert.True(s.HasNetwork);
        Assert.Equal(4, s.Reporters);
        Assert.Equal(4, s.Players.Count);
        Assert.All(s.Players, p => Assert.True(p.Here));
        Assert.Equal(new[] { "ALPHA", "BRAVO", "CHARLIE", "DELTA" }, s.Players.Select(p => p.Name));
        Assert.Equal(new[] { "yours", "yours", "theirs", "theirs" }, s.Players.Select(p => p.Team));
        Assert.Equal(12, s.Links.Count);
        Assert.DoesNotContain(s.Links, l => l.To.StartsWith("other-"));
        var delta = s.Players.Single(p => p.Name == "DELTA");
        Assert.Equal(565u, delta.WorstMaxRtt);
        Assert.Equal(184u, delta.Net!.StallFrames);
        Assert.Contains(s.Flags, f => f.Contains("Ping spike") && f.Contains("DELTA") && f.Contains("565 ms"));
        Assert.Contains(s.Flags, f => f.Contains("Stalls") && f.Contains("DELTA"));
        Assert.Equal(1001u, s.Players[0].SuitId);
        var json = JsonSerializer.Serialize(s);
        foreach (var serial in Serials) Assert.DoesNotContain(serial, json);
    }

    [Fact]
    public void One_cab_here_remote_peers_are_placed_with_the_room_views_serial_keys()
    {
        var me = MatchNet.Decode(Payload(1, 2, 3, 4, 1001, true, Serials[0], new[] { (Serials[1], 30u, 40u, 0f), (Serials[2], 90u, 400u, 0.05f), (Serials[3], 95u, 100u, 0f) }))!;
        var seats = new[]
        {
            new MatchNet.SeatInfo(SeatKeys.Pilot(Room, 2), SeatKeys.Serial(Room, Serials[1]), "PARTNER", false, "Server A", "NA", 5, "wired", "stable", "self"),
            new MatchNet.SeatInfo(SeatKeys.Pilot(Room, 3), SeatKeys.Serial(Room, Serials[2]), "FRENCHIE", false, "Server B", "EU", 2, "wifi", "unstable", "peer"),
            new MatchNet.SeatInfo(SeatKeys.Pilot(Room, 4), SeatKeys.Serial(Room, Serials[3]), "SECRET", true, "Server B", null, 3, "wired", "stable", "peer"),
        };
        var s = MatchNet.Summarize(me, Array.Empty<MatchNet.Report>(), p => p == 1 ? "ME" : null, seats);
        Assert.Equal(new[] { "ME", "PARTNER", "FRENCHIE", "Hidden player" }, s.Players.Select(p => p.Name));
        var fr = s.Players.Single(p => p.Name == "FRENCHIE");
        Assert.Equal("Server B", fr.Server);
        Assert.Equal(400u, fr.WorstMaxRtt);
        Assert.Equal(5.0, fr.WorstLossPercent);
        Assert.Null(fr.Net);   // only cabs here send their own delay / stalls
        Assert.Contains(s.Flags, f => f.StartsWith("Packet loss") && f.Contains("FRENCHIE") && f.Contains("5%"));
        Assert.DoesNotContain(s.Players, p => p.Name == "SECRET");
        Assert.All(s.Links, l => Assert.Equal("p1", l.From));
    }

    [Fact]
    public void Without_the_room_view_unplaced_peers_are_other_cabs()
    {
        var me = MatchNet.Decode(Payload(1, 2, 3, 4, 1001, true, Serials[0], Peers()))!;
        var s = MatchNet.Summarize(me, Array.Empty<MatchNet.Report>(), p => p == 1 ? "ME" : null, Array.Empty<MatchNet.SeatInfo>());
        Assert.Equal(new[] { "ME", "Teammate", "Opponent 1", "Opponent 2", "Other cab 1", "Other cab 2", "Other cab 3" }, s.Players.Select(p => p.Name));
        Assert.All(s.Links, l => Assert.StartsWith("other-", l.To));
    }

    [Fact]
    public void Old_result_without_a_network_report_says_no_network_data()
    {
        var me = MatchNet.Decode(Payload(1, 2, 3, 4, 1001, true, Serials[0], Peers(), withNet: false))!;
        Assert.Null(me.Net);
        var s = MatchNet.Summarize(me, Array.Empty<MatchNet.Report>(), _ => null, Array.Empty<MatchNet.SeatInfo>());
        Assert.False(s.HasNetwork);
        Assert.Equal("No network data", s.Note);
        Assert.Empty(s.Links);
        Assert.Null(MatchNet.Decode(new byte[] { 0xff, 0x01, 0x02 }));
    }

    /// <summary>[2026-11-20 battle stats] The 1:06 PM match's shape: winner here with the kills, one loser here, the other two
    /// saved on other Clients. Own numbers come from each player's own result; the others get only what the cabs here saw.</summary>
    internal static void Winner(Request.Types.SaveVsmOnResult.Types.PlayResultGroup r)
    {
        r.ResultScore = 37500; r.ResultOrder = 1; r.DownedNum = 0; r.GivenDamage = 1920; r.TakenDamage = 0; r.ComboGivenDamage = 222;
        r.BurstType = 1; r.VsElapsedTime = 196; r.ConsecutiveWin = 1; r.ObtainedBadgePoint = 80;
        r.NoDamageFlag = true; r.CompleteDownFlag = true; r.PerfectWinFlag = true; r.GreatWinFlag = true;
        r.ClassMatchResult = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult.Types.PlayResultGroup.Types.ClassMatchResult { ClassIdSolo = 1, ClassIdTeam = 2, BeforeRate = 1553.79f, AfterRate = 1565.68f, ObtainedRate = 11.88f });
        r.Foes[0].DownNum = 1; r.Foes[1].DownNum = 2; r.Foes[1].BurstType = 1; r.Partner.BurstType = 0;
    }
    internal static void Loser(Request.Types.SaveVsmOnResult.Types.PlayResultGroup r)
    {
        r.ResultScore = 3000; r.ResultOrder = 3; r.DownedNum = 1; r.TakenDamage = 680; r.OverlimitFlag = true; r.BurstType = 0; r.VsElapsedTime = 196; r.ObtainedBadgePoint = 39;
        r.ClassMatchResult = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult.Types.PlayResultGroup.Types.ClassMatchResult { ClassIdSolo = 1, ClassIdTeam = 2, BeforeRate = 1478.31f, AfterRate = 1473.67f, ObtainedRate = -4.64f });
    }

    [Fact]
    public void Battle_stats_come_from_each_players_own_result_and_others_only_get_what_the_cabs_here_saw()
    {
        // pilots 1 (here, winner) + 2 (other Client) vs 3 (here) + 4 (other Client)
        var win = MatchNet.Decode(Payload(1, 2, 3, 4, 305, true, Serials[0], Peers(), battle: Winner))!;
        var lose = MatchNet.Decode(Payload(3, 4, 1, 2, 243, false, Serials[2], Peers(), battle: Loser))!;
        var s = MatchNet.Summarize(win, new[] { lose }, p => p is 1 or 3 ? "P" + p : null, Array.Empty<MatchNet.SeatInfo>());
        Assert.True(s.HasBattle);
        Assert.Equal(196u, s.ElapsedSeconds);
        var me = s.Players[0].Battle!;
        Assert.Equal("saved", me.Source);
        Assert.True(me.Win);
        Assert.Equal(37500u, me.Score);
        Assert.Equal(1u, me.Rank);
        Assert.Equal(3u, me.Kills);          // foes' down_num in my own result
        Assert.Equal(0u, me.ShotDown);
        Assert.Equal(1920u, me.GivenDamage);
        Assert.Equal(222u, me.BestCombo);
        Assert.Equal(1u, me.BurstType);
        Assert.Equal(1553.79, me.RateBefore);
        Assert.Equal(11.88, me.RateChange);
        Assert.Equal(new[] { "Perfect win", "Great win", "No damage taken", "Complete down" }, me.Feats);
        Assert.False(me.Overlimit);
        Assert.Equal(0u, me.BurstUses);

        var p3 = s.Players.Single(p => p.Name == "P3").Battle!;
        Assert.Equal("saved", p3.Source);
        Assert.False(p3.Win);
        Assert.Equal(1u, p3.ShotDown);
        Assert.Equal(680u, p3.TakenDamage);
        Assert.True(p3.Overlimit);
        Assert.Equal(-4.64, p3.RateChange);

        // the partner and the other foe are saved on other Clients: no score, damage or rating invented for them
        var partner = s.Players[1].Battle!;
        Assert.Equal("seen", partner.Source);
        Assert.True(partner.Win);
        Assert.Null(partner.Score); Assert.Null(partner.GivenDamage); Assert.Null(partner.ShotDown); Assert.Null(partner.Kills); Assert.Null(partner.RateAfter);
        Assert.Equal(0u, partner.ShotDownByHere);   // P3 (here, other team) never shot them down
        var foe4 = s.Players.Single(p => p.Key == "p4").Battle!;
        Assert.Equal("seen", foe4.Source);
        Assert.False(foe4.Win);
        Assert.Equal(2u, foe4.ShotDownByHere);  // from P1's result
        Assert.Equal(1u, foe4.BurstType);
        Assert.Null(foe4.ShotDown);
    }

    [Fact]
    public void Old_results_without_battle_numbers_still_show_the_suit_and_the_win()
    {
        var me = MatchNet.Decode(Payload(1, 2, 3, 4, 1001, false, Serials[0], Peers(), withNet: false))!;
        var s = MatchNet.Summarize(me, Array.Empty<MatchNet.Report>(), _ => "ME", Array.Empty<MatchNet.SeatInfo>());
        var b = s.Players[0].Battle!;
        Assert.False(b.Win);
        Assert.Equal(0u, b.Score);
        Assert.Empty(b.Feats);
        Assert.Null(b.RateAfter);   // no class match result → no rating line
    }

    [Fact]
    public void Loss_rate_fraction_becomes_a_percent()
    {
        Assert.Equal(5.0, MatchNet.LossPercent(0.05f));
        Assert.Equal(0.0, MatchNet.LossPercent(0f));
        Assert.Equal(12.5, MatchNet.LossPercent(12.5f));
        Assert.Equal(100.0, MatchNet.LossPercent(500f));
    }

    // ------------------------------------------------------------------ room view parsing / snapshots

    [Fact]
    public void Room_reply_keeps_only_public_fields_and_hidden_players_lose_their_name()
    {
        var o = JsonNode.Parse("""
            {"inRoom":true,"room":{"roomId":77,"mode":"free","world":3,"ageSeconds":12.5,"crossServer":true,"hostServer":"Server A","ip":"1.2.3.4",
             "seats":[
              {"side":1,"you":true,"cpu":false,"home":"self","server":"Server A","name":"ALPHA","hidden":false,"region":"NA","bars":5,"connection":"wired","quality":"stable","favMsId":1001,"classId":2,"grade":3,"pk":"0123456789abcdef","sk":"fedcba9876543210","pilotId":1},
              {"side":1,"you":false,"cpu":false,"home":"peer","server":"Server B","name":"SHOULDNOTSHOW","hidden":true,"region":"EU","bars":9,"connection":"carrier-pigeon","quality":"great","favMsId":1002,"pk":"NOT-A-KEY"},
              {"side":2,"you":false,"cpu":true,"home":"cpu","name":"CPU NAME"}
             ]}}
            """)!.AsObject();
        var (answer, room) = CurrentRoomClient.Parse(o);
        Assert.Equal(RoomAnswer.InRoom, answer);
        Assert.NotNull(room);
        Assert.Equal(77u, room!.RoomId);
        Assert.True(room.CrossServer);
        Assert.Equal("ALPHA", room.Seats[0].Name);
        Assert.Equal("0123456789abcdef", room.Seats[0].Pk);
        var hid = room.Seats[1];
        Assert.True(hid.Hidden);
        Assert.Null(hid.Name);
        Assert.Null(hid.Region);
        Assert.Equal(0u, hid.FavMsId);
        Assert.Equal(5, hid.Bars);
        Assert.Equal("unknown", hid.Connection);
        Assert.Equal("unknown", hid.Quality);
        Assert.Null(hid.Pk);
        Assert.True(room.Seats[2].Cpu);
        Assert.Null(room.Seats[2].Name);
        var json = JsonSerializer.Serialize(room);
        Assert.DoesNotContain("1.2.3.4", json);
        Assert.DoesNotContain("SHOULDNOTSHOW", json);
        Assert.DoesNotContain("pilotId", json);

        Assert.Equal(RoomAnswer.NotInRoom, CurrentRoomClient.Parse(JsonNode.Parse("""{"inRoom":false}""")!.AsObject()).Item1);
        Assert.Equal(RoomAnswer.Failed, CurrentRoomClient.Parse(null).Item1);
    }

    [Fact]
    public void Snapshots_persist_and_keep_names_a_later_view_lost()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-snap-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var t0 = DateTimeOffset.FromUnixTimeSeconds(Played);
            var a = new RoomSnapshotStore(dir);
            var initial = Snap(Room, ("ALPHA", SeatKeys.Pilot(Room, 1)), ("BRAVO", SeatKeys.Pilot(Room, 2)));
            a.Note(initial with { Seats = initial.Seats.Select((s, i) => s with { RelaySlot = i, Relayed = true, PingMs = 88 }).ToList() }, t0);
            a.Note(Snap(Room, (null, SeatKeys.Pilot(Room, 1)), ("BRAVO", SeatKeys.Pilot(Room, 2))), t0.AddSeconds(30));
            var b = new RoomSnapshotStore(dir);
            var e = b.Find(Room, Played);
            Assert.NotNull(e);
            Assert.Equal("ALPHA", e!.Seats.Single(s => s.Pk == SeatKeys.Pilot(Room, 1)).Name);
            Assert.All(e.Seats, s => Assert.False(s.You));
            Assert.Equal(new int?[] { 0, 1 }, e.Seats.Select(s => s.RelaySlot));
            Assert.All(e.Seats, s => { Assert.Null(s.PingMs); Assert.False(s.Relayed); });
            var memo = new HookRoomMemo(t0, "own", "folder", null,
                new[] { new HookRoomLog.Fail(t0.LocalDateTime, new[] { 2 }, "silent") }, null);
            var (issues, unmatched) = ClientRoomIssues.LocalIssues(initial with { Seats = e.Seats }, new[] { memo });
            Assert.False(unmatched);
            Assert.Equal("silent", issues[SeatKeys.Pilot(Room, 2)]);
            Assert.Null(b.Find(Room + 1, Played));
            Assert.DoesNotContain("SERIAL", File.ReadAllText(Path.Combine(dir, "room-snapshots.json")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    internal static RoomSnap Snap(uint room, params (string? Name, string Pk)[] seats) =>
        new(room, "free", false, "Server A", 3, seats.Select((s, i) => new RoomSeat(i < 2 ? 1 : 2, i == 0, false, "self", "Server A", s.Name, false, "NA", 4, "wired", "stable", 1001, 0, 0, s.Pk, null)).ToList());

    // ------------------------------------------------------------------ web

    /// <summary>A card made the way a cab makes it (PreLoad + Register on the game port), then named.</summary>
    internal static async Task<(long Id, uint Pilot, string Uid)> MakeCard(TestClient c, int n, string name)
    {
        var ctx = c.Rt.Server!.Context;
        var f = FakeCard.Make(n);
        using var game = new HttpClient { BaseAddress = new Uri(c.Rt.WebUrl + "/") };
        var cab = new FakeCab();
        async Task<Response> Send(Request req)
        {
            using var content = new ByteArrayContent(MessageExtensions.ToByteArray(req));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-protobuf");
            var resp = await game.PostAsync("", content);
            resp.EnsureSuccessStatusCode();
            return Response.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync());
        }
        var pre = await Send(cab.PreLoad(f));
        await Send(cab.Register(f, pre.PreLoadCard.SessionId));
        var card = ctx.Cards.FindByUid(CardKeys.Derive(f.AccessCode, f.ChipId).Uid)!;
        card = ctx.Cards.Update(card.CardId, x => { x.User.PlayerName = name; x.Name = name; return true; });
        return (card.CardId, card.PilotId, card.Uid);
    }

    [Fact]
    public async Task Match_history_rows_open_the_post_match_summary_from_every_card_of_the_match()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var ctx = c.Rt.Server!.Context;
        var a = await MakeCard(c, 501, "ALPHA");
        var b = await MakeCard(c, 502, "BRAVO");
        var at = DateTimeOffset.FromUnixTimeSeconds(Played);
        // A and B on the same team at this Client, two remote opponents (pilots 9001 / 9002)
        var peers = new[] { (Serials[0], 16u, 21u, 0f), (Serials[1], 16u, 21u, 0f), (Serials[2], 40u, 600u, 0f), (Serials[3], 41u, 60u, 0.02f) };
        ctx.Cards.RecordResult(a.Id, a.Uid, "vsm-on", Payload(a.Pilot, b.Pilot, 9001, 9002, 1001, true, Serials[0], peers, battle: Winner), at, 2, true, "Server A", apply: null);
        ctx.Cards.RecordResult(b.Id, b.Uid, "vsm-on", Payload(b.Pilot, a.Pilot, 9001, 9002, 1002, true, Serials[1], peers, inputDelay: 6), at, 2, true, "Server A", apply: null);
        // an older online match without a network report
        ctx.Cards.RecordResult(a.Id, a.Uid, "vsm-on", Payload(a.Pilot, b.Pilot, 9001, 9002, 1001, false, Serials[0], peers, withNet: false, room: 5, played: Played - 3600), at.AddHours(-1), 2, false, "Server A", apply: null);
        // the room view remembered while the match was on (names for the remote players)
        c.Rt.Parity.Room.Snapshots.Note(new RoomSnap(Room, "free", true, "Server A", 5, new[]
        {
            new RoomSeat(1, false, false, "self", "Server A", "ALPHA", false, "NA", 5, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, a.Pilot), null),
            new RoomSeat(1, false, false, "self", "Server A", "BRAVO", false, "NA", 5, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, b.Pilot), null),
            new RoomSeat(2, false, false, "peer", "Server B", "PIERRE", false, "EU", 2, "wifi", "unstable", 0, 0, 0, SeatKeys.Pilot(Room, 9001), SeatKeys.Serial(Room, Serials[2])),
            new RoomSeat(2, false, false, "peer", "Server B", null, true, null, 3, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, 9002), SeatKeys.Serial(Room, Serials[3])),
        }), at);

        var fa = FakeCard.Make(501);
        await c.Post("api/card/login", new { accessCode = fa.AccessCode, chipId = fa.ChipId });
        var hist = (await c.Get("api/card/combat"))["history"]!.AsArray();
        Assert.Equal(2, hist.Count);
        Assert.True(hist[0]!["online"]!.GetValue<bool>());
        Assert.True(hist[0]!["hasNet"]!.GetValue<bool>());
        Assert.False(hist[1]!["hasNet"]!.GetValue<bool>());

        var id = hist[0]!["resultId"]!.GetValue<long>();
        var raw = await c.Http.GetStringAsync($"api/card/match/{id}/net");
        foreach (var s in Serials) Assert.DoesNotContain(s, raw);
        Assert.DoesNotContain(a.Pilot.ToString(), raw);
        var sum = JsonNode.Parse(raw)!["summary"]!;
        Assert.True(sum["hasNetwork"]!.GetValue<bool>());
        Assert.Equal(2, sum["reporters"]!.GetValue<int>());
        var players = sum["players"]!.AsArray();
        Assert.Equal(new[] { "ALPHA", "BRAVO", "PIERRE", "Hidden player" }, players.Select(p => p!["name"]!.GetValue<string>()));
        Assert.True(players[0]!["you"]!.GetValue<bool>());
        Assert.True(players[1]!["here"]!.GetValue<bool>());
        Assert.Equal(6, players[1]!["net"]!["inputDelay"]!.GetValue<int>());
        Assert.Equal(600, players[2]!["worstMaxRtt"]!.GetValue<int>());
        Assert.Equal("MS #1001", players[0]!["suitName"]!.GetValue<string>());
        Assert.Contains(sum["flags"]!.AsArray(), f => f!.GetValue<string>().Contains("PIERRE") && f.GetValue<string>().Contains("600 ms"));
        // [2026-12-13 lag waits] a different input delay per cab is information (each cab picks its own), not a warning
        Assert.DoesNotContain(sum["flags"]!.AsArray(), f => f!.GetValue<string>().Contains("delay", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(sum["info"]!.AsArray(), f => f!.GetValue<string>().Contains("Input delay by cab"));
        // [battle stats] A's own numbers; the remote foes are marked "seen" with only what the cabs here saw
        Assert.True(sum["hasBattle"]!.GetValue<bool>());
        Assert.Equal(196, sum["elapsedSeconds"]!.GetValue<int>());
        var ab = players[0]!["battle"]!;
        Assert.Equal("saved", ab["source"]!.GetValue<string>());
        Assert.Equal(37500, ab["score"]!.GetValue<int>());
        Assert.Equal(3, ab["kills"]!.GetValue<int>());
        Assert.Equal(1920, ab["givenDamage"]!.GetValue<int>());
        Assert.Equal(11.88, ab["rateChange"]!.GetValue<double>());
        var pierre = players[2]!["battle"]!;
        Assert.Equal("seen", pierre["source"]!.GetValue<string>());
        Assert.False(pierre["win"]!.GetValue<bool>());
        Assert.Equal(1, pierre["shotDownByHere"]!.GetValue<int>());
        Assert.Null(pierre["score"]);
        Assert.Null(pierre["givenDamage"]);

        var old = await c.Get($"api/card/match/{hist[1]!["resultId"]!.GetValue<long>()}/net");
        Assert.False(old["summary"]!["hasNetwork"]!.GetValue<bool>());
        Assert.Equal("No network data", old["summary"]!["note"]!.GetValue<string>());
        Assert.True(old["summary"]!["hasBattle"]!.GetValue<bool>());   // the old row still opens with its battle line
        Assert.False(old["summary"]!["players"]![0]!["battle"]!["win"]!.GetValue<bool>());

        // another card's row isn't yours
        var bRow = ctx.Db.Open();
        long bId;
        using (bRow) { using var cmd = bRow.CreateCommand(); cmd.CommandText = $"SELECT result_id FROM results WHERE card_id = {b.Id}"; bId = (long)cmd.ExecuteScalar()!; }
        var r404 = await c.Http.GetAsync($"api/card/match/{bId}/net");
        Assert.Equal(HttpStatusCode.NotFound, r404.StatusCode);
    }

    [Fact]
    public async Task Current_room_lists_the_seats_then_the_picked_suits_and_network_numbers_after_the_match()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var ctx = c.Rt.Server!.Context;
        var a = await MakeCard(c, 511, "ALPHA");
        var watch = c.Rt.Parity.Room;
        var now = DateTimeOffset.UtcNow;
        var snap = new RoomSnap(Room, "free", true, "Server A", 4, new[]
        {
            new RoomSeat(1, true, false, "self", "Server A", "ALPHA", false, "NA", 5, "wired", "stable", 1001, 2, 3, SeatKeys.Pilot(Room, a.Pilot), SeatKeys.Serial(Room, Serials[0])),
            new RoomSeat(1, false, false, "peer", "Server B", "MATE", false, "EU", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, 9000), SeatKeys.Serial(Room, Serials[1])),
            new RoomSeat(2, false, false, "peer", "Server B", "PIERRE", false, "EU", 1, "wifi", "unstable", 1500, 0, 0, SeatKeys.Pilot(Room, 9001), SeatKeys.Serial(Room, Serials[2])),
            new RoomSeat(2, false, false, "peer", "Server B", null, true, null, 3, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, 9002), SeatKeys.Serial(Room, Serials[3])),
        });
        watch.Apply(a.Id, RoomAnswer.InRoom, snap, now);

        var lite = await c.Get("api/room/current?lite=1");
        Assert.True(lite["autoOpen"]!.GetValue<bool>());
        var lr = lite["rooms"]!.AsArray().Single()!;
        Assert.Equal("live", lr["state"]!.GetValue<string>());
        var key = lr["key"]!.GetValue<string>();
        Assert.DoesNotContain(Room.ToString(), lite.ToJsonString());
        Assert.Null(lr["seats"]);

        var full = await c.Get("api/room/current");
        var room = full["rooms"]!.AsArray().Single()!;
        Assert.Equal(key, room["key"]!.GetValue<string>());
        Assert.True(room["crossServer"]!.GetValue<bool>());
        var seats = room["seats"]!.AsArray();
        Assert.Equal(4, seats.Count);
        Assert.True(seats[0]!["here"]!.GetValue<bool>());
        // [2026-12-16] operator view (this PC): the local seat is here, not you. The Players page uses that so it does not highlight your own row.
        Assert.False(seats[0]!["you"]!.GetValue<bool>());
        Assert.False(seats[1]!["here"]!.GetValue<bool>());
        Assert.False(seats[1]!["you"]!.GetValue<bool>());
        Assert.Equal("ALPHA", seats[0]!["name"]!.GetValue<string>());
        Assert.Equal("Server B", seats[2]!["server"]!.GetValue<string>());
        Assert.Equal(1, seats[2]!["bars"]!.GetValue<int>());
        Assert.Equal("wifi", seats[2]!["connection"]!.GetValue<string>());
        Assert.Equal("MS #1500", seats[2]!["favName"]!.GetValue<string>());
        Assert.Equal(0, seats[2]!["suitId"]!.GetValue<int>());   // picked suit not known until the result
        Assert.True(seats[3]!["hidden"]!.GetValue<bool>());
        Assert.Null(seats[3]!["name"]);
        Assert.Null(room["summary"]);
        Assert.Equal(1, seats[0]!["team"]!.GetValue<int>());
        Assert.Equal(2, seats[2]!["team"]!.GetValue<int>());

        // the match ends: the result lands, then the matchmaker drops the room
        var peers = new[] { (Serials[0], 16u, 21u, 0f), (Serials[1], 30u, 35u, 0f), (Serials[2], 80u, 700u, 0.1f), (Serials[3], 41u, 60u, 0f) };
        // [2026-11-20] played just after the room was seen (a fixed time broke this test once the clock passed it)
        var playedNow = (ulong)now.AddSeconds(60).ToUnixTimeSeconds();
        ctx.Cards.RecordResult(a.Id, a.Uid, "vsm-on", Payload(a.Pilot, 9000, 9001, 9002, 1001, true, Serials[0], peers, played: playedNow, battle: Winner), DateTimeOffset.FromUnixTimeSeconds((long)playedNow), 2, true, "Server A", apply: null);
        watch.Apply(a.Id, RoomAnswer.NotInRoom, null, now.AddSeconds(5));

        full = await c.Get("api/room/current");
        room = full["rooms"]!.AsArray().Single()!;
        Assert.Equal("finished", room["state"]!.GetValue<string>());
        Assert.Equal(key, room["key"]!.GetValue<string>());
        seats = room["seats"]!.AsArray();
        Assert.Equal("MS #1001", seats[0]!["suitName"]!.GetValue<string>());
        Assert.Equal(2001, seats[2]!["suitId"]!.GetValue<int>());
        Assert.Equal(700, seats[2]!["worstMaxRtt"]!.GetValue<int>());
        Assert.Equal(10.0, seats[2]!["worstLossPercent"]!.GetValue<double>());
        Assert.Equal(4, seats[0]!["net"]!["inputDelay"]!.GetValue<int>());
        Assert.NotNull(room["summary"]);
        Assert.True(room["summary"]!["hasNetwork"]!.GetValue<bool>());
        Assert.Equal(37500, seats[0]!["battle"]!["score"]!.GetValue<int>());   // [battle stats] once the match is saved
        Assert.True(room["summary"]!["hasBattle"]!.GetValue<bool>());
        var text = full.ToJsonString();
        foreach (var s in Serials) Assert.DoesNotContain(s, text);
        Assert.DoesNotContain("\"pk\"", text);
        Assert.DoesNotContain("\"sk\"", text);
    }

    [Fact]
    public async Task Cross_server_pair_partner_in_here_gets_its_own_name_when_the_leaders_server_sent_none()
    {
        // 2026-11-22 cross-server 2v2: cab 3 (server B) led a pair with cab 1 (server A). The room lived on server B as
        // T[cab3, cab1]; server B had no presence for cab 1's card, so the seat came with no name / class / bars and
        // the page showed "Player". Server A answered "not in a room" for cab 1's card, so only cab 2's card saw the room.
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await MakeCard(c, 531, "AMURO");
        var b = await MakeCard(c, 532, "SERVER");
        c.Rt.Parity.Here.Seen(a.Id);
        c.Rt.Parity.Here.Seen(b.Id);
        var watch = c.Rt.Parity.Room;
        var snap = new RoomSnap(Room, "mix-match", true, "Server A", 4, new[]
        {
            new RoomSeat(0, false, false, "self", "Server A", "AMURO", false, "NA", 5, "wired", "unknown", 1, 1, 0, SeatKeys.Pilot(Room, a.Pilot), SeatKeys.Serial(Room, Serials[1])),
            new RoomSeat(0, false, false, "peer", "Server C", "KAMILLE", false, "NA", 2, "wired", "unknown", 19, 1, 0, SeatKeys.Pilot(Room, 9000), SeatKeys.Serial(Room, Serials[3])),
            new RoomSeat(1, false, false, "peer", "Server B", "SAYLA", false, "NA", 2, "wired", "unknown", 0, 1, 0, SeatKeys.Pilot(Room, 9001), SeatKeys.Serial(Room, Serials[2])),
            new RoomSeat(1, false, false, "peer", "Server B", null, false, null, 0, "unknown", "unknown", 0, 0, 0, SeatKeys.Pilot(Room, b.Pilot), SeatKeys.Serial(Room, Serials[0])),
        });
        watch.Apply(a.Id, RoomAnswer.InRoom, snap, DateTimeOffset.UtcNow);
        watch.Apply(b.Id, RoomAnswer.NotInRoom, null, DateTimeOffset.UtcNow);
        c.Rt.Parity.ConnStatus[b.Id] = new ConnReply(true, 0, null, 0, "wired", "unknown", "anyone", "none", 0, 0, 0, 0, 0) { Bars = 5 };

        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        var seats = room["seats"]!.AsArray();
        var partner = seats[3]!;
        Assert.True(partner["here"]!.GetValue<bool>());
        Assert.Equal("SERVER", partner["name"]!.GetValue<string>());
        Assert.Equal(5, partner["bars"]!.GetValue<int>());
        Assert.Equal("wired", partner["connection"]!.GetValue<string>());
        Assert.Equal("SAYLA", seats[2]!["name"]!.GetValue<string>());   // a remote seat is left as its server sent it
        Assert.Equal(2, seats[2]!["bars"]!.GetValue<int>());

        // the hide switch is gone: a leftover Set call does not strip the local name or connection
        c.Rt.Parity.Hidden.Set(b.Id, true);
        partner = (await c.Get("api/room/current"))["rooms"]![0]!["seats"]![3]!;
        Assert.Equal("SERVER", partner["name"]!.GetValue<string>());
        Assert.Equal(5, partner["bars"]!.GetValue<int>());
        Assert.Equal("wired", partner["connection"]!.GetValue<string>());
    }

    [Fact]
    public async Task Auto_open_is_a_setting_on_by_default_and_the_page_and_script_are_served()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        Assert.True((await c.Get("api/op/parity"))["roomAutoOpen"]!.GetValue<bool>());
        await c.Post("api/op/parity", new { roomAutoOpen = false });
        Assert.False((await c.Get("api/op/parity"))["roomAutoOpen"]!.GetValue<bool>());
        Assert.False(ParitySettings.Load(c.Data).RoomAutoOpen);
        Assert.False((await c.Get("api/room/current"))["autoOpen"]!.GetValue<bool>());

        var page = await c.Http.GetStringAsync("room");
        Assert.Contains("id=\"roomauto\"", page);
        Assert.Contains("/room.js", page);
        var js = await c.Http.GetStringAsync("room.js");
        Assert.Contains("/api/room/current", js);
        // [2026-11-22] Connection = bars + wired / Wi-Fi icon only: no Stable / Unstable / Unknown word anywhere
        Assert.DoesNotContain("Unstable", js);
        Assert.DoesNotContain("s.quality", js);
        var app = await c.Http.GetStringAsync("app.js");
        Assert.DoesNotContain("Connection unknown", app);
        Assert.DoesNotContain("Connection type unknown", app);
        Assert.Contains("if (!k) return null;", app);   // unknown type: no icon, just the bars
        var cardedit = await c.Http.GetStringAsync("cardedit.js");   // [2026-11-22] three match preferences
        Assert.Contains("v: \"wired-first\", t: \"Wired first, then Wi-Fi\"", cardedit);
        Assert.Contains("v: \"wired-strict\", t: \"Wired only, no Wi-Fi ever\"", cardedit);
        Assert.DoesNotContain("Wired or unknown", cardedit);
        Assert.DoesNotContain("v: \"wired-only\"", cardedit);
        var parity = await c.Http.GetStringAsync("parity.js");
        Assert.DoesNotContain("Link unknown", parity);
        Assert.DoesNotContain("r.quality", parity);
        Assert.Contains("function roomAutoOpenLoop()", app);
        Assert.Contains("midEdit()", app);
        Assert.Contains("roomToast(", app);
        Assert.Contains("markRoomSeen(", app);
        Assert.Contains("let primed = false", app);
        Assert.Contains("A cab here joined a match.", app);
        Assert.Contains("text: \"Open\"", app);
        Assert.Contains("roomAutoOpenLoop();", app);
        // start the loop before page init, so a slow page can't miss the transition
        Assert.True(app.IndexOf("roomAutoOpenLoop();", StringComparison.Ordinal) < app.IndexOf("pages[document.body.dataset.page]", StringComparison.Ordinal));
        var settings = await c.Http.GetStringAsync("settings");
        Assert.Contains("id=\"roomauto\"", settings);
        Assert.Contains("Open Current room when a match starts", settings);
        Assert.Contains("function battleView(", app);
        Assert.Contains("other Client", app);
        var card = await c.Http.GetStringAsync("cardplay.js");
        Assert.Contains("no network data", card);
        Assert.Contains("exvs2OpenNetSummary", card);
    }


    [Fact]
    public void Parse_keeps_live_ping_fields_and_drops_anything_else()
    {
        var (ans, room) = CurrentRoomClient.Parse(JsonNode.Parse("""
            {"inRoom":true,"room":{"roomId":42,"mode":"free","crossServer":false,"ageSeconds":3,"seats":[
              {"side":1,"you":true,"cpu":false,"home":"self","name":"ALPHA","hidden":false,"pk":"aaaaaaaaaaaaaaaa","sk":"bbbbbbbbbbbbbbbb","pingMs":42,"pingMaxMs":80,"pingSource":"game","serverRttMs":18,"secret":"NOPE","ip":"1.2.3.4"}
            ]}}
            """)!.AsObject());
        Assert.Equal(RoomAnswer.InRoom, ans);
        var s = room!.Seats.Single();
        Assert.Equal(42, s.PingMs);
        Assert.Equal(80, s.PingMaxMs);
        Assert.Equal("game", s.PingSource);
        Assert.Equal(18, s.ServerRttMs);
        var json = JsonSerializer.Serialize(s);
        Assert.DoesNotContain("NOPE", json);
        Assert.DoesNotContain("1.2.3.4", json);
    }

    [Fact]
    public async Task Current_room_live_ping_prefers_hook_game_rtt_and_falls_back_to_server()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await MakeCard(c, 521, "ALPHA");
        var watch = c.Rt.Parity.Room;
        var now = DateTimeOffset.UtcNow;
        var skA = SeatKeys.Serial(Room, Serials[0]);
        var skB = SeatKeys.Serial(Room, Serials[1]);
        var skC = SeatKeys.Serial(Room, Serials[2]);
        var snap = new RoomSnap(Room, "free", false, "Server A", 4, new[]
        {
            new RoomSeat(1, true, false, "self", "Server A", "ALPHA", false, "NA", 5, "wired", "stable", 1001, 2, 3, SeatKeys.Pilot(Room, a.Pilot), skA, null, null, null, 12),
            new RoomSeat(1, false, false, "peer", "Server B", "MATE", false, "EU", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(Room, 9000), skB, 55, 60, "game", 40),
            new RoomSeat(2, false, false, "peer", "Server B", "PIERRE", false, "EU", 1, "wifi", "unstable", 1500, 0, 0, SeatKeys.Pilot(Room, 9001), skC, null, null, null, 320),
            new RoomSeat(2, false, true, "cpu", null, null, false, null, 0, "unknown", "unknown", 0, 0, 0, null, null),
        });
        watch.Apply(a.Id, RoomAnswer.InRoom, snap, now);
        watch.HookPingsOverride = _ => new Dictionary<string, LivePing>
        {
            [skA] = new LivePing(0, 50, LivePingSource.Game),
            [skB] = new LivePing(48, 80, LivePingSource.Game),
        };

        var full = await c.Get("api/room/current");
        var text = full.ToJsonString();
        foreach (var s in Serials) Assert.DoesNotContain(s, text);
        Assert.DoesNotContain("\"sk\"", text);
        var seats = full["rooms"]!.AsArray().Single()!["seats"]!.AsArray();
        Assert.Equal(0, seats[0]!["pingMs"]!.GetValue<int>());
        Assert.Equal("game", seats[0]!["pingSource"]!.GetValue<string>());
        Assert.Equal(48, seats[1]!["pingMs"]!.GetValue<int>()); // hook wins over the matchmaker's 55
        Assert.Equal("game", seats[1]!["pingSource"]!.GetValue<string>());
        Assert.Equal(320, seats[2]!["pingMs"]!.GetValue<int>()); // no hook row: server fallback
        Assert.Equal("server", seats[2]!["pingSource"]!.GetValue<string>());
        Assert.True(seats[3]!["cpu"]!.GetValue<bool>());
        Assert.True(seats[3]!["pingMs"] is null || seats[3]!["pingMs"]!.GetValueKind() == System.Text.Json.JsonValueKind.Null);

        Assert.True(seats[0]!["liveNet"] is null || seats[0]!["liveNet"]!.GetValueKind() == System.Text.Json.JsonValueKind.Null); // no hook 1.3 data

        // [2026-11-22 netcode panel] hook 1.3 numbers per seat
        var net = new HookLiveNet(true, true, false, 8, 2, 8, 59.9f, 16.7f, 19.4f, 14, 4, 9.3f, 2);
        watch.HookNetOverride = _ => new Dictionary<string, SeatNetLive>
        {
            [skA] = new SeatNetLive(true, 8, 1, net, null, null, null, null, null, null, null, 0),
            [skC] = new SeatNetLive(false, null, null, null, 152, 171, 19, 0.6f, 0.4f, 21, 205, 1),
        };
        var full2 = await c.Get("api/room/current");
        var text2 = full2.ToJsonString();
        foreach (var s in Serials) Assert.DoesNotContain(s, text2);
        Assert.DoesNotContain(skA, text2); Assert.DoesNotContain(skC, text2);
        var seats2 = full2["rooms"]!.AsArray().Single()!["seats"]!.AsArray();
        var seatNet = seats2[0]!["liveNet"]!;
        Assert.True(seatNet["local"]!.GetValue<bool>());
        Assert.Equal(8, seatNet["delay"]!.GetValue<int>());
        Assert.Equal(14, seatNet["stallFrames"]!.GetValue<long>());
        Assert.Equal(59.9, seatNet["fps"]!.GetValue<double>(), 1);
        Assert.True(seatNet["pacer"]!.GetValue<bool>()); Assert.False(seatNet["smartDelay"]!.GetValue<bool>());
        Assert.Equal(2, seatNet["redundancy"]!.GetValue<int>());
        var lc = seats2[2]!["liveNet"]!;
        Assert.False(lc["local"]!.GetValue<bool>());
        Assert.Equal((152, 19), (lc["rttMs"]!.GetValue<int>(), lc["jitterMs"]!.GetValue<int>()));
        Assert.Equal(0.4, lc["inputLossPercent"]!.GetValue<double>(), 2);
        Assert.True(lc["delay"] is null || lc["delay"]!.GetValueKind() == System.Text.Json.JsonValueKind.Null); // not this Client's cab
        Assert.True(seats2[1]!["liveNet"] is null || seats2[1]!["liveNet"]!.GetValueKind() == System.Text.Json.JsonValueKind.Null);
        Assert.True(seats2[3]!["liveNet"] is null || seats2[3]!["liveNet"]!.GetValueKind() == System.Text.Json.JsonValueKind.Null); // CPU

        var js = await c.Http.GetStringAsync("room.js");
        Assert.Contains("Netcode (live)", js);
        Assert.Contains("liveNet", js);
        Assert.Contains("pingSource", js);
        Assert.Contains("once a second", js);
        Assert.Contains("? 1000 : 3000", js);
    }

    [Fact]
    public void Current_room_and_post_match_summary_show_suit_and_pilot_pictures_from_the_image_api()
    {
        var room = Encoding.UTF8.GetString(ClientWeb.Asset("room.js")!);
        var app = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        var play = Encoding.UTF8.GetString(ClientWeb.Asset("cardplay.js")!);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("parity.css")!);
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("room.html")!);
        Assert.Contains("exvs2SuitPics", room);
        Assert.Contains("fav: true", room);
        Assert.Contains("function gamePic(", app);
        Assert.Contains("/api/img/", app);
        Assert.Contains("mobile_suits/", app);
        Assert.Contains("pilots/", app);
        Assert.Contains("_0.webp", app);
        Assert.Contains("ms-pic-ph", app);
        Assert.Contains("error", app);
        Assert.Contains("suitPics(p.suitId, p.suitName", app);
        Assert.Contains("exvs2SuitPics", play);
        Assert.Contains(".ms-pair", css);
        Assert.Contains(".ms-pic-ph", css);
        Assert.Contains("/parity.css", html);
        // pictures stay on the existing image API; never a bundled art path
        Assert.DoesNotContain("/images/mobile_suits/", app);
        Assert.DoesNotContain("extracted/", app);
    }

    [Fact]
    public void Current_room_post_match_battle_table_fits_without_a_side_scroll_at_normal_widths()
    {
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("parity.css")!);
        var appCss = Encoding.UTF8.GetString(ClientWeb.Asset("app.css")!);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        // Current room is beside the 200px sidebar; 1680px uses the remaining space at 1920. The history dialog matches.
        Assert.Contains("body[data-page=room] main{max-width:min(1680px,100%);width:100%}", appCss);
        Assert.Contains(".netdlg { max-width: min(1680px, 96vw); width: min(1680px, 96vw);", css);
        Assert.Contains(".netsum .tbl th, .netsum .tbl td { padding: 4px 5px; white-space: nowrap; }", css);
        Assert.Contains(".netsum .tbl td.notes { white-space: normal;", css);
        Assert.Contains("overflow-wrap: anywhere", css);
        Assert.Contains(".netsum .tbl td.rating { white-space: normal;", css);
        Assert.Contains(".rate-line, .netsum .tbl td.rating .rate-delta { display: block; }", css);
        Assert.Contains("@media (max-width:1399px)", css);
        Assert.Contains("class: \"ratechg\"", js);
        Assert.Contains("cls: () => \"rating\"", js);
        Assert.Contains("cls: () => \"notes\"", js);
        // scroll box stays only as a narrow-window fallback
        Assert.Contains("el(\"div\", { class: \"battlesum\" }, el(\"div\", { class: \"scrollx\" }", js);
    }

    [Fact]
    public void In_match_room_cards_are_not_collapsed_by_the_vs_mobile_live_badge()
    {
        var skinsCss = Encoding.UTF8.GetString(ClientWeb.Asset("skins.css")!);
        var skinsJs = Encoding.UTF8.GetString(ClientWeb.Asset("skins.js")!);
        var room = Encoding.UTF8.GetString(ClientWeb.Asset("room.js")!);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("parity.css")!);
        // The header "LIVE" rings use a dedicated class. A bare ".live" would also shrink
        // section.card.room.live to a 52×52 grid and pile both rooms' tables on top of each other.
        Assert.Contains("class=\\\"sk-live\\\"", skinsJs);
        Assert.Contains(":root[data-skin=vsm] .sk-live{", skinsCss);
        Assert.DoesNotContain(":root[data-skin=vsm] .live{", skinsCss);
        Assert.DoesNotContain(":root[data-skin=vsm] .live ", skinsCss);
        // Room cards still mark in-match vs finished, stay in normal flow, and scroll wide tables inside the card.
        Assert.Contains("class: \"card room \" + (live ? \"live\" : \"done\")", room);
        Assert.Contains("el(\"div\", { class: \"scrollx\" }", room);
        Assert.Contains("#roomlist .card.room {", css);
        var card = css[css.IndexOf("#roomlist .card.room {", StringComparison.Ordinal)..];
        Assert.Contains("display: block;", card);
        Assert.Contains("height: auto;", card);
        Assert.Contains("width: auto;", card);
        Assert.Contains("#roomlist .card.room .scrollx { overflow-x: auto;", css);
    }

    [Fact]
    public void Portrait_helpers_skip_no_pilot_files_update_in_place_and_error_fallback_does_not_loop()
    {
        var app = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        var room = Encoding.UTF8.GetString(ClientWeb.Asset("room.js")!);
        Assert.Contains("function gamePicPath(", app);
        Assert.Contains("function hasPilotPortrait(", app);
        Assert.Contains("function setPicSrc(", app);
        Assert.Contains("function updateGamePic(", app);
        Assert.Contains("function updateSuitPics(", app);
        Assert.Contains("window.exvs2UpdateGamePic = updateGamePic", app);
        Assert.Contains("window.exvs2UpdateSuitPics = updateSuitPics", app);
        // a known suit with no Pilot name does not request pilots/{id}_0.webp
        Assert.Contains("if (suitNames && suitNames.has(n)) return false;", app);
        Assert.Contains("gamePic(\"pilot\", hasPilotPortrait(n) ? n : 0, pilot)", app);
        // onerror hides the img and leaves src alone (clearing src or pointing at a missing fallback re-fires error)
        Assert.Contains("img.dataset.failed = \"1\"", app);
        Assert.Contains("img.hidden = true;   // leave src as-is", app);
        Assert.DoesNotContain("img.src = ", app[app.IndexOf("function bindPicError(", StringComparison.Ordinal)..app.IndexOf("function setPicSrc(", StringComparison.Ordinal)]);
        Assert.DoesNotContain("img.removeAttribute(\"src\")", app);
        // same src is left in place
        Assert.Contains("if (cur === path)", app);
        Assert.Contains("return false;", app[app.IndexOf("function setPicSrc(", StringComparison.Ordinal)..]);
        // Current room: volatile poll fields do not rebuild the room (so portraits stay put)
        Assert.Contains("function stableKey(r)", room);
        Assert.Contains("delete s.pingMs; delete s.pingMaxMs; delete s.pingSource; delete s.liveNet; delete s.preRttMs;", room);
        Assert.Contains("if (key === last && patchVolatile(r)) return;", room);
        Assert.Contains("patchSeatRow(", room);
        // rows are patched in the order they are drawn (grouped by team), not the server's seat order
        Assert.Contains("const seats = seatsByTeam(room.seats);", room);
        Assert.Contains("const ordered = seatsByTeam(r.seats);", room);
        Assert.Contains("data-room-meta", room);
        Assert.Contains("window.exvs2RoomStableKey = stableKey", room);
        // Suit cell is not swapped on a volatile patch
        var patch = room[room.IndexOf("function patchSeatRow(", StringComparison.Ordinal)..];
        patch = patch[..patch.IndexOf("\n  function ", patch.IndexOf("{", StringComparison.Ordinal) + 1, StringComparison.Ordinal)];
        Assert.DoesNotContain("suit", patch);
        Assert.Contains("swapCol(tr, \"liveping\"", patch);
    }

    [Fact]
    public void Room_and_picture_scripts_pass_node_check_and_portrait_helpers_behave()
    {
        string? node = FindNode(); if (node is null) return;
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-pic-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var n in new[] { "app.js", "room.js" })
                File.WriteAllBytes(Path.Combine(dir, n), ClientWeb.Asset(n)!);
            foreach (var n in new[] { "app.js", "room.js" })
            {
                var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true };
                psi.ArgumentList.Add("--check");
                psi.ArgumentList.Add(Path.Combine(dir, n));
                using var pr = Process.Start(psi)!;
                var err = pr.StandardError.ReadToEnd() + pr.StandardOutput.ReadToEnd();
                Assert.True(pr.WaitForExit(20000), n + ": node --check timed out");
                Assert.True(pr.ExitCode == 0, $"{n}: node --check failed: {err}");
            }
            File.WriteAllText(Path.Combine(dir, "pic-test.js"), PicHelperTest);
            var run = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = dir };
            run.ArgumentList.Add(Path.Combine(dir, "pic-test.js"));
            using var p2 = Process.Start(run)!;
            var outp = p2.StandardOutput.ReadToEnd();
            var err2 = p2.StandardError.ReadToEnd();
            Assert.True(p2.WaitForExit(20000), "pic-test: node timed out");
            Assert.True(p2.ExitCode == 0, $"pic-test failed: {err2}{outp}");
            Assert.Contains("ok", outp);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var n in new[] { "node", "node.exe" })
                if (d.Length > 0 && File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    const string PicHelperTest = """
        const fs = require("fs"), vm = require("vm"), assert = require("assert");
        class El {
          constructor(tag) {
            this.tagName = String(tag).toUpperCase();
            this.children = []; this.attrs = {}; this.dataset = {}; this._listeners = {};
            this.hidden = false; this.className = ""; this.title = ""; this.alt = "";
            this.textContent = ""; this.parentNode = null;
          }
          setAttribute(k, v) { this.attrs[k] = String(v); if (k === "class") this.className = String(v); }
          getAttribute(k) { return Object.prototype.hasOwnProperty.call(this.attrs, k) ? this.attrs[k] : null; }
          addEventListener(t, f) { (this._listeners[t] || (this._listeners[t] = [])).push(f); }
          append(...ns) { for (const n of ns) { if (n && typeof n === "object") { n.parentNode = this; this.children.push(n); } } }
          prepend(n) { n.parentNode = this; this.children.unshift(n); }
          after(n) { const p = this.parentNode, i = p.children.indexOf(this); n.parentNode = p; p.children.splice(i + 1, 0, n); }
          remove() { if (this.parentNode) this.parentNode.children = this.parentNode.children.filter(c => c !== this); }
          querySelector(sel) { return this._all(sel)[0] || null; }
          querySelectorAll(sel) { return this._all(sel); }
          fire(t) { for (const f of this._listeners[t] || []) f(); }
          _all(sel) {
            const out = [];
            const walk = e => { for (const c of e.children) { if (El._match(c, sel)) out.push(c); walk(c); } };
            walk(this); return out;
          }
          static _match(c, sel) {
            if (sel === "img") return c.tagName === "IMG";
            if (sel.startsWith(".")) return (" " + (c.className || "") + " ").includes(" " + sel.slice(1) + " ");
            return false;
          }
        }
        function el(tag, attrs = {}, ...kids) {
          const e = new El(tag);
          for (const [k, v] of Object.entries(attrs)) {
            if (v == null || v === false) continue;
            if (k === "class") e.className = v; else if (k === "text") e.textContent = v; else if (k.startsWith("on")) e.addEventListener(k.slice(2), v); else e.setAttribute(k, v === true ? "" : v);
          }
          for (const k of kids.flat()) if (k != null) e.append(k instanceof El ? k : k);
          return e;
        }
        const g = { el, console, JSON, Math, Number, String, Map, Set, Object, Array, window: {}, document: { createElement: t => new El(t) } };
        g.window = g; g.globalThis = g;
        // provide the catalog maps the helpers close over, plus a no-op suitDisplay/suitPilotName/suitNames/suitPilots
        let suitNames = new Map([[1001, "Exia"], [1002, "Dynames"]]);
        let suitPilots = new Map([[1001, "Setsuna"]]); // 1002 is a known suit with no pilot
        g.suitNames = suitNames; g.suitPilots = suitPilots;
        const ctx = vm.createContext(g);
        vm.runInContext("var suitNames = globalThis.suitNames; var suitPilots = globalThis.suitPilots; function suitDisplay(id, name){ return suitNames.get(Number(id)) || name || ('MS #' + id); } function suitPilotName(id){ return suitPilots.get(Number(id)) || ''; }", ctx);
        const app = fs.readFileSync("app.js", "utf8");
        const start = app.indexOf("function gamePicPath(");
        const end = app.indexOf("function battleView(");
        vm.runInContext(app.slice(start, end), ctx, { filename: "app.js" });
        const path = vm.runInContext("gamePicPath", ctx);
        assert.strictEqual(path("suit", 1001), "/api/img/mobile_suits/1001.webp");
        assert.strictEqual(path("pilot", 1001), "/api/img/pilots/1001_0.webp");
        assert.strictEqual(path("pilot", 0), "");
        assert.strictEqual(path("pilot", -1), "");
        const has = vm.runInContext("hasPilotPortrait", ctx);
        assert.strictEqual(has(1001), true);
        assert.strictEqual(has(1002), false); // known suit, no Pilot name
        assert.strictEqual(has(0), false);
        assert.strictEqual(has(9999), true);  // unknown id: still try the file
        const wrap = vm.runInContext("gamePic('pilot', 0, '')", ctx);
        assert.ok(wrap.querySelector(".ms-pic-ph"), "no-pilot starts as a placeholder, no img request");
        assert.strictEqual(wrap.querySelector("img"), null);
        const p1 = vm.runInContext("gamePic('pilot', 1001, 'Setsuna')", ctx);
        const img = p1.querySelector("img");
        assert.strictEqual(img.getAttribute("src"), "/api/img/pilots/1001_0.webp");
        const set = vm.runInContext("setPicSrc", ctx);
        const changed = set(img, p1, "/api/img/pilots/1001_0.webp", "Setsuna");
        assert.strictEqual(changed, false, "same src must not be reassigned");
        assert.strictEqual(img.getAttribute("src"), "/api/img/pilots/1001_0.webp");
        img.fire("error");
        assert.strictEqual(img.dataset.failed, "1");
        assert.strictEqual(img.hidden, true);
        assert.strictEqual(img.getAttribute("src"), "/api/img/pilots/1001_0.webp", "error must not change src");
        const srcBefore = img.getAttribute("src");
        img.fire("error");
        img.fire("error");
        assert.strictEqual(img.getAttribute("src"), srcBefore);
        assert.strictEqual(p1.querySelectorAll(".ms-pic-ph").length, 1, "placeholder not duplicated");
        const again = set(img, p1, "/api/img/pilots/1001_0.webp", "Setsuna");
        assert.strictEqual(again, false, "failed + same src stays on the placeholder");
        assert.strictEqual(img.hidden, true);
        const room = fs.readFileSync("room.js", "utf8");
        const rs = room.indexOf("function stableKey(r)");
        const re = room.indexOf("function roomMetaText");
        vm.runInContext(room.slice(rs, re), ctx, { filename: "room.js" });
        const sk = vm.runInContext("stableKey", ctx);
        const a = { rooms: [{ key: "r1", state: "finished", ageSeconds: 10, seats: [{ name: "A", pingMs: 16, liveNet: { rttMs: 16 } }] }] };
        const b = { rooms: [{ key: "r1", state: "finished", ageSeconds: 13, seats: [{ name: "A", pingMs: 40, liveNet: { rttMs: 40 } }] }] };
        const c = { rooms: [{ key: "r1", state: "finished", ageSeconds: 13, seats: [{ name: "B", pingMs: 40, liveNet: { rttMs: 40 } }] }] };
        assert.strictEqual(sk(a), sk(b), "age and live ping must not change the stable key");
        assert.notStrictEqual(sk(a), sk(c), "a real seat change must change the key");
        const byTeam = vm.runInContext("seatsByTeam", ctx);
        // matchmaker order with the game's teams: the page draws team 1 (you + partner) first, so patching must too
        const seatsIn = [{ name: "You", team: 1 }, { name: "Foe A", team: 2 }, { name: "Partner", team: 1 }, { name: "Foe B", team: 2 }];
        assert.strictEqual(byTeam(seatsIn).map(s => s.name).join(","), "You,Partner,Foe A,Foe B");
        assert.strictEqual(byTeam(null).length, 0);
        const peerStart = room.indexOf("function peerLinkPanel(r)");
        const peerEnd = room.indexOf("\n  //", peerStart);
        vm.runInContext(room.slice(peerStart, peerEnd), ctx, { filename: "room.js" });
        const peerPanel = vm.runInContext("peerLinkPanel", ctx);
        const textOf = e => [e.textContent || "", ...e.children.map(textOf)].join(" ");
        const link = { observer:"LOCAL", player:"REMOTE", rttMs:52, jitterMs:4.5, lossPercent:0.25,
          waitedFrames:940, unrescuedFrames:900, rescuedFrames:40, late1Frame:900, late2Frames:30, late3PlusFrames:10,
          lateInputsAvailable:true, diagnosticsAvailable:true, recentUnrescuedFrames:40, recentSeconds:3,
          path:"punched", waitMapping:"corr", lagging:true };
        const health = textOf(peerPanel({state:"live",peerLinks:[link]}));
        assert.ok(health.includes("Your link to REMOTE is lagging (inputs late)"));
        assert.ok(health.includes("52 ms") && health.includes("940f") && health.includes("40f / 3s"));
        assert.ok(health.includes("Correlated"));
        const legacy = textOf(peerPanel({state:"live",peerLinks:[{...link,lagging:false,lateInputsAvailable:false,diagnosticsAvailable:false}]}));
        assert.ok(legacy.includes("Per-player late inputs: needs a newer hook"));
        assert.ok(!legacy.includes("the match may abort"));
        assert.strictEqual(peerPanel({state:"finished",peerLinks:[link]}),null);
        assert.strictEqual(peerPanel({state:"live",peerLinks:[]}), null);
        assert.strictEqual(sk({rooms:[{...a.rooms[0],peerLinks:[link]}]}),
          sk({rooms:[{...a.rooms[0],peerLinks:[{...link,waitedFrames:950,lagging:false}]}]}),
          "health counters and warnings must patch without recreating suit portraits");
        console.log("ok");
        """;


    // [2026-12-06 desync warning] the optional "sync" field of the hook's net block (waiting on the hook to write it)
    [Fact]
    public void Parse_reads_the_optional_sync_verdict_and_ignores_anything_else()
    {
        var now = DateTimeOffset.UtcNow;
        string File(string extra) =>
            $"{{\"v\":1,\"ts\":{now.ToUnixTimeMilliseconds()},\"pid\":1,\"phase\":4,\"delay\":9,\"stalls\":2,\"maxRtt\":50,\"serial\":\"TESTCAB0001\",\"peers\":[],\"net\":{{\"nv\":1,\"pacer\":1{extra}}}}}";
        Assert.Null(HookLiveStats.Parse(File(""), now)!.Net!.Sync);                          // today's hooks: not reported
        Assert.Equal(HookLiveNet.SyncOk, HookLiveStats.Parse(File(",\"sync\":1"), now)!.Net!.Sync);
        Assert.Equal(HookLiveNet.SyncCheck, HookLiveStats.Parse(File(",\"sync\":2"), now)!.Net!.Sync);
        Assert.Equal(HookLiveNet.SyncBad, HookLiveStats.Parse(File(",\"sync\":3"), now)!.Net!.Sync);
        Assert.Null(HookLiveStats.Parse(File(",\"sync\":0"), now)!.Net!.Sync);
        Assert.Null(HookLiveStats.Parse(File(",\"sync\":9"), now)!.Net!.Sync);
        Assert.Null(HookLiveStats.Parse(File(",\"sync\":\"bad\""), now)!.Net!.Sync);
    }

    [Fact]
    public void Desynced_is_true_only_for_a_cab_at_this_Client_that_reports_a_desync()
    {
        static SeatNetLive Seat(bool local, int? sync) => new(local, 8, 0,
            new HookLiveNet(true, true, true, 8, 2, 8, 60f, 16.7f, 17f, 0, 0, 0f, 2, null, sync), null, null, null, null, null, null, null, 0);
        Assert.False(HookLiveStats.Desynced(Array.Empty<SeatNetLive>()));
        Assert.False(HookLiveStats.Desynced(new[] { Seat(true, null) }));
        Assert.False(HookLiveStats.Desynced(new[] { Seat(true, HookLiveNet.SyncOk), Seat(true, HookLiveNet.SyncCheck) }));
        Assert.False(HookLiveStats.Desynced(new[] { Seat(false, HookLiveNet.SyncBad) }));          // not a cab at this Client
        Assert.False(HookLiveStats.Desynced(new[] { new SeatNetLive(true, 8, 0, null, null, null, null, null, null, null, null, 0) }));
        Assert.True(HookLiveStats.Desynced(new[] { Seat(true, HookLiveNet.SyncOk), Seat(true, HookLiveNet.SyncBad) }));
    }

    [Fact]
    public async Task Current_room_shows_the_desync_warning_only_while_a_local_cab_reports_one()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await MakeCard(c, 541, "ALPHA");
        var watch = c.Rt.Parity.Room;
        var now = DateTimeOffset.UtcNow;
        var skA = SeatKeys.Serial(Room, Serials[0]);
        var snap = new RoomSnap(Room, "free", false, "Server A", 4, new[]
        {
            new RoomSeat(1, true, false, "self", "Server A", "ALPHA", false, "NA", 5, "wired", "stable", 1001, 2, 3, SeatKeys.Pilot(Room, a.Pilot), skA, null, null, null, 12),
            new RoomSeat(1, false, true, "cpu", null, null, false, null, 0, "unknown", "unknown", 0, 0, 0, null, null),
            new RoomSeat(2, false, true, "cpu", null, null, false, null, 0, "unknown", "unknown", 0, 0, 0, null, null),
            new RoomSeat(2, false, true, "cpu", null, null, false, null, 0, "unknown", "unknown", 0, 0, 0, null, null),
        });
        watch.Apply(a.Id, RoomAnswer.InRoom, snap, now);
        watch.HookPingsOverride = _ => new Dictionary<string, LivePing>();
        void Net(int? sync) => watch.HookNetOverride = _ => sync is null ? new Dictionary<string, SeatNetLive>() : new Dictionary<string, SeatNetLive>
        {
            [skA] = new SeatNetLive(true, 8, 1, new HookLiveNet(true, true, false, 8, 2, 8, 59.9f, 16.7f, 19.4f, 14, 4, 9.3f, 2, null, sync == 0 ? null : sync), null, null, null, null, null, null, null, 0),
        };
        async Task<bool> Desync()
        {
            var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
            return room["desync"]!.GetValue<bool>();
        }

        Net(null); Assert.False(await Desync());                    // no hook data
        Net(0); Assert.False(await Desync());                       // hook does not report sync (every shipped hook today)
        Net(HookLiveNet.SyncOk); Assert.False(await Desync());
        Net(HookLiveNet.SyncCheck); Assert.False(await Desync());
        Net(HookLiveNet.SyncBad); Assert.True(await Desync());      // desync detected
        Net(HookLiveNet.SyncBad);
        var text = (await c.Get("api/room/current")).ToJsonString();
        foreach (var s in Serials) Assert.DoesNotContain(s, text);
        Assert.DoesNotContain(skA, text);
        Net(HookLiveNet.SyncOk); Assert.False(await Desync());      // the next match starts at ok: the warning clears
        Net(null); Assert.False(await Desync());                    // match over: no fresh in-battle file

        var js = await c.Http.GetStringAsync("room.js");
        Assert.Contains("data-room-desync", js);
        Assert.Contains("Your game fell out of sync with the other players. Finish or leave this match.", js);
        Assert.Contains("live && r.desync", js);                    // never on a finished room
    }

    [Fact]
    public void Desync_warning_text_is_one_plain_line_without_servers_addresses_or_netcode_internals()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("room.js")!);
        var line = js.Split('\n').Single(l => l.Contains("data-room-desync"));
        Assert.Contains("banner bad", line);
        Assert.Contains("room-sync-alert", line);
        Assert.DoesNotContain("<", line.Split("text:")[1]);
        var text = line.Split("text: \"")[1].Split('"')[0];
        Assert.Equal("Your game fell out of sync with the other players. Finish or leave this match.", text);
        foreach (var bad in new[] { "server", "IP", "hook", "frame", "hash", "rng", "ms" })
            Assert.DoesNotContain(bad, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Current_room_uses_one_pulsing_red_outline_for_the_desync_warning_and_a_disconnected_player()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("room.js")!);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("parity.css")!);
        // the same class wraps the warning and a seat the room already marked dropped (matchmaker or a failed-match report)
        Assert.Contains("class: \"banner bad room-sync-alert\"", js);
        Assert.Contains("s.dropped ? \"dropped room-sync-alert\"", js);
        Assert.Contains("toggle(\"room-sync-alert\", !!s.dropped || !!s.loadExit)", js);
        Assert.Contains("text: \"Disconnected\"", js);   // short label on the dropped row
        Assert.Contains("#roomlist .room-sync-alert", css);
        Assert.Contains("animation: room-sync-alert 1.8s ease-in-out infinite", css);
        Assert.Contains("@keyframes room-sync-alert", css);
        Assert.Contains("@media (prefers-reduced-motion: reduce)", css);
        var reduceAt = css.IndexOf("@media (prefers-reduced-motion: reduce)", StringComparison.Ordinal);
        var reduce = css.Substring(reduceAt, 280);
        Assert.Contains("#roomlist .room-sync-alert { animation: none; box-shadow: none; }", reduce);
        // no shine, sweep or tilt in the pulse itself
        var pulseAt = css.IndexOf("@keyframes room-sync-alert", StringComparison.Ordinal);
        var pulse = css.Substring(pulseAt, css.IndexOf("prefers-reduced-motion", pulseAt, StringComparison.Ordinal) - pulseAt);
        foreach (var bad in new[] { "shine", "sweep", "tilt", "skew", "rotate", "linear-gradient" })
            Assert.DoesNotContain(bad, pulse, StringComparison.OrdinalIgnoreCase);
        // match history keeps its own static first-drop outline (the pulse is only on Current room)
        Assert.Contains("tr.first-drop { outline: 2px solid var(--bad); outline-offset: -2px; }", css);
        var hist = Encoding.UTF8.GetString(ClientWeb.Asset("cardplay.js")!);
        Assert.DoesNotContain("room-sync-alert", hist);
    }

    // ------------------------------------------------------------------ [2026-12-10 room card clarity]

    /// <summary>A room that is over with no saved battle result and no dropped player: the page says "Match didn't start".</summary>
    [Fact]
    public async Task Room_card_says_the_match_didnt_start_when_a_finished_room_has_no_result()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await MakeCard(c, 521, "ALPHA");
        var watch = c.Rt.Parity.Room;
        var now = DateTimeOffset.UtcNow;
        watch.Apply(a.Id, RoomAnswer.InRoom, Snap(0x6B10_0001, ("ALPHA", SeatKeys.Pilot(0x6B10_0001, a.Pilot))), now);

        var room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Equal("live", room["state"]!.GetValue<string>());
        Assert.False(room["neverStarted"]!.GetValue<bool>());

        watch.Apply(a.Id, RoomAnswer.NotInRoom, null, now.AddSeconds(17));
        room = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Equal("finished", room["state"]!.GetValue<string>());
        Assert.Null(room["summary"]);
        Assert.True(room["neverStarted"]!.GetValue<bool>());
    }

    /// <summary>A finished room whose result was saved was played, so it stays "Finished".</summary>
    [Fact]
    public async Task Room_card_keeps_finished_when_the_match_was_saved()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var ctx = c.Rt.Server!.Context;
        var a = await MakeCard(c, 522, "ALPHA");
        var watch = c.Rt.Parity.Room;
        var now = DateTimeOffset.UtcNow;
        const uint room = 0x6B10_0002;
        watch.Apply(a.Id, RoomAnswer.InRoom, new RoomSnap(room, "free", false, "Server A", 4, new[]
        {
            new RoomSeat(1, true, false, "self", "Server A", "ALPHA", false, "NA", 5, "wired", "stable", 1001, 2, 3, SeatKeys.Pilot(room, a.Pilot), SeatKeys.Serial(room, Serials[0])),
            new RoomSeat(1, false, false, "peer", "Server A", "MATE", false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(room, 9000), SeatKeys.Serial(room, Serials[1])),
            new RoomSeat(2, false, false, "peer", "Server A", "PIERRE", false, "EU", 1, "wifi", "unstable", 1500, 0, 0, SeatKeys.Pilot(room, 9001), SeatKeys.Serial(room, Serials[2])),
            new RoomSeat(2, false, false, "peer", "Server A", "FOUR", false, "EU", 3, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(room, 9002), SeatKeys.Serial(room, Serials[3])),
        }), now);
        var peers = new[] { (Serials[0], 16u, 21u, 0f), (Serials[1], 30u, 35u, 0f), (Serials[2], 80u, 700u, 0.1f), (Serials[3], 41u, 60u, 0f) };
        var playedNow = (ulong)now.AddSeconds(60).ToUnixTimeSeconds();
        ctx.Cards.RecordResult(a.Id, a.Uid, "vsm-on", Payload(a.Pilot, 9000, 9001, 9002, 1001, true, Serials[0], peers, room: room, played: playedNow, battle: Winner), DateTimeOffset.FromUnixTimeSeconds((long)playedNow), 2, true, "Server A", apply: null);
        watch.Apply(a.Id, RoomAnswer.NotInRoom, null, now.AddSeconds(70));
        watch.InjectHookMemoForTest(room, new HookRoomMemo(now, SeatKeys.Serial(room, Serials[0]), "folder", null,
            new[] { new HookRoomLog.Fail(now.LocalDateTime, new[] { 2 }, "silent") }, null));

        var r = (await c.Get("api/room/current"))["rooms"]!.AsArray().Single()!;
        Assert.Equal("finished", r["state"]!.GetValue<string>());
        Assert.NotNull(r["summary"]);
        Assert.Null(r["failureDetails"]);
        Assert.False(r["neverStarted"]!.GetValue<bool>());

        Assert.False(ClientCurrentRoom.NeverStarted(live: false, ended: "drop", summary: null, droppedSeats: 0));
        Assert.False(ClientCurrentRoom.NeverStarted(live: false, ended: null, summary: null, droppedSeats: 1));
        Assert.False(ClientCurrentRoom.NeverStarted(live: true, ended: null, summary: null, droppedSeats: 0));
        Assert.True(ClientCurrentRoom.NeverStarted(live: false, ended: null, summary: null, droppedSeats: 0));
    }

    /// <summary>The line on top: "Searching" while a card in a cab here is searching (the presence reply has no queue count),
    /// nothing otherwise, and not while that card is in a live room.</summary>
    [Fact]
    public async Task Room_page_shows_searching_on_top_only_while_a_card_here_searches()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await MakeCard(c, 523, "ALPHA");
        var p = c.Rt.Parity;
        Assert.Null((await c.Get("api/room/current"))["you"]);

        p.Here.Seen(a.Id);
        p.ConnStatus[a.Id] = ConnReply.NoFilters;
        Assert.Null((await c.Get("api/room/current"))["you"]);

        p.ConnStatus[a.Id] = ConnReply.NoFilters with { Search = new ConnSearch(30, 0, 0, null) };
        var full = await c.Get("api/room/current");
        Assert.Equal("searching", full["you"]!["state"]!.GetValue<string>());
        Assert.Null(full["you"]!["waiting"]);

        var now = DateTimeOffset.UtcNow;
        p.Room.Apply(a.Id, RoomAnswer.InRoom, Snap(0x6B10_0003, ("ALPHA", SeatKeys.Pilot(0x6B10_0003, a.Pilot))), now);
        Assert.Null((await c.Get("api/room/current"))["you"]);
    }
}
