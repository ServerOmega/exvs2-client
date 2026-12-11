using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Xunit;
using GuestNav = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup.Types.GuestNavGroup;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-07 navigators] A navigator added by the card editor or from a match result is saved with guest_nav_remains 9999,
/// as the previous card server did, and the PreLoadCard reply fills 9999 for a navigator whose remains is missing or 0,
/// without changing the saved card. Synthetic cards only.
/// </summary>
public class NavigatorRemainsTests
{
    [Fact]
    public void Defaults_fill_missing_or_zero_remains_on_the_reply_copy_only()
    {
        var u = new Response.Types.PreLoadCard.Types.MobileUserGroup();
        u.GuestNavs.Add(new GuestNav { GuestNavId = 5, GuestNavSettingFlag = true });          // missing
        u.GuestNavs.Add(new GuestNav { GuestNavId = 6, GuestNavRemains = 0 });                  // explicit 0
        u.GuestNavs.Add(new GuestNav { GuestNavId = 7, GuestNavRemains = 12 });                 // kept
        var filled = CardDefaults.Normalize(null, u, null);
        Assert.Contains("navigator_remains", filled);
        Assert.Equal(CardDefaults.NavigatorRemains, u.GuestNavs[0].GuestNavRemains);
        Assert.True(u.GuestNavs[0].HasGuestNavRemains);
        Assert.Equal(CardDefaults.NavigatorRemains, u.GuestNavs[1].GuestNavRemains);
        Assert.Equal(12u, u.GuestNavs[2].GuestNavRemains);
        Assert.Equal(9999u, CardDefaults.NavigatorRemains);
    }

    [Fact]
    public async Task PreLoadCard_reply_carries_remains_9999_and_the_saved_card_is_unchanged()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(91);
        var (_, pilot) = await cab.Login(s, card);
        var rec = s.Ctx.Cards.FindByPilot(pilot)!;
        // a card whose navigator was saved without remains (as earlier builds of the card editor did)
        s.Ctx.Cards.Update(rec.CardId, x =>
        {
            x.User.GuestNavs.Add(new GuestNav { GuestNavId = 5, GuestNavSettingFlag = true });
            return true;
        });
        Assert.False(s.Ctx.Cards.FindByPilot(pilot)!.User.GuestNavs.Single().HasGuestNavRemains);

        var pre = await s.Send(cab.PreLoad(card));
        Assert.Equal(Error.Success, pre.Error);
        var sent = Assert.Single(pre.PreLoadCard.User.GuestNavs);
        Assert.Equal(5u, sent.GuestNavId);
        Assert.True(sent.HasGuestNavRemains);
        Assert.Equal(9999u, sent.GuestNavRemains);
        Assert.True(sent.GuestNavSettingFlag);

        var stored = Assert.Single(s.Ctx.Cards.FindByPilot(pilot)!.User.GuestNavs);
        Assert.False(stored.HasGuestNavRemains);
    }

    [Fact]
    public async Task Card_editor_saves_a_new_navigator_with_remains_9999()
    {
        await using var c = await TestClient.Start();
        var a = FakeCard.Make(92);
        var f = new LegacyFixture();
        f.AddCard(a, "CHARLIE", 2, 1, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        await c.Post("api/card/login", new { accessCode = a.AccessCode, chipId = a.ChipId });
        using var _f = f;
        var ed = await c.Get("api/card/editor");
        var rev = ed["revision"]!.GetValue<long>();
        await c.Post("api/card/editor", new { revision = rev, navi = new { ui = 8 } });

        var card = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        var n = Assert.Single(card.User.GuestNavs);
        Assert.Equal(8u, n.GuestNavId);
        Assert.True(n.GuestNavSettingFlag);
        Assert.True(n.HasGuestNavRemains);
        Assert.Equal(9999u, n.GuestNavRemains);
    }

    [Fact]
    public async Task Match_result_adds_a_navigator_with_remains_9999()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(93));
        var r = cab.R(MethodType.MthdSaveVscResult);
        var save = ProtoRequired.Fill(new Request.Types.SaveVscResult { SessionId = session, PilotId = pilot });
        save.Result.GuestNavId = 4;
        save.Result.GuestNavFamiliarity = 20;
        r.SaveVscResult = save;
        Assert.Equal(Error.Success, (await s.Send(r)).Error);

        var n = Assert.Single(s.Ctx.Cards.FindByPilot(pilot)!.User.GuestNavs);
        Assert.Equal(4u, n.GuestNavId);
        Assert.Equal(20u, n.GuestNavFamiliarity);
        Assert.True(n.HasGuestNavRemains);
        Assert.Equal(9999u, n.GuestNavRemains);
    }
}
