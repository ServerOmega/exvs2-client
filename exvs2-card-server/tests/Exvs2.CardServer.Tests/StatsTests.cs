using System.Net;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] Suit usage and leaderboards: the old server's numbers, no doubles after import, privacy kept. Synthetic data.</summary>
public class StatsTests
{
    private static byte[] Vsm(uint suit, bool win, uint burst) =>
        new Request.Types.SaveVsmOnResult { Result = new Request.Types.SaveVsmOnResult.Types.PlayResultGroup { MstMobileSuitId = suit, WinFlag = win, BurstType = burst } }.ToByteArray();

    private static async Task<(TestClient C, LegacyFixture F, long A, long B, FakeCard CardA)> Setup()
    {
        var c = await TestClient.Start();
        var f = new LegacyFixture();
        FakeCard a = FakeCard.Make(2501), b = FakeCard.Make(2502);
        var la = f.AddCard(a, "ALPHA", 10, 5, battles: 2);
        var lb = f.AddCard(b, "BRAVO", 3, 1, battles: 0);
        f.Exec($"""
            CREATE TABLE exvs2ob_player_burst_statistic (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id), BurstType INTEGER, TotalBattle INTEGER, TotalWin INTEGER);
            INSERT INTO exvs2ob_player_burst_statistic(CardId, BurstType, TotalBattle, TotalWin) VALUES({la}, 1, 15, 9);
            UPDATE exvs2ob_battle_player_level SET PrestigeId = 3, PlayerLevelId = 2 WHERE CardId = {lb};
            UPDATE exvs2ob_player_profile SET OpenEchelon = 0 WHERE CardId = {lb};
            UPDATE exvs2ob_battle_solo_class_record SET ClassId = 4, Rate = 1700 WHERE CardId = {la};
            """);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        var cards = c.Rt.Server!.Context.Cards;
        return (c, f, cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!.CardId, cards.FindByUid(CardKeys.Derive(b.AccessCode, b.ChipId).Uid)!.CardId, a);
    }

