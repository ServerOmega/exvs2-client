using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Google.Protobuf;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-07] The Navi tab picks the In Battle Navigator and its advice/alert settings as well as the UI
/// Navigator; the single "navigator" choice sets menus and battle alike. Synthetic cards only.</summary>
public class NavigatorEditorTests
{
    private static async Task<(TestClient C, FakeCard Card, LegacyFixture F)> Signed(int n)
    {
        var c = await TestClient.Start();
        var a = FakeCard.Make(n);
        var f = new LegacyFixture();
        f.AddCard(a, "CHARLIE", 2, 1, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        await c.Post("api/card/login", new { accessCode = a.AccessCode, chipId = a.ChipId });
        return (c, a, f);
    }

    [Fact]
    public async Task Navi_tab_sets_battle_navigator_and_its_settings_apart_from_the_ui_one()
    {
        var (c, a, f) = await Signed(94);
        await using var _c = c; using var _f = f;
        var rev = (await c.Get("api/card/editor"))["revision"]!.GetValue<long>();
        await c.Post("api/card/editor", new { revision = rev, navi = new { ui = 8, battle = 9, advise = true, notify = false } });
        var card = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        Assert.True(card.User.GuestNavs.Single(x => x.GuestNavId == 8).GuestNavSettingFlag);
        Assert.False(card.User.GuestNavs.Single(x => x.GuestNavId == 8).BattleNavSettingFlag);
        Assert.True(card.User.GuestNavs.Single(x => x.GuestNavId == 9).BattleNavSettingFlag);
        Assert.True(card.User.CustomizeGroup.BattleNavAdviseFlag);
        Assert.False(card.User.CustomizeGroup.BattleNavNotifyFlag);
        var ed = await c.Get("api/card/editor");
        Assert.True(ed["navi"]!["advise"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_single_navigator_choice_sets_menus_and_battle()
    {
        var (c, a, f) = await Signed(95);
        await using var _c = c; using var _f = f;
        var rev = (await c.Get("api/card/editor"))["revision"]!.GetValue<long>();
        await c.Post("api/card/editor", new { revision = rev, navi = new { ui = 8, battle = 9 } });
        rev = (await c.Get("api/card/editor"))["revision"]!.GetValue<long>();
        await c.Post("api/card/editor", new { revision = rev, navigator = 8 });
        var card = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        var eight = card.User.GuestNavs.Single(x => x.GuestNavId == 8);
        Assert.True(eight.GuestNavSettingFlag && eight.BattleNavSettingFlag);
        Assert.False(card.User.GuestNavs.Single(x => x.GuestNavId == 9).BattleNavSettingFlag);
    }

    [Fact]
    public async Task Both_navigators_round_trip_to_the_cab()
    {
        var (c, a, f) = await Signed(96);
        await using var _c = c; using var _f = f;
        var rev = (await c.Get("api/card/editor"))["revision"]!.GetValue<long>();
        // Neia E Pique is navigator 49, Kano Clans is navigator 47 (catalog ids, same numbers the game uses).
        await c.Post("api/card/editor", new { revision = rev, navi = new { ui = 49, battle = 47, advise = true, notify = true } });
        var ed = await c.Get("api/card/editor");
        var navs = ed["navigators"]!.AsArray();
        Assert.True(navs.Single(n => n!["id"]!.GetValue<int>() == 49)!["selected"]!.GetValue<bool>());
        Assert.False(navs.Single(n => n!["id"]!.GetValue<int>() == 49)!["battle"]!.GetValue<bool>());
        Assert.True(navs.Single(n => n!["id"]!.GetValue<int>() == 47)!["battle"]!.GetValue<bool>());
        Assert.True(ed["navi"]!["advise"]!.GetValue<bool>());
        Assert.True(ed["navi"]!["notify"]!.GetValue<bool>());

        var pre = await c.Rt.Server!.Context.Game.HandleAsync(new FakeCab().PreLoad(a), default);
        var sent = pre.PreLoadCard.User.GuestNavs;
        var ui = sent.Single(n => n.GuestNavId == 49);
        var battle = sent.Single(n => n.GuestNavId == 47);
        Assert.True(ui.GuestNavSettingFlag);
        Assert.False(ui.BattleNavSettingFlag);
        Assert.True(battle.BattleNavSettingFlag);
        Assert.False(battle.GuestNavSettingFlag);
        Assert.Equal(9999u, battle.GuestNavRemains);
        Assert.False(battle.HasGuestNavCostume);
        Assert.True(pre.PreLoadCard.User.CustomizeGroup.BattleNavAdviseFlag);
        Assert.True(pre.PreLoadCard.User.CustomizeGroup.BattleNavNotifyFlag);

        var again = Response.Parser.ParseFrom(pre.ToByteArray());
        var wire = again.PreLoadCard.User.GuestNavs.Single(n => n.GuestNavId == 47);
        Assert.True(wire.BattleNavSettingFlag);
        Assert.True(wire.HasBattleNavSettingFlag);
        Assert.False(wire.HasGuestNavCostume);

        var load = await c.Rt.Server!.Context.Game.HandleAsync(new FakeCab().Load(pre.PreLoadCard.SessionId, pre.PreLoadCard.LoadPlayer.PilotId), default);
        Assert.True(load.LoadCard.MobileUserGroup.PaidFlag);
    }

    [Fact]
    public async Task A_chosen_navigator_is_added_to_the_unlock_list_the_game_reads_at_startup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-nav-release-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        var tables = Path.Combine(dir, "tables.json");
        File.WriteAllText(tables, "{\"loadGameData\":{\"release_guest_nav_id\":[1]}}");
        var cfg = TestServer.BaseConfig();
        cfg.GameData.TablesPath = tables;
        await using var s = await TestServer.Start(cfg);
        var cab = new FakeCab();
        var (_, pilot) = await cab.Login(s, FakeCard.Make(97));
        s.Ctx.Cards.Update(s.Ctx.Cards.FindByPilot(pilot)!.CardId, c =>
        {
            c.User.GuestNavs.Add(new Response.Types.PreLoadCard.Types.MobileUserGroup.Types.GuestNavGroup { GuestNavId = 49, GuestNavSettingFlag = true, GuestNavRemains = 9999 });
            c.User.GuestNavs.Add(new Response.Types.PreLoadCard.Types.MobileUserGroup.Types.GuestNavGroup { GuestNavId = 47, BattleNavSettingFlag = true, GuestNavRemains = 9999 });
            return true;
        });
        var ids = (await s.Send(cab.R(MethodType.MthdLoadGameData))).LoadGameData.ReleaseGuestNavId;
        Assert.Contains(1u, ids);
        Assert.Contains(49u, ids);
        Assert.Contains(47u, ids);
    }

    [Fact]
    public void Navi_tab_has_the_battle_picker_and_switches()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("cardedit.js")!);
        Assert.Contains("naviBox(\"In Battle Navigator\"", js);
        Assert.Contains("sw(\"Battle Advice\"", js);
        Assert.Contains("sw(\"Battle Alerts\"", js);
        Assert.Contains("navi: { ui, battle, advise: advise.get(), notify: notify.get()", js);
    }
}
