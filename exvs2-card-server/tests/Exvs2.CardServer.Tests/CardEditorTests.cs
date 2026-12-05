using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Security;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Item 23 (2026-11-19): the owner-only card settings editor on My card. Synthetic cards only.</summary>
public class CardEditorTests
{
    private static async Task<(TestClient C, long CardId, LegacyFixture F)> WithImportedCard()
    {
        var c = await TestClient.Start();
        var a = FakeCard.Make(2301);
        var f = new LegacyFixture();
        var id = f.AddCard(a, "ALPHA", 2, 1, battles: 0);
        f.Exec($"""
            CREATE TABLE exvs2ob_favourite_ms (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id), MstMobileSuitId INTEGER, BgmSettings TEXT, BgmPlayMethod INTEGER, BurstType INTEGER, SortOrder INTEGER);
            CREATE TABLE exvs2ob_customize_profile (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id), DefaultGaugeDesignId INTEGER, DefaultBgmSettings TEXT, DefaultBgmPlayMethod INTEGER, BgmSafeMode INTEGER);
            INSERT INTO exvs2ob_favourite_ms(CardId, MstMobileSuitId, BgmSettings, BgmPlayMethod, BurstType, SortOrder) VALUES({id}, 1101, '[11,12]', 1, 2, 0);
            INSERT INTO exvs2ob_customize_profile(CardId, DefaultGaugeDesignId, DefaultBgmSettings, DefaultBgmPlayMethod, BgmSafeMode) VALUES({id}, 3, '21', 0, 0);
            """);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        var card = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        return (c, card.CardId, f);
    }

    [Fact]
    public async Task Operator_session_gets_403_and_signed_out_remote_gets_nothing()
    {
        var (c, _, f) = await WithImportedCard();
        await using var _c = c; using var _f = f;
        // This PC counts as the operator: without a card sign-in the editor says owner only.
        var get = await c.Http.GetAsync("api/card/editor");
        Assert.Equal(HttpStatusCode.Forbidden, get.StatusCode);
        Assert.Contains("owner_only", await get.Content.ReadAsStringAsync());
        var post = await c.PostRaw("api/card/editor", new { revision = 1, customize = new { defaultBgm = new[] { 5 }, bgmPlayMethod = 0, bgmSafeMode = false } });
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        Assert.Contains("owner_only", await post.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Owner_reads_imported_settings_edits_them_with_revision_check_and_backup()
    {
        var (c, cardId, f) = await WithImportedCard();
        await using var _c = c; using var _f = f;
        var a = FakeCard.Make(2301);
        await c.Post("api/card/login", new { accessCode = a.AccessCode, chipId = a.ChipId });

        var ed = await c.Get("api/card/editor");
        var fav = ed["favorites"]!.AsArray().Single()!;
        Assert.Equal(1101, fav["suitId"]!.GetValue<int>());
        Assert.Equal(new[] { 11, 12 }, fav["bgm"]!.AsArray().Select(x => x!.GetValue<int>()));
        Assert.Equal(new[] { 21 }, ed["customize"]!["defaultBgm"]!.AsArray().Select(x => x!.GetValue<int>()));
        Assert.Equal(3, ed["profile"]!["gaugeDesignId"]!.GetValue<int>());
        var rev = ed["revision"]!.GetValue<long>();

        var saved = await c.Post("api/card/editor", new
        {
            revision = rev,
            favorites = new object[] { new { suitId = 2202, skinId = 3, burstType = 1, bgm = new[] { 40, 41 }, bgmPlayMethod = 2 }, new { suitId = 1101, skinId = 0, burstType = 2, bgm = new[] { 11 }, bgmPlayMethod = 0 } },
            customize = new { defaultBgm = new[] { 7, 8 }, bgmPlayMethod = 1, bgmSafeMode = true },
            controls = new { gamePadStyle = 2, commandDispConfig = 1, radarType = true, messagePosition = 1, gamepad = new { x = 1, y = 2, a = 3, b = 4, lb = 5, rb = 6, lt = 7, rt = 8, lsb = 9, rsb = 10 } },
        });
        Assert.True(saved["revision"]!.GetValue<long>() > rev);

        // what the game gets on the next insert: GameService serves card.User / card.LoadCard as stored
        var card = c.Rt.Server!.Context.Cards.FindById(cardId)!;
        Assert.Equal(new uint[] { 2202, 1101 }, card.User.FavoriteMobileSuits.Select(x => x.MstMobileSuitId));
        Assert.Equal(new uint[] { 40, 41 }, card.User.FavoriteMobileSuits[0].BgmSettings);
        Assert.Equal((2u, 1u), (card.User.FavoriteMobileSuits[0].BgmPlayMethod, card.User.FavoriteMobileSuits[0].BurstType));
        Assert.Equal(3u, card.User.SkinChangeMobilesuits.Single(x => x.MstMobileSuitId == 2202).SkinId);
        Assert.DoesNotContain(card.User.SkinChangeMobilesuits, x => x.MstMobileSuitId == 1101);
        var lc = card.LoadCard.MobileUserGroup;
        Assert.Equal(new uint[] { 7, 8 }, lc.Customize.DefaultBgmSettings);
        Assert.True(lc.Customize.BgmSafeMode);
        Assert.Equal(3u, lc.Customize.DefaultGaugeDesignId);   // untouched
        Assert.Equal((1u, 10u), (lc.Gamepad.XKey, lc.Gamepad.RsbKey));
        Assert.True(lc.RadarType);
        Assert.Equal((2u, 1u), (card.User.GamePadStyle, card.User.CustomizeGroup.CommandDispConfig));

        // backup of the old settings, no secrets in it
        var dir = Path.Combine(c.Data, "card-edit-backups", "card-" + cardId);
        var bk = File.ReadAllText(Assert.Single(Directory.GetFiles(dir, "*.json")));
        Assert.Contains("1101", bk); Assert.DoesNotContain(a.AccessCode, bk); Assert.DoesNotContain(a.ChipId, bk);

        // stale revision is refused and changes nothing
        var stale = await c.PostRaw("api/card/editor", new { revision = rev, customize = new { defaultBgm = new[] { 99 }, bgmPlayMethod = 0, bgmSafeMode = false } });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(new uint[] { 7, 8 }, c.Rt.Server!.Context.Cards.FindById(cardId)!.LoadCard.MobileUserGroup.Customize.DefaultBgmSettings);

        // bad input
        var cur = saved["revision"]!.GetValue<long>();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/card/editor", new { revision = cur, favorites = new object[] { new { suitId = 5 }, new { suitId = 5 } } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/card/editor", new { revision = cur, controls = new { messagePosition = 7 } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/card/editor", new { revision = cur })).StatusCode);
    }

    [Fact]
    public async Task Card_page_has_the_editor_and_names_fall_back_to_ids()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var html = await c.Http.GetStringAsync("card");
        foreach (var id in new[] { "id=\"editor\"" }) Assert.Contains(id, html);
        Assert.Contains("/api/card/editor", await c.Http.GetStringAsync("app.js"));
        var js = await c.Http.GetStringAsync("cardedit.js");
        Assert.Contains("\"MS #\"", js); Assert.Contains("\"BGM #\"", js);
        // [2026-11-20] opens on Player settings (Name), "#customize" still opens Customize
        Assert.Contains("const DEFAULT_TAB = TABS.indexOf(\"Name\");", js);
        Assert.Contains("#customize", js);
        Exvs2.CardServer.Local.Parity.FlairLabels.Load(c.Data);
        Assert.Contains("\"bgm\": {}", File.ReadAllText(Path.Combine(c.Data, "playerlist-labels.json")));
    }
}
