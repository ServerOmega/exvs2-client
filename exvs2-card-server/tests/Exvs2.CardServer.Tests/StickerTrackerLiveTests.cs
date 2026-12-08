using Exvs2.CardServer.Core.Cards;
using System.Text;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;
using LcUser = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup;
using Tracker = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup.Types.PlayerSticker.Types.Tracker;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-07 sticker trackers] Sticker trackers show live numbers in the LoadCard reply (the saved card is untouched), the
/// frame rarity follows the image folder's tracker list, and a sticker with the pilot image and cut-in on gets a default
/// costume so the cut-in shows. Synthetic cards and a synthetic tracker list only.
/// </summary>
public class StickerTrackerLiveTests
{
    private static StickerStatValues.Numbers Numbers(uint suit = 0) => new(
        Battles: 40, Wins: 10, Damage: 123456, Defeated: 77, TenWins: 2, NoDamage: 3, ExBurstDamage: 999, Level: 25, RateSolo: 1612.7f, RateTeam: 1500f,
        Suits: new Dictionary<uint, StickerStatValues.SuitNumbers> { [suit] = new(8, 6, 5000, 9, 1, 1, 50) },
        SuitUses: new Dictionary<uint, uint> { [suit] = 30 });

    private static Tracker T(uint id, uint type = 1) => new() { Type = type, TextId = id, CustomText = "" };

    [Fact]
    public void Player_and_suit_numbers_go_into_the_right_trackers()
    {
        var lc = new Response.Types.LoadCard { MobileUserGroup = new LcUser() };
        var def = new LcUser.Types.PlayerSticker { MstMobileSuitId = 0 };
        def.Tracker.Add(T(1)); def.Tracker.Add(T(8)); def.Tracker.Add(T(10));
        var suit = new LcUser.Types.PlayerSticker { MstMobileSuitId = 501 };
        suit.Tracker.Add(T(12, 2)); suit.Tracker.Add(T(19, 2)); suit.Tracker.Add(T(0, StickerStatValues.EmptyType));
        lc.MobileUserGroup.PlayerSticker.Add(def); lc.MobileUserGroup.PlayerSticker.Add(suit);
        Assert.True(StickerStatValues.NeedsNumbers(lc));

        Assert.Equal(5, StickerStatValues.Fill(lc, Numbers(501), null));
        Assert.Equal(40u, def.Tracker[0].IntgerTrackerValue);
        Assert.Equal(25f, def.Tracker[1].FloatTrackerValue);         // 10 of 40 = 25 %
        Assert.False(def.Tracker[1].HasIntgerTrackerValue);
        Assert.Equal(1612u, def.Tracker[2].IntgerTrackerValue);      // class rate as a whole number
        Assert.Equal(8u, suit.Tracker[0].IntgerTrackerValue);
        Assert.Equal(75f, suit.Tracker[1].FloatTrackerValue);
        Assert.False(suit.Tracker[2].HasIntgerTrackerValue);         // empty slot keeps nothing
        Assert.False(suit.Tracker[2].HasFloatTrackerValue);
    }

    [Fact]
    public void Rarity_follows_the_tracker_list_thresholds()
    {
        const string list = """[{"Id":0,"Type":8},{"Id":1,"Type":1,"Threshold":[0,10,20,30]},{"Id":12,"Type":2,"Threshold":[0,2,4]}]""";
        const string ranks = """[{"Id":1,"MinimumPoint":0},{"Id":3,"MinimumPoint":20},{"Id":5,"MinimumPoint":100}]""";
        var cat = StickerStatValues.ParseCatalog(list, ranks);
        Assert.NotNull(cat);
        var a = T(1); var b = T(12, 2);
        StickerStatValues.FillOne(a, 0, Numbers(501), cat);
        StickerStatValues.FillOne(b, 501, Numbers(501), cat);
        Assert.Equal(2u, a.Rarity);   // player level 25 reaches the 20 step
        Assert.Equal(1u, b.Rarity);   // 30 uses = mastery rank 3, which reaches the 2 step
        Assert.Null(StickerStatValues.ParseCatalog("not json", "[]"));
    }

    [Fact]
    public void Cut_in_needs_the_pilot_image_and_gets_a_default_costume()
    {
        var on = new LcUser.Types.PlayerSticker { PilotImageDispFlag = true, CutinImageUseFlag = true };
        StickerStatValues.CutIn(on);
        Assert.Equal(new uint[] { 0 }, on.CostumeId.ToArray());
        var kept = new LcUser.Types.PlayerSticker { PilotImageDispFlag = true, CutinImageUseFlag = true };
        kept.CostumeId.Add(4);
        StickerStatValues.CutIn(kept);
        Assert.Equal(new uint[] { 4 }, kept.CostumeId.ToArray());
        var noPilot = new LcUser.Types.PlayerSticker { PilotImageDispFlag = false, CutinImageUseFlag = true };
        StickerStatValues.CutIn(noPilot);
        Assert.False(noPilot.CutinImageUseFlag);
        Assert.Empty(noPilot.CostumeId);
    }

    [Fact]
    public async Task LoadCard_reply_has_live_numbers_and_the_saved_card_does_not()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(306));
        Assert.Equal(Error.Success, (await s.Send(cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_800_000_000))).Error);
        Assert.Equal(Error.Success, (await s.Send(cab.OnlineResult(session, pilot, false, OnlineMatchingMode.OmmFree, 1_800_000_100))).Error);
        var rec = s.Ctx.Cards.FindByPilot(pilot)!;
        s.Ctx.Cards.Update(rec.CardId, x =>
        {
            var st = x.LoadCard.MobileUserGroup.PlayerSticker.FirstOrDefault(p => p.MstMobileSuitId == 0);
            if (st is null) { st = new LcUser.Types.PlayerSticker { MstMobileSuitId = 0 }; x.LoadCard.MobileUserGroup.PlayerSticker.Add(st); }
            st.Tracker.Clear(); st.Tracker.Add(T(1)); st.Tracker.Add(T(2)); st.Tracker.Add(T(8));
            st.PilotImageDispFlag = true; st.CutinImageUseFlag = true;
            return true;
        });
        var load = await s.Send(cab.Load(session, pilot));
        Assert.Equal(Error.Success, load.Error);
        var sent = load.LoadCard.MobileUserGroup.PlayerSticker.Single(p => p.MstMobileSuitId == 0);
        Assert.Equal((2u, 1u, 50f), (sent.Tracker[0].IntgerTrackerValue, sent.Tracker[1].IntgerTrackerValue, sent.Tracker[2].FloatTrackerValue));
        Assert.Equal(new uint[] { 0 }, sent.CostumeId.ToArray());
        var saved = s.Ctx.Cards.FindByPilot(pilot)!.LoadCard.MobileUserGroup.PlayerSticker.Single(p => p.MstMobileSuitId == 0);
        Assert.False(saved.Tracker[0].HasIntgerTrackerValue);
        Assert.Empty(saved.CostumeId);
    }

    [Fact]
    public void Sticker_editor_has_a_cut_in_switch_tied_to_the_pilot_image()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("cardedit.js")!);
        Assert.Contains("sw(\"Pilot Cut-in\"", js);
        Assert.Contains("cutinImage: pil.get() && cut.get()", js);
        Assert.Contains("Pilot Cut-in needs Pilot Image Display on.", js);
    }
}
