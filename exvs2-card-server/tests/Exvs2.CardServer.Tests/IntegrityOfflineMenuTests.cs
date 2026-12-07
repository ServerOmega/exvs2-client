using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Protocol.Game;
using Xunit;
using LcUser = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-07 integrity gate] A cab the gate cut off gets card replies without the VS. Mobile data (PreLoadCard user and matching_tag,
/// LoadCard mobile_user_group), so the game greys out every online mode and leaves only Local Match. A cab that passes is untouched, and
/// the saved card never changes. Its row also says what to do: "Online play is off for this cab. Use Local Match."
/// </summary>
public class IntegrityOfflineMenuTests
{
    /// <summary>A card registered on a good boot, with VS. Mobile data saved on it.</summary>
    static async Task<(FakeCab Cab, FakeCard Card, uint Pilot, string Before)> Setup(TestServer s, int n)
    {
        var cab = new FakeCab();
        Assert.Equal(Error.Success, (await s.Send(cab.RegisterPcb())).Error);
        var card = FakeCard.Make(n);
        var (_, pilot) = await cab.Login(s, card);
        var rec = s.Ctx.Cards.FindByPilot(pilot)!;
        s.Ctx.Cards.Update(rec.CardId, x => { (x.LoadCard.MobileUserGroup ??= new LcUser()).MobileUserId = 4242; x.LoadCard.MobileUserGroup.MarkerColorId = 3; return true; });
        return (cab, card, pilot, Saved(s, pilot));
    }

    static string Saved(TestServer s, uint pilot)
    {
        var r = s.Ctx.Cards.FindByPilot(pilot)!;
        return Convert.ToHexString(Google.Protobuf.MessageExtensions.ToByteArray(r.LoadCard)) + "|" + Convert.ToHexString(Google.Protobuf.MessageExtensions.ToByteArray(r.User));
    }

    static async Task Boot(TestServer s, FakeCab cab, bool pass)
    {
        s.Ctx.Game.CabIntegrityBoot = (_, _) => pass;
        Assert.Equal(Error.Success, (await s.Send(cab.RegisterPcb())).Error);
    }

    [Fact]
    public async Task A_cut_off_cab_gets_card_replies_without_the_VS_Mobile_data_and_the_saved_card_keeps_it()
    {
        await using var s = await TestServer.Start();
        var (cab, card, pilot, before) = await Setup(s, 32);
        await Boot(s, cab, pass: false);
        var pre = await s.Send(cab.PreLoad(card));
        Assert.Equal(Error.Success, pre.Error);
        Assert.Equal(AcidError.AcidSuccess, pre.PreLoadCard.AcidError);
        Assert.Null(pre.PreLoadCard.User);
        Assert.Null(pre.PreLoadCard.MatchingTag);
        Assert.Equal(pilot, pre.PreLoadCard.AmId);                     // still the player's own card and profile
        Assert.NotNull(pre.PreLoadCard.LoadPlayer);
        var load = await s.Send(cab.Load(pre.PreLoadCard.SessionId, pilot));
        Assert.Equal(Error.Success, load.Error);
        Assert.Null(load.LoadCard.MobileUserGroup);                    // mobile_user_id goes with it
        Assert.NotNull(load.LoadCard.PilotDataGroup);
        Assert.Equal(before, Saved(s, pilot));                         // nothing saved changed
    }

    [Fact]
    public async Task It_needs_no_setting_and_no_file_and_comes_back_to_normal_once_the_cab_passes_at_its_next_boot()
    {
        await using var s = await TestServer.Start();
        var (cab, card, pilot, before) = await Setup(s, 33);
        await Boot(s, cab, pass: false);
        Assert.Null((await s.Send(cab.PreLoad(card))).PreLoadCard.User);
        await Boot(s, cab, pass: true);                                // fixed and restarted
        var again = await s.Send(cab.PreLoad(card));
        Assert.NotNull(again.PreLoadCard.User);
        Assert.Equal(3, (await s.Send(cab.Load(again.PreLoadCard.SessionId, pilot))).LoadCard.MobileUserGroup.MarkerColorId);
        Assert.Equal(before, Saved(s, pilot));
        await Boot(s, cab, pass: false);                               // broken again
        Assert.Null((await s.Send(cab.PreLoad(card))).PreLoadCard.User);
        Assert.Equal(before, Saved(s, pilot));
    }

    [Fact]
    public async Task A_cab_that_passes_keeps_the_normal_card_replies()
    {
        await using var s = await TestServer.Start();
        var (cab, card, pilot, _) = await Setup(s, 34);
        await Boot(s, cab, pass: true);
        var pre = await s.Send(cab.PreLoad(card));
        Assert.Equal(AcidError.AcidSuccess, pre.PreLoadCard.AcidError);
        Assert.NotNull(pre.PreLoadCard.User);
        Assert.Equal(pilot, pre.PreLoadCard.AmId);
        Assert.Equal(3, (await s.Send(cab.Load(pre.PreLoadCard.SessionId, pilot))).LoadCard.MobileUserGroup.MarkerColorId);
    }

    [Fact]
    public async Task One_cut_off_cab_does_not_change_another_cabs_replies()
    {
        await using var s = await TestServer.Start();
        var (cab, card, _, _) = await Setup(s, 35);
        var other = new FakeCab("FAKEPCB00002");
        Assert.Equal(Error.Success, (await s.Send(other.RegisterPcb())).Error);
        var otherCard = FakeCard.Make(37);
        await other.Login(s, otherCard);
        var pass = false;                                              // only the first cab fails the check
        s.Ctx.Game.CabIntegrityBoot = (_, _) => pass;
        await s.Send(cab.RegisterPcb());
        pass = true;
        await s.Send(other.RegisterPcb());
        Assert.NotNull((await s.Send(other.PreLoad(otherCard))).PreLoadCard.User);
        Assert.Null((await s.Send(cab.PreLoad(card))).PreLoadCard.User);
        Assert.NotNull((await s.Send(other.PreLoad(otherCard))).PreLoadCard.User);
    }

    [Fact]
    public async Task A_cab_cut_off_when_the_Client_starts_later_also_gets_replies_without_the_VS_Mobile_data()
    {
        await using var s = await TestServer.Start();
        var late = new FakeCab("FAKEPCB00003");
        var card = FakeCard.Make(36);
        await late.Login(s, card);                                     // card made before any verdict
        Assert.NotNull((await s.Send(late.PreLoad(card))).PreLoadCard.User);
        s.Ctx.Game.CabIntegrityBlocked = _ => true;                    // the Client started after the cab booted: no boot verdict, it asks now
        Assert.Null((await s.Send(late.PreLoad(card))).PreLoadCard.User);
    }

    [Fact]
    public void The_row_line_tells_a_cut_off_cab_to_use_Local_Match_and_never_names_a_server_or_a_place()
    {
        var bad = new IntegrityVerdict(new[] { new IntegrityProblem(IntegrityPart.Exe, IntegrityState.Modified) });
        Assert.Equal("Game exe is modified. Online play is off for this cab. Use Local Match.", bad.RowLine);
        var hook = new IntegrityVerdict(new[] { new IntegrityProblem(IntegrityPart.Hook, IntegrityState.Missing) });
        Assert.Equal("Hook file is missing. Online play is off for this cab. Use Local Match. Press Play to install it.", hook.RowLine);
        // a change that only takes effect at the cab's next start doesn't cut it off yet, so it isn't told to use Local Match
        var later = new IntegrityVerdict(new[] { new IntegrityProblem(IntegrityPart.Exe, IntegrityState.Modified) }, Later: true);
        Assert.Equal("Game exe is modified. Online play will be off for this cab when it restarts.", later.RowLine);
        Assert.Null(IntegrityVerdict.Clean.RowLine);
        foreach (var l in new[] { bad.RowLine!, hook.RowLine!, later.RowLine! })
            foreach (var word in new[] { "server", "http", "127.", "colour" }) Assert.DoesNotContain(word, l, StringComparison.OrdinalIgnoreCase);
    }
}
