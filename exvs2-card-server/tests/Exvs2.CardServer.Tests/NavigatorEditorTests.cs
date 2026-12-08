using System.Text;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Web;
using Xunit;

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
    public void Navi_tab_has_the_battle_picker_and_switches()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("cardedit.js")!);
        Assert.Contains("naviBox(\"In Battle Navigator\"", js);
        Assert.Contains("sw(\"Battle Advice\"", js);
        Assert.Contains("sw(\"Battle Alerts\"", js);
        Assert.Contains("navi: { ui, battle, advise: advise.get(), notify: notify.get()", js);
    }
}
