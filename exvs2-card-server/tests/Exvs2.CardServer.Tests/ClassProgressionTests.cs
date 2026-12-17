using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Threshold = Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold;
using ChangeRate = Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassChangeInitialRate;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-25 class-rank, EXV-44] Server-side class promotion / demotion behind an off-by-default switch.
/// Synthetic 100-point bands (grade 10 = 0..1099, grade 1 = 1900+), the public Server-Infinite layout, not game data.</summary>
public class ClassProgressionTests
{
    private static readonly DateTimeOffset Wed = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    private static ClassProgression.Context Ctx()
    {
        var grades = new List<Threshold>(); var rates = new List<ChangeRate>();
        foreach (var team in new[] { 0u, 1u })
            for (uint cls = team == 1 ? 2u : 1u; cls <= 4; cls++)
            {
                rates.Add(new() { TeamType = team, ClassId = cls, UpDefaultRate = 1500, DownDefaultRate = 1500 });
                for (uint g = 10; g >= 1; g--)
                    grades.Add(new() { TeamType = team, ClassId = cls, GradeId = g, MinRate = g == 10 ? 0 : 1000 + (10 - g) * 100, MaxRate = g == 1 ? 99999 : 1000 + (11 - g) * 100 - 1 });
            }
        return new(grades, rates, 1500, TimeZoneInfo.Utc);
    }

    private static CardRecord Card(uint solo = 1, uint team = 2, float rate = 1500)
    {
        var c = new CardRecord { Uid = "synthetic-prog", Key = new byte[32], PilotId = 1, Name = "test" };
        c.Profile.ClassIdSolo = solo; c.Profile.ClassIdTeam = team; c.Profile.RateSolo = rate; c.Profile.RateTeam = rate;
        return c;
    }