    [Fact]
    public async Task Usage_adds_imported_totals_and_battles_played_here_once_even_after_re_import()
    {
        var (c, f, a, b, _) = await Setup();
        await using var _c = c; using var _f = f;
        var cards = c.Rt.Server!.Context.Cards;
        var stats = new PlayStats(c.Rt.Server!.Context.Db);
        var uidA = cards.FindById(a)!.Uid;
        cards.RecordResult(a, uidA, "vsm-on", Vsm(1101, true, 1), DateTimeOffset.UtcNow, 1, true, "mm", null);
        cards.RecordResult(a, uidA, "vsm-on", Vsm(1101, true, 1), DateTimeOffset.UtcNow, 1, true, "mm", null);   // a resend: the ledger ignores it
        cards.RecordResult(a, uidA, "vsm-on", Vsm(3303, false, 2), DateTimeOffset.UtcNow.AddSeconds(1), 1, false, "mm", null);

        void Check()
        {
            var all = stats.Usage();
            var s1101 = all.Suits.Single(x => x.Id == 1101);
            Assert.Equal((15L + 15 + 1, 9L + 9 + 1), (s1101.Battles, s1101.Wins));    // A 15/9 + B 15/9 imported, +1 win here; history rows not recounted
            Assert.Equal((1L, 0L), (all.Suits.Single(x => x.Id == 3303).Battles, all.Suits.Single(x => x.Id == 3303).Wins));
            Assert.Equal((16L, 10L), (all.Bursts.Single(x => x.Id == 1).Battles, all.Bursts.Single(x => x.Id == 1).Wins));
            var mineB = stats.Usage(b);
            Assert.Equal(15L, mineB.Suits.Single().Battles);
        }
        Check();
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true, overwrite = true });   // migrating again
        Check();
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        Check();
    }

    [Fact]
    public async Task Leaderboards_rank_like_the_old_server_and_show_every_name()
    {
        var (c, f, a, b, cardA) = await Setup();
        await using var _c = c; using var _f = f;
        var boards = new PlayStats(c.Rt.Server!.Context.Db).Boards(a);
        Assert.Equal(2, boards.Level.Count);
        // [2026-11-24] level first like the 1.2.0 (Infinite Boost) rank view: ALPHA level 7 beats BRAVO level 2 / prestige 3
        Assert.Equal((1, "ALPHA", true), (boards.Level[0].Rank, boards.Level[0].Name, boards.Level[0].Mine));
        Assert.Equal((10u, 5u), (boards.Level[0].Wins, boards.Level[0].Losses));
        // [2026-12-13 show names] BRAVO turned off "Show player level" but is listed by its real name now
        Assert.Equal((2, "BRAVO", false, 3u), (boards.Level[1].Rank, boards.Level[1].Name, boards.Level[1].Hidden, boards.Level[1].Prestige));
        // [2026-11-25 class-rank] every class is listed (was the top class only): ALPHA (class 4) above BRAVO (class 3)
        Assert.Equal(new[] { (1, "ALPHA", 4u), (2, "BRAVO", 3u) }, boards.Solo.Select(x => (x.Rank, x.Name, x.ClassId)).ToArray());
        // equal class, rate, wins and losses: they share the rank (dense, like the level board)
        Assert.Equal(new[] { 1, 1 }, boards.Team.Select(x => x.Rank).ToArray());

        // web: operator (this PC) and owner can read; JSON has no ids or access data
        var json = await (await c.Http.GetAsync("api/stats/leaderboards")).Content.ReadAsStringAsync();
        Assert.Contains("BRAVO", json); Assert.DoesNotContain("Hidden pilot", json);
        Assert.DoesNotContain(cardA.AccessCode, json); Assert.DoesNotContain("cardId", json); Assert.DoesNotContain("pilotId", json);
        var usage = await (await c.Http.GetAsync("api/stats/usage")).Content.ReadAsStringAsync();
        Assert.Contains("MS #1101", usage);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.GetAsync("api/stats/usage?scope=mine")).StatusCode);   // operator has no card
        await c.Post("api/card/login", new { accessCode = cardA.AccessCode, chipId = cardA.ChipId });
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("api/stats/usage?scope=mine")).StatusCode);
        Assert.Contains("\"mine\":true", await (await c.Http.GetAsync("api/stats/leaderboards")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Same_level_and_exp_is_broken_by_wins_then_losses()
    {
        // live on the PC 2026-11-24: four cards at level 1 / exp 30 all showed rank 1
        var (c, f, a, b, _) = await Setup();
        await using var _c = c; using var _f = f;
        var cards = c.Rt.Server!.Context.Cards;
        void Set(long id, uint w, uint l) => cards.Update(id, x =>
        {
            x.Profile.PlayerLevelId = 1; x.Profile.PlayerExp = 30; x.Profile.TotalWin = w; x.Profile.TotalLose = l;
            x.User.OpenPlayerLevel = true;
            return true;
        });
        Set(a, 16, 67);
        Set(b, 81, 4);
        var boards = new PlayStats(c.Rt.Server!.Context.Db).Boards();
        Assert.Equal(new[] { (1, 81u), (2, 16u) }, boards.Level.Select(x => (x.Rank, x.Wins)).ToArray());
        Set(a, 81, 4);   // equal on everything: they share the rank (dense, like the old view)
        boards = new PlayStats(c.Rt.Server!.Context.Db).Boards();
        Assert.All(boards.Level, x => Assert.Equal(1, x.Rank));
    }

    [Fact]
    public async Task Stats_page_and_script_are_served_and_in_the_nav()
    {
        await using var c = await TestClient.Start();
        Assert.Contains("/stats.js", System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("stats.html")!));
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("stats.js")).StatusCode);
        Assert.Contains("[\"/stats\", \"Stats\"", System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("app.js")!));
    }
}
