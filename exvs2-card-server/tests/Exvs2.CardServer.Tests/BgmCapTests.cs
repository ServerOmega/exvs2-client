using System.Net;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;
using Fav = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup.Types.FavoriteMSGroup;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-21 bgm cap] The game's battle BGM playlist buffer holds 8 tracks, so the PreLoadCard and LoadCard
/// replies send at most 8 tracks and no BGM number 0, while the saved card keeps its own list. Synthetic cards only.</summary>
public class BgmCapTests
{
    private static readonly uint[] Twelve = { 2, 3, 0, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
    private static readonly uint[] EightAfterDroppingZero = { 2, 3, 4, 5, 6, 7, 8, 9 };

    [Fact]
    public async Task PreLoadCard_and_LoadCard_cap_bgm_lists_to_8_and_drop_zero_without_changing_the_saved_card()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(7601);
        var (session, pilot) = await cab.Login(s, card);
        var rec = s.Ctx.Cards.FindByPilot(pilot)!;
        s.Ctx.Cards.Update(rec.CardId, c =>
        {
            c.User.FavoriteMobileSuits.Clear();
            var a = new Fav { MstMobileSuitId = 1, BgmPlayMethod = 1, BurstType = 2 };
            a.BgmSettings.AddRange(Twelve);
            var b = new Fav { MstMobileSuitId = 2, BgmPlayMethod = 2, BurstType = 1 };
            b.BgmSettings.AddRange(new uint[] { 20, 21, 22 });
            c.User.FavoriteMobileSuits.Add(a);
            c.User.FavoriteMobileSuits.Add(b);
            c.LoadCard.MobileUserGroup!.Customize.DefaultBgmSettings.Clear();
            c.LoadCard.MobileUserGroup.Customize.DefaultBgmSettings.AddRange(Twelve);
            return true;
        });

        var pre = await s.Send(cab.PreLoad(card));
        Assert.Equal(Error.Success, pre.Error);
        var favs = pre.PreLoadCard.User.FavoriteMobileSuits;
        Assert.Equal(EightAfterDroppingZero, favs.Single(f => f.MstMobileSuitId == 1).BgmSettings.ToArray());
        Assert.Equal(new uint[] { 20, 21, 22 }, favs.Single(f => f.MstMobileSuitId == 2).BgmSettings.ToArray());

        var load = await s.Send(cab.Load(pre.PreLoadCard.SessionId, pilot));
        Assert.Equal(Error.Success, load.Error);
        Assert.Equal(EightAfterDroppingZero, load.LoadCard.MobileUserGroup.Customize.DefaultBgmSettings.ToArray());

        // the saved card is untouched
        var saved = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal(Twelve, saved.User.FavoriteMobileSuits.Single(f => f.MstMobileSuitId == 1).BgmSettings.ToArray());
        Assert.Equal(Twelve, saved.LoadCard.MobileUserGroup!.Customize.DefaultBgmSettings.ToArray());
    }

    [Fact]
    public void Sanitize_keeps_short_lists_and_caps_after_dropping_zero()
    {
        var list = new Google.Protobuf.Collections.RepeatedField<uint> { 5, 6 };
        BgmReply.Sanitize(list);
        Assert.Equal(new uint[] { 5, 6 }, list.ToArray());
        list = new Google.Protobuf.Collections.RepeatedField<uint> { 1, 2, 3, 4, 5, 6, 7, 8, 9 };
        BgmReply.Sanitize(list);
        Assert.Equal(new uint[] { 1, 2, 3, 4, 5, 6, 7, 8 }, list.ToArray());
        Assert.Equal(8, BgmReply.MaxTracks);
        Assert.Equal(8, ClientCardEditor.MaxBgm);
    }

    [Fact]
    public async Task Card_editor_limit_is_8_and_saving_a_longer_list_keeps_the_first_8()
    {
        var c = await TestClient.Start();
        await using var _c = c;
        var a = FakeCard.Make(7602);
        using var f = new LegacyFixture();
        f.AddCard(a, "ALPHA", 2, 1, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        await c.Post("api/card/login", new { accessCode = a.AccessCode, chipId = a.ChipId });

        var ed = await c.Get("api/card/editor");
        var rev = ed["revision"]!.GetValue<long>();
        var saved = await c.Post("api/card/editor", new
        {
            revision = rev,
            customize = new { defaultBgm = Enumerable.Range(2, 12).ToArray(), bgmPlayMethod = 1, bgmSafeMode = false },
            favorites = new object[] { new { suitId = 1, skinId = 0, burstType = 2, bgm = Enumerable.Range(20, 10).ToArray(), bgmPlayMethod = 1 } },
        });
        ed = await c.Get("api/card/editor");
        Assert.Equal(Enumerable.Range(2, 8), ed["customize"]!["defaultBgm"]!.AsArray().Select(x => x!.GetValue<int>()));
        Assert.Equal(Enumerable.Range(20, 8), ed["favorites"]!.AsArray().Single()!["bgm"]!.AsArray().Select(x => x!.GetValue<int>()));

        // BGM number 0 is still refused
        rev = ed["revision"]!.GetValue<long>();
        var bad = await c.PostRaw("api/card/editor", new { revision = rev, customize = new { defaultBgm = new[] { 0 }, bgmPlayMethod = 0, bgmSafeMode = false } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }
}