    private static Request.Types.SaveVsmOnResult Save(bool solo, bool win, float before, float after, uint cls)
    {
        var r = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult());
        r.ShuffleFlag = solo;
        r.Result.OnlineMatchingMode = OnlineMatchingMode.OmmClass;
        r.Result.WinFlag = win;
        r.Result.ClassMatchResult = new() { ClassIdSolo = solo ? cls : 1, ClassIdTeam = solo ? 2 : cls, BeforeRate = before, AfterRate = after, ObtainedRate = after - before, GradeId = 0 };
        return r;
    }

    /// <summary>Plays one class match the way a cab does: it starts from the card's stored rate and class.</summary>
    private static ClassProgression.Change Play(CardRecord c, bool solo, bool win, float delta, ClassProgression.Context? ctx, DateTimeOffset? at = null)
    {
        var p = c.Profile;
        var before = solo ? p.RateSolo : p.RateTeam; var cls = solo ? p.ClassIdSolo : p.ClassIdTeam;
        c.ClassChangeNote = null;
        ResultApplier.ApplyOnline(c, Save(solo, win, before, before + (win ? delta : -delta), cls), at ?? Wed, ctx);
        return c.ClassChangeNote is null ? ClassProgression.Change.None
            : Enum.Parse<ClassProgression.Change>(c.ClassChangeNote.Split(' ')[1]);
    }

    [Fact]
    public void New_settings_files_have_it_on_and_the_server_runs_it_regardless()
    {
        // [2026-12-17] always on: new files say on, and the server ignores a saved off value (ClassPromotionAlwaysOnTests)
        Assert.True(new Exvs2.CardServer.Web.ClientSettings().ClassProgression);
    }

    [Fact]
    public void Off_stores_the_cab_result_unchanged_even_past_the_promotion_line_and_keeps_no_state()
    {
        var c = Card(rate: 2050);
        for (int i = 0; i < 25; i++) Play(c, solo: true, win: true, delta: 10, ctx: null);
        Assert.Equal((1u, 2300f), (c.Profile.ClassIdSolo, c.Profile.RateSolo));
        Assert.Null(c.ClassProgress);
        var low = Card(solo: 2, rate: 900);
        for (int i = 0; i < 10; i++) Play(low, true, false, 10, null);
        Assert.Equal((2u, 800f), (low.Profile.ClassIdSolo, low.Profile.RateSolo));
        Assert.Null(low.ClassProgress);
    }

    [Fact]
    public void On_promotes_after_a_win_past_grade_one_and_starts_the_next_class_at_its_entry_rate()
    {
        var c = Card(rate: 1990);
        Assert.Equal(ClassProgression.Change.None, Play(c, true, false, 5, Ctx()));   // a loss never promotes
        Assert.Equal(ClassProgression.Change.None, Play(c, true, true, 10, Ctx()));   // 1995: still grade 1
        Assert.Equal(ClassProgression.Change.Promoted, Play(c, true, true, 10, Ctx())); // 2005 >= 2000
        Assert.Equal((2u, 1500f, 0u), (c.Profile.ClassIdSolo, c.Profile.RateSolo, c.Profile.GradeSolo));
        Assert.Equal((2u, 1990f), (c.Profile.ClassIdTeam, c.Profile.RateTeam)); // team board untouched
        // the cab re-reads the card: next result reports class 2 from 1500 and is stored as is
        Assert.Equal(ClassProgression.Change.None, Play(c, true, true, 8, Ctx()));
        Assert.Equal((2u, 1508f), (c.Profile.ClassIdSolo, c.Profile.RateSolo));
    }

    [Fact]
    public void Extreme_is_the_top_and_solo_pilot_team_valiant_are_the_floors()
    {
        var top = Card(solo: 4, team: 4, rate: 2500);
        Assert.Equal(ClassProgression.Change.None, Play(top, true, true, 10, Ctx()));
        Assert.Equal(4u, top.Profile.ClassIdSolo);
        var solo = Card(solo: 1, rate: 950);
        Assert.Equal(ClassProgression.Change.None, Play(solo, true, false, 10, Ctx()));
        Assert.Equal(1u, solo.Profile.ClassIdSolo);
        var team = Card(team: 2, rate: 950);
        Assert.Equal(ClassProgression.Change.None, Play(team, false, false, 10, Ctx()));
        Assert.Equal(2u, team.Profile.ClassIdTeam);
    }

    [Fact]
    public void On_demotes_after_a_loss_below_grade_ten_but_not_within_the_grace_after_a_change()
    {
        var c = Card(solo: 3, rate: 1010);
        Assert.Equal(ClassProgression.Change.None, Play(c, true, true, 0, Ctx()));
        Assert.Equal(ClassProgression.Change.Demoted, Play(c, true, false, 20, Ctx())); // 990 < 1000
        Assert.Equal((2u, 1500f), (c.Profile.ClassIdSolo, c.Profile.RateSolo));

        var fresh = Card(solo: 1, rate: 1995);
        Assert.Equal(ClassProgression.Change.Promoted, Play(fresh, true, true, 10, Ctx()));
        fresh.Profile.RateSolo = 1005;   // synthetic: a steep fall right after the promotion
        for (int i = 0; i < ClassProgression.DemotionGraceMatches; i++)
            Assert.Equal(ClassProgression.Change.None, Play(fresh, true, false, 10, Ctx()));
        Assert.Equal(2u, fresh.Profile.ClassIdSolo);
        Assert.Equal(ClassProgression.Change.Demoted, Play(fresh, true, false, 10, Ctx()));
        Assert.Equal(1u, fresh.Profile.ClassIdSolo);
    }

    [Fact]
    public void Express_promotion_needs_twenty_matches_this_week_at_seventy_percent()
    {
        var c = Card(rate: 1500); var ctx = Ctx();
        // 13 wins, 6 losses (19 matches): not yet
        for (int i = 0; i < 6; i++) Play(c, true, false, 1, ctx);
        for (int i = 0; i < 13; i++) Assert.Equal(ClassProgression.Change.None, Play(c, true, true, 1, ctx));
        Assert.Equal(1u, c.Profile.ClassIdSolo);
        // 20th match, 14-6 = 70%
        Assert.Equal(ClassProgression.Change.ExpressPromoted, Play(c, true, true, 1, ctx));
        Assert.Equal((2u, 1500f), (c.Profile.ClassIdSolo, c.Profile.RateSolo));
        // counters restart in the new class
        Assert.Equal(ClassProgression.Change.None, Play(c, true, true, 1, ctx));
        Assert.Equal(2u, c.Profile.ClassIdSolo);
    }

    [Fact]
    public void Express_counts_only_this_week_and_under_seventy_percent_never_promotes()
    {
        var c = Card(rate: 1500); var ctx = Ctx();
        for (int i = 0; i < 15; i++) Play(c, true, true, 1, ctx, Wed.AddDays(-7));   // last week
        for (int i = 0; i < 15; i++) Assert.Equal(ClassProgression.Change.None, Play(c, true, true, 1, ctx));
        var weak = Card(rate: 1500);
        for (int i = 0; i < 40; i++) Assert.Equal(ClassProgression.Change.None, Play(weak, true, i % 3 != 0, 1, ctx)); // 66.7%
        Assert.Equal(1u, weak.Profile.ClassIdSolo);
    }

    [Fact]
    public void Solo_and_team_progress_separately_by_shuffle_flag()
    {
        var c = Card(rate: 1500); var ctx = Ctx();
        for (int i = 0; i < 19; i++) Play(c, solo: false, win: true, 1, ctx);   // team wins
        Assert.Equal(ClassProgression.Change.None, Play(c, solo: true, win: true, 1, ctx));   // 1 solo match: no express
        Assert.Equal(ClassProgression.Change.ExpressPromoted, Play(c, solo: false, win: true, 1, ctx));
        Assert.Equal((1u, 3u), (c.Profile.ClassIdSolo, c.Profile.ClassIdTeam));
        var st = ClassProgression.Parse(c.ClassProgress);
        Assert.Equal((1, 0), (st.Solo.WeekMatches, st.Team.WeekMatches));
        Assert.Equal((0, 1), (st.Solo.Promotions, st.Team.Promotions));
    }

    [Fact]
    public void A_cab_that_still_reports_the_old_class_only_adds_its_gain_to_the_new_rate()
    {
        var c = Card(rate: 1995); var ctx = Ctx();
        Play(c, true, true, 10, ctx);                       // promoted to 2 at 1500
        ResultApplier.ApplyOnline(c, Save(true, true, 2005, 2013, cls: 1), Wed, ctx);   // stale cab: class 1, old chain
        Assert.Equal((2u, 1508f), (c.Profile.ClassIdSolo, c.Profile.RateSolo));
    }

    [Fact]
    public void Extreme_resets_to_grade_ten_once_per_two_month_season()
    {
        var c = Card(solo: 4, rate: 1700); var ctx = Ctx();
        Assert.Equal(ClassProgression.Change.None, Play(c, true, true, 5, ctx, new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(ClassProgression.Change.None, Play(c, true, true, 5, ctx, new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero) .AddDays(28))); // still Nov-Dec
        Assert.Equal(ClassProgression.Change.SeasonReset, Play(c, true, true, 5, ctx, new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal((4u, 1050f), (c.Profile.ClassIdSolo, c.Profile.RateSolo));
        Assert.Equal(10u, ClassRank.GradeFromRate(ctx.Grades, false, 4, c.Profile.RateSolo));
        Assert.Equal(ClassProgression.Change.None, Play(c, true, false, 100, ctx, new DateTimeOffset(2027, 1, 3, 0, 0, 0, TimeSpan.Zero))); // grace
        Assert.Equal(4u, c.Profile.ClassIdSolo);
    }

    [Fact]
    public void Week_starts_monday_and_season_is_a_two_month_block()
    {
        Assert.Equal(new DateTimeOffset(2026, 11, 23, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), ClassProgression.WeekStartOf(Wed, TimeZoneInfo.Utc));
        Assert.Equal(ClassProgression.SeasonOf(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc),
                     ClassProgression.SeasonOf(new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc));
        Assert.NotEqual(ClassProgression.SeasonOf(new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc),
                        ClassProgression.SeasonOf(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc));
    }

    [Fact]
    public void Progress_is_saved_with_the_result_and_off_writes_nothing_and_resends_count_once()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-prog-" + Guid.NewGuid().ToString("n")[..10]);
        try
        {
            var db = new Database(Path.Combine(dir, Database.FileName)); db.Migrate();
            var store = new CardStore(db);
            var card = store.Create(CardKeys.Derive(FakeCard.Make(4401).AccessCode, FakeCard.Make(4401).ChipId), TestServer.BaseConfig()).Card;
            byte[] Bytes(Request.Types.SaveVsmOnResult s) => Google.Protobuf.MessageExtensions.ToByteArray(s);

            // off
            var off = Save(true, true, 1500, 1510, 1);
            store.RecordResult(card.CardId, card.Uid, "vsm-on", Bytes(off), Wed, 0, true, "local", c => ResultApplier.ApplyOnline(c, off, Wed));
            Assert.Null(store.ClassProgressOf(card.CardId));

            // on: 20 straight wins = express promotion, a resent result is a duplicate and changes nothing
            Request.Types.SaveVsmOnResult? last = null;
            for (int i = 0; i < 20; i++)
            {
                var cur = store.FindById(card.CardId)!;
                var s = Save(true, true, cur.Profile.RateSolo, cur.Profile.RateSolo + 1, cur.Profile.ClassIdSolo);
                s.Result.PlayedAt = (ulong)(Wed.ToUnixTimeSeconds() + i);
                store.RecordResult(card.CardId, card.Uid, "vsm-on", Bytes(s), Wed, 0, true, "local", c => ResultApplier.ApplyOnline(c, s, Wed, Ctx()));
                last = s;
            }
            var after = store.FindById(card.CardId)!;
            Assert.Equal((2u, 1500f, 21u), (after.Profile.ClassIdSolo, after.Profile.RateSolo, after.Profile.ClassSoloWin));
            var saved = store.ClassProgressOf(card.CardId);
            Assert.Equal(1, ClassProgression.Parse(saved).Solo.Promotions);
            Assert.Equal(ResultOutcome.Duplicate, store.RecordResult(card.CardId, card.Uid, "vsm-on", Bytes(last!), Wed, 0, true, "local", c => ResultApplier.ApplyOnline(c, last!, Wed, Ctx())));
            Assert.Equal(saved, store.ClassProgressOf(card.CardId));
            // one leaderboard row per card and board, now in the new class
            var json = System.Text.Json.JsonSerializer.Serialize(Exvs2.CardServer.Web.LeaderboardSnapshotSubmitter.Build(1, new[] { after }, Ctx().Grades));
            using var d = System.Text.Json.JsonDocument.Parse(json);
            Assert.Equal(1, d.RootElement.GetArrayLength());
            Assert.Equal(2u, d.RootElement[0].GetProperty("classSolo").GetProperty("classId").GetUInt32());
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch { } }
    }
}
