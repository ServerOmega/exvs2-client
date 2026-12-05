using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Threshold = Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-25] Synthetic replay of the real 2026-11-24 card DB's instant-team bug: a team result with no
/// tag_team_id starts from the TEAM rate 1500 (solo was 1796), and was being written over the solo rate. No live IDs,
/// private tables or payload bytes here.</summary>
public class ClassRankAuditTests
{
    private static CardRecord Card() => new() { Uid = "synthetic-rank", Key = new byte[32], PilotId = 1, Name = "test" };
    private static Request.Types.SaveVsmOnResult Save(bool shuffle, uint? tag, bool win = true, uint cls = 2, uint grade = 0, float rate = 1512.5f)
    {
        var r = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult());
        r.ShuffleFlag = shuffle;
        r.Result.OnlineMatchingMode = OnlineMatchingMode.OmmClass;
        r.Result.WinFlag = win;
        r.Result.LevelId = r.Result.PlayerLevelId = 1;
        r.Result.LevelExp = 10;
        if (tag is {} t) r.Result.TagTeamId = t; else r.Result.ClearTagTeamId();
        r.Result.ClassMatchResult = new() { ClassIdSolo = cls, ClassIdTeam = cls, AfterRate = rate, BeforeRate = 1500, GradeId = grade };
        return r;
    }
    // Synthetic grade bands, NOT a claim about the arcade's undisclosed numeric thresholds.
    private static readonly Threshold[] Bands =
    [
        new() { TeamType = 0, ClassId = 2, GradeId = 9, MinRate = 100, MaxRate = 199 },
        new() { TeamType = 0, ClassId = 2, GradeId = 8, MinRate = 200, MaxRate = 299 },
        new() { TeamType = 1, ClassId = 2, GradeId = 5, MinRate = 100, MaxRate = 299 },
    ];

    [Theory]
    [InlineData(false, 0u)] [InlineData(false, 123u)] [InlineData(true, 0u)] [InlineData(true, 123u)]
    public void The_result_claim_counter_and_rate_all_use_shuffle_not_saved_team_id(bool shuffle, uint tag)
    {
        var card = Card(); card.Profile.RateSolo = 1796; card.Profile.RateTeam = 1500;
        var save = Save(shuffle, tag == 0 ? null : tag);
        ResultApplier.ApplyOnline(card, save, DateTimeOffset.UtcNow);
        Assert.Equal(shuffle ? "class-solo" : "class-team", ResultClaim.BoardOf(save));
        Assert.Equal(shuffle ? 1u : 0u, card.Profile.ClassSoloWin);
        Assert.Equal(shuffle ? 0u : 1u, card.Profile.ClassTeamWin);
        Assert.Equal(shuffle ? 1512.5f : 1796, card.Profile.RateSolo);
        Assert.Equal(shuffle ? 1500 : 1512.5f, card.Profile.RateTeam);
        Assert.Equal((1u, 0u), (card.Profile.TotalWin, card.Profile.TotalLose));
        Assert.Equal(10u, card.Profile.PlayerExp);
    }

    [Fact]
    public void Grade_zero_is_unknown_and_bad_rate_or_class_cannot_poison_card_or_snapshot()
    {
        var card = Card(); card.Profile.GradeSolo = 5; card.Profile.ClassIdSolo = 2; card.Profile.RateSolo = 1500;
        ResultApplier.ApplyOnline(card, Save(true, null, grade: 0, cls: 0, rate: float.NaN), DateTimeOffset.UtcNow);
        Assert.Equal((2u, 5u, 1500f), (card.Profile.ClassIdSolo, card.Profile.GradeSolo, card.Profile.RateSolo));
        ResultApplier.ApplyOnline(card, Save(true, null, grade: 11, cls: 6, rate: float.PositiveInfinity), DateTimeOffset.UtcNow);
        Assert.Equal((2u, 5u, 1500f), (card.Profile.ClassIdSolo, card.Profile.GradeSolo, card.Profile.RateSolo));
        ResultApplier.ApplyOnline(card, Save(true, null, false, grade: 6, rate: 1490), DateTimeOffset.UtcNow);
        Assert.Equal((2u, 6u, 1490f), (card.Profile.ClassIdSolo, card.Profile.GradeSolo, card.Profile.RateSolo));
    }

    [Theory]
    [InlineData(false, 199.9f, 9u)] [InlineData(false, 200f, 8u)] [InlineData(true, 200f, 5u)]
    public void Unknown_grade_uses_the_same_configured_bands_as_game(bool team, float rate, uint expected)
    {
        Assert.Equal(expected, ClassRank.Shown(0, Bands, team, 2, rate));
        Assert.Equal(3u, ClassRank.Shown(3, Bands, team, 2, rate)); // actually reported grade wins
        Assert.Equal(0u, ClassRank.Shown(0, null, team, 2, rate)); // do not invent grade without tables
        Assert.Equal(0u, ClassRank.Shown(0, Bands, team, 3, rate));
    }

    [Fact]
    public void Snapshot_grade_uses_card_rate_and_configured_band_without_changing_the_card()
    {
        var card = Card(); card.Profile.ClassIdSolo = card.Profile.ClassIdTeam = 2;
        card.Profile.RateSolo = card.Profile.RateTeam = 200; card.Profile.ClassSoloWin = card.Profile.ClassTeamWin = 1;
        var json = JsonSerializer.Serialize(LeaderboardSnapshotSubmitter.Build(1, new[] {card}, Bands));
        using var d = JsonDocument.Parse(json);
        Assert.Equal(8u, d.RootElement[0].GetProperty("classSolo").GetProperty("grade").GetUInt32());
        Assert.Equal(5u, d.RootElement[0].GetProperty("classTeam").GetProperty("grade").GetUInt32());
        Assert.Equal((0u,0u), (card.Profile.GradeSolo,card.Profile.GradeTeam));
    }

    [Fact]
    public async Task Local_class_boards_include_low_classes_and_show_same_rate_grade_and_record_as_snapshot()
    {
        await using var c = await TestClient.Start();
        using var f = new LegacyFixture();
        var a = f.AddCard(FakeCard.Make(3820), "rank-A", 15, 5, 0);
        var b = f.AddCard(FakeCard.Make(3821), "rank-B", 20, 10, 0);
        f.Exec($"UPDATE exvs2ob_battle_solo_class_record SET ClassId = 2, Rate = 200, Grade = 0 WHERE CardId IN ({a},{b});");
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        var cards = c.Rt.Server!.Context.Cards;
        var ca = cards.FindByUid(Exvs2.CardServer.Core.Security.CardKeys.Derive(FakeCard.Make(3820).AccessCode, FakeCard.Make(3820).ChipId).Uid)!;
        var cb = cards.FindByUid(Exvs2.CardServer.Core.Security.CardKeys.Derive(FakeCard.Make(3821).AccessCode, FakeCard.Make(3821).ChipId).Uid)!;
        cards.Update(ca.CardId, x => { x.Profile.ClassSoloWin=9; x.Profile.ClassSoloLose=1; x.Profile.ClassTeamWin=0; x.Profile.ClassTeamLose=0; return true; });
        cards.Update(cb.CardId, x => { x.Profile.ClassSoloWin=45; x.Profile.ClassSoloLose=5; x.Profile.ClassTeamWin=0; x.Profile.ClassTeamLose=0; return true; });
        var boards = new PlayStats(c.Rt.Server.Context.Db, () => Bands).Boards(ca.CardId);
        Assert.Equal(2, boards.Solo.Count); // previously both absent: not Extreme
        Assert.Equal("rank-B", boards.Solo[0].Name); // same class/rate: Wilson, as community board
        Assert.Equal((2u,8u,200d,45u,5u), (boards.Solo[0].ClassId,boards.Solo[0].Grade,boards.Solo[0].Rate,boards.Solo[0].Wins,boards.Solo[0].Losses));
        Assert.True(boards.Solo[1].Mine);
        Assert.Empty(boards.Team); // no team matches
    }
}
