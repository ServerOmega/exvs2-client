using System.Net;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol.Game;
using Xunit;
using LcUser = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup;
using Pilot = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.PilotDataGroup;
using GuestNav = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup.Types.GuestNavGroup;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] The full card editor: profile, messages, stickers, navigators, costumes, training. Synthetic cards only.</summary>
public class CardEditorFullTests
{
    private static async Task<(TestClient C, long CardId, FakeCard A, LegacyFixture F)> Owned()
    {
        var c = await TestClient.Start();
        var a = FakeCard.Make(2401);
        var f = new LegacyFixture();
        f.AddCard(a, "BRAVO", 2, 1, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        var card = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        // what a card that has played a bit carries: a sticker, a suit record, two navigators
        c.Rt.Server!.Context.Cards.Update(card.CardId, x =>
        {
            var lc = x.LoadCard.MobileUserGroup ??= new LcUser();
            var st = new LcUser.Types.PlayerSticker { MstMobileSuitId = 1101, StickerBackgroundId = 4, StickerEffectId = 5, PilotImageDispFlag = false };
            st.Tracker.Add(new LcUser.Types.PlayerSticker.Types.Tracker { Type = 1, TextId = 77 });
            lc.PlayerSticker.Add(st);
            x.LoadCard.PilotDataGroup ??= new Pilot();
            x.LoadCard.PilotDataGroup.MsSkills.Add(new Pilot.Types.MSSkillGroup { MstMobileSuitId = 1101, MsUsedNum = 3, CostumeId = 0 });
            x.User.GuestNavs.Add(new GuestNav { GuestNavId = 10, GuestNavSettingFlag = true });
            x.User.GuestNavs.Add(new GuestNav { GuestNavId = 11 });
            return true;
        });
        await c.Post("api/card/login", new { accessCode = a.AccessCode, chipId = a.ChipId });
        return (c, card.CardId, a, f);
    }


    [Fact]
    public async Task Changing_a_tracker_keeps_its_stored_numbers()
    {
        var (c, id, _, f) = await Owned();
        await using var _c = c; using var _f = f;
        c.Rt.Server!.Context.Cards.Update(id, x =>
        {
            var t = x.LoadCard.MobileUserGroup.PlayerSticker.Single().Tracker[0];
            t.IntgerTrackerValue = 99; t.FloatTrackerValue = 12.5f; t.Rarity = 2;
            return true;
        });
        var rev = (await c.Get("api/card/editor"))["revision"]!.GetValue<long>();
        await c.Post("api/card/editor", new
        {
            revision = rev,
            stickers = new[] { new { suitId = 1101, background = 1, effect = 1, pilotImage = false, trackers = new[] { new { type = 1u, textId = 2u } } } },
        });
        var t = c.Rt.Server!.Context.Cards.FindById(id)!.LoadCard.MobileUserGroup.PlayerSticker.Single().Tracker[0];
        Assert.Equal((1u, 2u, 99u, 12.5f, 2u), (t.Type, t.TextId, t.IntgerTrackerValue, t.FloatTrackerValue, t.Rarity));
    }

    private static object Slots(string prefix) => Enumerable.Range(0, 6).Select(i => new { id = 100 + i, text = prefix + i }).ToArray();

    [Fact]
    public async Task Owner_edits_every_section_and_the_next_insert_gets_it()
    {
        var (c, id, _, f) = await Owned();
        await using var _c = c; using var _f = f;
        var ed = await c.Get("api/card/editor");
        Assert.Equal(1101, ed["stickers"]![0]!["suitId"]!.GetValue<int>());
        Assert.Equal(2, ed["navigators"]!.AsArray().Count);
        var rev = ed["revision"]!.GetValue<long>();
        var badgeBefore = c.Rt.Server!.Context.Cards.FindById(id)!.User.BadgeId;

        await c.Post("api/card/editor", new
        {
            revision = rev,
            profile = new { titleTextId = 501, titleCustom = "Ace pilot", gaugeDesignId = 7, badgeId = 9, markerColorId = 3, openRecord = 2, openPlayerLevel = true, openSkillpoint = false,
                quickStart = true, mute = true, playingStamp = true, commandMessageAuto = true, defaultSuitId = 1101, defaultBurstType = 2 },
            messages = new { solo = Slots("s"), team = Slots("t"), instantTeam = Slots("i") },
            stickers = new[] { new { suitId = 1101, background = 40, effect = 41, subBackground = 42, pilotImage = true, cutinImage = true, trackerTexts = new[] { "MVP" } } },
            navi = new { ui = 11, battle = 10, advise = false, notify = true, costumes = new Dictionary<string, uint> { ["11"] = 2 } },
            costumes = new[] { new { suitId = 1101, costumeId = 6 } },
            skins = new[] { new { suitId = 1101, skinId = 2 } },
            training = new { suitId = 1101, burstType = 1, cpuLevel = 5, exBurstGauge = 50, damageDisplay = true, cpuAutoGuard = false, commandGuideDisplay = 1, armor = 3, cpuAutoHeal = true, exOverLimit = false, fastReload = true },
        });

        var card = c.Rt.Server!.Context.Cards.FindById(id)!;
        var u = card.User; var lc = card.LoadCard.MobileUserGroup;
        Assert.Equal((501u, "Ace pilot"), (u.CustomizeGroup.DefaultTitleCustomize.TitleTextId, u.CustomizeGroup.DefaultTitleCustomize.CustomText));
        // [2026-12-08 ranks-badges] the badge is earned in play, never set from the editor: badgeId 9 in the body is ignored
        Assert.NotEqual(9u, badgeBefore);
        Assert.Equal((7u, badgeBefore, 3), (lc.Customize.DefaultGaugeDesignId, u.BadgeId, lc.MarkerColorId));
        Assert.Equal((2u, true, false, true), (u.OpenRecord, u.OpenPlayerLevel, u.OpenSkillpoint, u.CustomizeGroup.QuickStartFlag));
        Assert.True(lc.MuteFlag && lc.PlayingStampFlag && lc.CommandMessageAutoFlag);
        Assert.Equal((1101u, 2u), (lc.MstMobileSuitId, lc.BurstType));
        Assert.Equal((100u, "s0", 105u, "s5"), (lc.SoloCommandMessages.StartMessageId, lc.SoloCommandMessages.StartMessageText, lc.SoloCommandMessages.EndMessageId, lc.SoloCommandMessages.EndMessageText));
        Assert.Equal("t3", lc.TeamCommandMessages.LeftMessageText);
        Assert.Equal("i4", lc.InstantTeamCommandMessages.RightMessageText);
        var st = lc.PlayerSticker.Single();
        Assert.Equal((40u, 41u, 42u, true, true, "MVP"), (st.StickerBackgroundId, st.StickerEffectId, st.SubBackgroundId, st.PilotImageDispFlag, st.CutinImageUseFlag, st.Tracker[0].CustomText));
        Assert.Equal(77u, st.Tracker[0].TextId);   // earned tracker kept
        Assert.Equal(new uint[] { 0 }, st.CostumeId.ToArray());   // [2026-12-07] cut-in on gets a default costume
        Assert.True(u.GuestNavs.Single(n => n.GuestNavId == 11).GuestNavSettingFlag);
        Assert.False(u.GuestNavs.Single(n => n.GuestNavId == 10).GuestNavSettingFlag);
        Assert.True(u.GuestNavs.Single(n => n.GuestNavId == 10).BattleNavSettingFlag);
        Assert.Equal(2u, u.GuestNavs.Single(n => n.GuestNavId == 11).GuestNavCostume);
        Assert.Equal((false, true), (u.CustomizeGroup.BattleNavAdviseFlag, u.CustomizeGroup.BattleNavNotifyFlag));
        Assert.Equal(6u, card.LoadCard.PilotDataGroup.MsSkills.First(m => m.MstMobileSuitId == 1101).CostumeId);
        Assert.Equal(2u, u.SkinChangeMobilesuits.Single(x => x.MstMobileSuitId == 1101).SkinId);
        var t = card.LoadCard.PilotDataGroup.Training;
        Assert.Equal((1101u, 5u, 50u, false, 3u, true, true), (t.MstMobileSuitId, t.CpuLevel, t.ExBurstGauge, t.CpuAutoGuard, t.Armor, t.CpuAutoHeal, t.FastReload));

        // the read side shows it back
        var back = await c.Get("api/card/editor");
        Assert.Equal("Ace pilot", back["profile"]!["titleCustom"]!.GetValue<string>());
        Assert.Equal("t0", back["messages"]!["team"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(6, back["costumes"]!.AsArray().First(m => m!["suitId"]!.GetValue<int>() == 1101)!["costumeId"]!.GetValue<int>());
        Assert.Single(Directory.GetFiles(Path.Combine(c.Data, "card-edit-backups", "card-" + id), "*.json"));
    }

    [Fact]
    public async Task Bad_values_are_refused_and_change_nothing()
    {
        var (c, id, _, f) = await Owned();
        await using var _c = c; using var _f = f;
        long Rev() => c.Rt.Server!.Context.Cards.FindById(id)!.Revision;
        async Task Bad(object body, string code)
        {
            var r = await c.PostRaw("api/card/editor", body);
            var text = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == HttpStatusCode.BadRequest, text);
            Assert.Contains(code, text);
        }
        await Bad(new { revision = Rev(), messages = new { solo = new[] { new { id = 1, text = "x" } } } }, "messages");
        await Bad(new { revision = Rev(), messages = new { solo = Enumerable.Range(0, 6).Select(_ => new { id = 1, text = new string('x', 40) }) } }, "messages");
        await Bad(new { revision = Rev(), stickers = new[] { new { suitId = 10001, background = 1, effect = 1, pilotImage = false } } }, "stickers");
        await Bad(new { revision = Rev(), stickers = new[] { new { suitId = 1101, background = 1, effect = 1, pilotImage = false, trackerTexts = new[] { "a", "b" } } } }, "stickers");
        await Bad(new { revision = Rev(), navi = new { ui = 5000 } }, "navigator");
        await Bad(new { revision = Rev(), costumes = new[] { new { suitId = 4242, costumeId = 1 } } }, "costumes");
        await Bad(new { revision = Rev(), skins = new[] { new { suitId = 0, skinId = 1 } } }, "skins");
        await Bad(new { revision = Rev(), training = new { suitId = 1101, cpuLevel = 50 } }, "range");
        await Bad(new { revision = Rev(), profile = new { titleCustom = "bad\u0001text" } }, "title");
        await Bad(new { revision = Rev(), profile = new { defaultSuitId = 7777 } }, "unknown_id");

        // with a labels file listing titles, only listed (or current) titles are accepted
        File.WriteAllText(Path.Combine(c.Data, "playerlist-labels.json"), "{\"titles\": {\"601\": \"Rookie\"}, \"badges\": {}}");
        await Bad(new { revision = Rev(), profile = new { titleTextId = 602 } }, "unknown_id");
        await c.Post("api/card/editor", new { revision = Rev(), profile = new { titleTextId = 601 } });
        Assert.Equal(601u, c.Rt.Server!.Context.Cards.FindById(id)!.User.CustomizeGroup.DefaultTitleCustomize.TitleTextId);
    }

    [Fact]
    public async Task Refused_while_the_card_is_in_a_cab_and_operator_cannot_edit()
    {
        var (c, id, _, f) = await Owned();
        await using var _c = c; using var _f = f;
        var rev = c.Rt.Server!.Context.Cards.FindById(id)!.Revision;
        c.Rt.Server!.Context.Cards.OpenSession(id, null, "CAB-TEST", TimeSpan.FromMinutes(5));
        var r = await c.PostRaw("api/card/editor", new { revision = rev, profile = new { markerColorId = 4 } });
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("card_in_use", await r.Content.ReadAsStringAsync());
        Assert.Equal(0, c.Rt.Server!.Context.Cards.FindById(id)!.LoadCard.MobileUserGroup.MarkerColorId);

        await c.Post("api/logout", new { });
        var op = await c.PostRaw("api/card/editor", new { revision = rev, profile = new { markerColorId = 4 } });
        Assert.Equal(HttpStatusCode.Forbidden, op.StatusCode);
    }

    [Fact]
    public async Task Card_page_loads_the_full_editor_script()
    {
        await using var c = await TestClient.Start();
        var html = System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("card.html")!);
        Assert.Contains("/cardedit.js", html);
        var js = System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("cardedit.js")!);
        // [2026-11-19] VS. Mobile layout: Customize then Player settings, pictures only through /api/img
        var order = new[] { "Titles", "Gauge", "Navi", "Pilot costumes", "MS skins", "Battle BGM", "Stickers",
            "Name", "Favorite suits", "Messages", "Training", "Gamepad", "Play options" };
        var tabs = js.IndexOf("const TABS", StringComparison.Ordinal);
        var at = order.Select(t => js.IndexOf('"' + t + '"', tabs, StringComparison.Ordinal)).ToArray();
        Assert.All(at, i => Assert.True(i > 0));
        Assert.Equal(at.OrderBy(i => i), at);
        Assert.Contains("\"/api/img/\"", js);
        Assert.Contains("oe-tile", js);   // text tile when a picture is missing
        Assert.Contains("/cardedit.css", html);
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("cardedit.css")).StatusCode);
        var served = await c.Http.GetAsync("cardedit.js");
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
    }

    [Fact]
    public async Task Old_editor_style_saves_add_stickers_navigators_and_skins_the_card_lacks()
    {
        var (c, id, _, f) = await Owned();
        await using var _c = c; using var _f = f;
        var rev = c.Rt.Server!.Context.Cards.FindById(id)!.Revision;
        await c.Post("api/card/editor", new
        {
            revision = rev,
            stickers = new object[]
            {
                new { suitId = 0, background = 3, effect = 4, pilotImage = true, trackers = new[] { new { type = 1, textId = 2 }, new { type = 9, textId = 0 }, new { type = 8, textId = 0 } } },
                new { suitId = 1101, background = 4, effect = 5, pilotImage = false, poses = new[] { 0, 3 }, trackers = new[] { new { type = 2, textId = 13 } } },
            },
            navi = new { ui = 33, costumes = new Dictionary<string, uint> { ["34"] = 1 } },
            skins = new[] { new { suitId = 2222, skinId = 1 } },
        });
        var card = c.Rt.Server!.Context.Cards.FindById(id)!;
        var lc = card.LoadCard.MobileUserGroup;
        var def = lc.PlayerSticker.Single(p => p.MstMobileSuitId == 0);
        Assert.Equal(3u, def.StickerBackgroundId);
        Assert.Equal(new uint[] { 1, 9, 8 }, def.Tracker.Select(t => t.Type).ToArray());
        var ms = lc.PlayerSticker.Single(p => p.MstMobileSuitId == 1101);
        Assert.Equal(new uint[] { 0, 3 }, ms.PoseId.ToArray());
        Assert.Single(ms.Tracker);
        Assert.Equal(13u, ms.Tracker[0].TextId);
        Assert.True(card.User.GuestNavs.Single(n => n.GuestNavId == 33).GuestNavSettingFlag);
        Assert.Equal(1u, card.User.GuestNavs.Single(n => n.GuestNavId == 34).GuestNavCostume);
        Assert.False(card.User.GuestNavs.Single(n => n.GuestNavId == 10).GuestNavSettingFlag);
        Assert.Equal(1u, card.User.SkinChangeMobilesuits.Single(s => s.MstMobileSuitId == 2222).SkinId);
        var ed = await c.Get("api/card/editor");
        Assert.Equal("BRAVO", ed["name"]!.GetValue<string>());
        Assert.NotNull(ed["level"]!["level"]);
        Assert.Equal(2, ed["stickers"]!.AsArray().Single(x => x!["suitId"]!.GetValue<int>() == 1101)!["poses"]!.AsArray().Count);
    }
}
