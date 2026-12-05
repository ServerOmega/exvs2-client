using Exvs2.CardServer.Core.Migration;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Item 22 (2026-11-19): BGM and favourite suits reach the game's LoadCard / PreLoadCard; tables the game has
/// no field for are listed as "not carried over"; one summary log line. Synthetic database, no real data.</summary>
public class LegacyImportCoverageTests
{
    private static void AddSettings(LegacyFixture f, long cardId)
    {
        f.Exec($"""
            CREATE TABLE IF NOT EXISTS exvs2ob_favourite_ms (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                MstMobileSuitId INTEGER, BgmSettings TEXT, BgmPlayMethod INTEGER, BurstType INTEGER, SortOrder INTEGER);
            CREATE TABLE IF NOT EXISTS exvs2ob_customize_profile (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                DefaultGaugeDesignId INTEGER, DefaultBgmSettings TEXT, DefaultBgmPlayMethod INTEGER, BgmSafeMode INTEGER);
            CREATE TABLE IF NOT EXISTS exvs2ob_opening_message (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id), MessageId INTEGER, Text TEXT);
            CREATE TABLE IF NOT EXISTS exvs2ob_triad_high_score (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id), Course INTEGER, Score INTEGER);
            INSERT INTO exvs2ob_favourite_ms(CardId, MstMobileSuitId, BgmSettings, BgmPlayMethod, BurstType, SortOrder) VALUES({cardId}, 1101, '[11,12,13]', 2, 1, 0), ({cardId}, 2202, '7', 0, 3, 1);
            INSERT INTO exvs2ob_customize_profile(CardId, DefaultGaugeDesignId, DefaultBgmSettings, DefaultBgmPlayMethod, BgmSafeMode) VALUES({cardId}, 4, '21,22', 1, 1);
            INSERT INTO exvs2ob_opening_message(CardId, MessageId, Text) VALUES({cardId}, 5, 'hi');
            INSERT INTO exvs2ob_triad_high_score(CardId, Course, Score) VALUES({cardId}, 1, 999);
            """);
    }

    [Fact]
    public async Task Bgm_and_favourite_suits_round_trip_into_PreLoadCard_and_LoadCard()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(2201);
        var id = f.AddCard(a, "ALPHA", 3, 1, battles: 0);
        AddSettings(f, id);
        await using var s = await TestServer.Start();
        var rep = LegacyImport.Run(s.Ctx.Cards, new LegacyImportOptions { SourcePath = f.DbPath, ServerId = 1, Apply = true, Label = "old" });
        Assert.Equal(1, rep.Imported);
        var card = s.Ctx.Cards.FindByUid(Exvs2.CardServer.Core.Security.CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;

        var favs = card.User.FavoriteMobileSuits;
        Assert.Equal(2, favs.Count);
        Assert.Equal(1101u, favs[0].MstMobileSuitId);
        Assert.Equal(new uint[] { 11, 12, 13 }, favs[0].BgmSettings.ToArray());
        Assert.Equal((2u, 1u), (favs[0].BgmPlayMethod, favs[0].BurstType));
        Assert.Equal(new uint[] { 7 }, favs[1].BgmSettings.ToArray());
        var cz = card.LoadCard.MobileUserGroup.Customize;
        Assert.Equal(new uint[] { 21, 22 }, cz.DefaultBgmSettings.ToArray());
        Assert.Equal((4u, 1u, true), (cz.DefaultGaugeDesignId, cz.DefaultBgmPlayMethod, cz.BgmSafeMode));

        // the tables the game has no field for are kept with the card and named as such
        Assert.Contains("exvs2ob_opening_message", rep.PreservedOnly.Keys);
        Assert.True(LegacyImport.NoGameField.ContainsKey("exvs2ob_opening_message"));
    }

    [Fact]
    public async Task Preview_lists_sections_with_counts_and_not_carried_over_tables_and_logs_one_summary_line()
    {
        using var f = new LegacyFixture();
        var id = f.AddCard(FakeCard.Make(2202), "BRAVO", 1, 1, battles: 1);
        AddSettings(f, id);
        await using var s = await TestServer.Start();
        var log = new List<(string Level, string Text)>();
        var imp = new OldDbImport(s.Ctx.Cards, Path.Combine(f.Dir, "bk"), (lv, t) => log.Add((lv, t)));
        var sum = imp.Preview(new OldDbImport.Request { Path = f.DbPath, ServerId = 1 }, setupMode: true);

        var favs = Assert.Single(sum.Categories, c => c.Name.StartsWith("Favorite suits (with BGM"));
        Assert.Equal("imported", favs.Status); Assert.True(favs.Rows >= 2);
        Assert.Contains(sum.Categories, c => c.Name.StartsWith("Customize (gauge, default BGM") && c.Status == "imported" && c.Rows >= 1);
        var opening = Assert.Single(sum.Categories, c => c.Name == "opening message");
        Assert.Equal("not-carried", opening.Status);
        Assert.StartsWith("Messages (opening): the game's card data has no field for it", opening.Detail);
        Assert.Contains(sum.Categories, c => c.Name == "triad high score" && c.Status == "not-carried" && c.Detail!.StartsWith("Triad"));

        Assert.DoesNotContain(log, l => l.Text.Contains("columns with no field here yet"));
        Assert.True(log.Count(l => l.Text.Contains("have no field in the game's card data")) <= 1);
        if (sum.KeptNotUsed.Count > 0) Assert.Single(log, l => l.Text.Contains("have no field in the game's card data"));
    }
}
