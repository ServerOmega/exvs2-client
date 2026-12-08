using System.Net;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-21] Card "in use" locks clear as soon as the cab is gone, and the owner can Unlock a stuck card.</summary>
public class CardSessionLockTests
{
    [Fact]
    public void ShouldEnd_clears_sessions_of_closed_cabs_and_keeps_running_ones()
    {
        var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["pcbAAAA"] = false, ["pcbBBBB"] = true };
        Assert.True(CabSessions.ShouldEnd("pcbAAAA", map, true));
        Assert.False(CabSessions.ShouldEnd("pcbBBBB", map, true));
        Assert.False(CabSessions.ShouldEnd("pcbUNKN", map, true));
        Assert.True(CabSessions.ShouldEnd("pcbUNKN", map, false));
        Assert.True(CabSessions.ShouldEnd("pcbAAAA", new Dictionary<string, bool>(), false));
    }

    [Fact]
    public async Task Closing_a_cab_ends_its_card_session_at_once()
    {
        await using var c = await TestClient.Start();
        var (id, folder) = await CardInFolder(c, "EXVS2IB_V29_P3", "TEST-SERIAL-CAB3-0001");
        Assert.Equal(Redact.Serial("TEST-SERIAL-CAB3-0001"), c.Rt.Server!.Context.Cards.ActiveCabinet(id));
        c.Rt.Parity.Here.Seen(id);
        Assert.Contains(id, c.Rt.Parity.Here.Active());
        c.Rt.Parity.CabClosed(folder);
        Assert.Null(c.Rt.Server!.Context.Cards.ActiveCabinet(id));
        Assert.Empty(c.Rt.Server!.Context.Cards.OpenSessions());
        Assert.DoesNotContain(id, c.Rt.Parity.Here.Active());
    }

    [Fact]
    public async Task Startup_sweep_ends_sessions_when_no_cab_is_running_and_keeps_them_for_a_running_pcb()
    {
        await using var c = await TestClient.Start();
        var (id, _) = await CardInFolder(c, "EXVS2IB_V29_P3", "TEST-SERIAL-CAB3-0002");
        Assert.NotNull(c.Rt.Server!.Context.Cards.ActiveCabinet(id));
        Assert.True(CabSessions.EndStale(c.Rt, c.Rt.Server!.Context) > 0);
        Assert.Null(c.Rt.Server!.Context.Cards.ActiveCabinet(id));

        // A session for a cabinet that is still marked running is kept.
        var running = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { [Redact.Serial("KEEP-RUNNING-0001")] = true };
        Assert.False(CabSessions.ShouldEnd(Redact.Serial("KEEP-RUNNING-0001"), running, true));
    }

    [Fact]
    public async Task Second_running_cab_cannot_load_the_same_card_until_the_first_session_ends()
    {
        await using var c = await TestClient.Start();
        var game = c.Rt.Server!.Context.Game;
        var card = FakeCard.Make(31);
        var a = new FakeCab("CAB-A-SERIAL-0001");
        var b = new FakeCab("CAB-B-SERIAL-0002");
        var pre = await game.HandleAsync(a.PreLoad(card), CancellationToken.None);
        Assert.Equal(Error.Success, pre.Error);
        uint pilot;
        if (pre.PreLoadCard.IsNewCard)
        {
            var reg = await game.HandleAsync(a.Register(card, pre.PreLoadCard.SessionId), CancellationToken.None);
            Assert.Equal(Error.Success, reg.Error);
            pilot = reg.RegisterCard.PilotId;
        }
        else pilot = pre.PreLoadCard.AmId;
        var load = await game.HandleAsync(a.Load(pre.PreLoadCard.SessionId, pilot), CancellationToken.None);
        Assert.Equal(Error.Success, load.Error);
        var id = Assert.Single(c.Rt.Server!.Context.Cards.List(null, 1, 10).Items).CardId;
        Assert.NotNull(c.Rt.Server!.Context.Cards.ActiveCabinet(id));

        var denied = await game.HandleAsync(b.PreLoad(card), CancellationToken.None);
        Assert.Equal(AcidError.AcidForbidden, denied.PreLoadCard.AcidError);
        Assert.NotNull(c.Rt.Server!.Context.Cards.ActiveCabinet(id));

        c.Rt.Server!.Context.Cards.EndSessionsByPcb(Redact.Serial("CAB-A-SERIAL-0001"));
        var ok = await game.HandleAsync(b.PreLoad(card), CancellationToken.None);
        Assert.Equal(Error.Success, ok.Error);
        Assert.Equal(AcidError.AcidSuccess, ok.PreLoadCard.AcidError);
        Assert.False(string.IsNullOrEmpty(ok.PreLoadCard.SessionId));
    }

    [Fact]
    public async Task Owner_unlock_clears_the_lock_and_another_owner_cannot_use_it()
    {
        var (c, id, a, f) = await OwnedCard();
        await using var _c = c; using var _f = f;
        c.Rt.Server!.Context.Cards.OpenSession(id, null, "CAB-STUCK", TimeSpan.FromMinutes(30));
        Assert.NotNull(c.Rt.Server!.Context.Cards.ActiveCabinet(id));

        var ed = await c.Get("api/card/editor");
        Assert.True(ed["inCab"]!.GetValue<bool>());

        var unlocked = await c.Post("api/card/unlock", new { });
        Assert.False(unlocked["inCab"]!.GetValue<bool>());
        Assert.Null(c.Rt.Server!.Context.Cards.ActiveCabinet(id));

        var rev = c.Rt.Server!.Context.Cards.FindById(id)!.Revision;
        await c.Post("api/card/editor", new { revision = rev, profile = new { markerColorId = 4 } });
        Assert.Equal(4, (int)c.Rt.Server!.Context.Cards.FindById(id)!.LoadCard.MobileUserGroup.MarkerColorId);

        // Operator unlock on the Cabs page (stuck cases).
        c.Rt.Server!.Context.Cards.OpenSession(id, null, "CAB-STUCK-2", TimeSpan.FromMinutes(30));
        var op = await c.Post("api/op/cards/unlock", new { cardId = id });
        Assert.True(op["ok"]!.GetValue<bool>());
        Assert.Null(c.Rt.Server!.Context.Cards.ActiveCabinet(id));
        Assert.Empty(op["view"]!["sessions"]!.AsArray());
    }

    static async Task<(TestClient C, long CardId, FakeCard A, LegacyFixture F)> OwnedCard()
    {
        var c = await TestClient.Start();
        var a = FakeCard.Make(2501);
        var f = new LegacyFixture();
        f.AddCard(a, "BRAVO", 2, 1, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        var card = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        await c.Post("api/card/login", new { accessCode = a.AccessCode, chipId = a.ChipId });
        return (c, card.CardId, a, f);
    }

    static async Task<(long CardId, string Folder)> CardInFolder(TestClient c, string name, string serial)
    {
        var dir = ParityFixtures.GameFolder(c.Dir, name);
        File.AppendAllText(Path.Combine(dir, "config.ini"), "serial=" + serial + "\r\n");
        var added = c.Rt.Games.Add(dir, name);
        c.Rt.Games.SetUseClientCard(added.Id, false); // this test loads the card sent on the wire
        var card = FakeCard.Make(Math.Abs(serial.GetHashCode() % 9000) + 100);
        var game = c.Rt.Server!.Context.Game;
        var cab = new FakeCab(serial);
        var pre = await game.HandleAsync(cab.PreLoad(card), CancellationToken.None);
        uint pilot;
        if (pre.PreLoadCard.IsNewCard)
        {
            var reg = await game.HandleAsync(cab.Register(card, pre.PreLoadCard.SessionId), CancellationToken.None);
            pilot = reg.RegisterCard.PilotId;
        }
        else pilot = pre.PreLoadCard.AmId;
        await game.HandleAsync(cab.Load(pre.PreLoadCard.SessionId, pilot), CancellationToken.None);
        var id = c.Rt.Server!.Context.Cards.OpenSessions().Single(s => s.CardId is not null).CardId!.Value;
        return (id, dir);
    }

    [Fact]
    public async Task SaveCharge_ends_the_cab_session_so_another_cab_can_load_the_card()
    {
        await using var c = await TestClient.Start();
        var game = c.Rt.Server!.Context.Game;
        var card = FakeCard.Make(41);
        var a = new FakeCab("CAB-A-SERIAL-0003");
        var b = new FakeCab("CAB-B-SERIAL-0004");
        var pre = await game.HandleAsync(a.PreLoad(card), CancellationToken.None);
        Assert.Equal(Error.Success, pre.Error);
        uint pilot = pre.PreLoadCard.IsNewCard
            ? (await game.HandleAsync(a.Register(card, pre.PreLoadCard.SessionId), CancellationToken.None)).RegisterCard.PilotId
            : pre.PreLoadCard.AmId;
        await game.HandleAsync(a.Load(pre.PreLoadCard.SessionId, pilot), CancellationToken.None);
        var id = Assert.Single(c.Rt.Server!.Context.Cards.List(null, 1, 10).Items).CardId;
        Assert.NotNull(c.Rt.Server!.Context.Cards.ActiveCabinet(id));

        var charge = await game.HandleAsync(a.Charge(), CancellationToken.None);
        Assert.Equal(Error.Success, charge.Error);
        Assert.Equal(Coverage.Implemented, GameService.Table[MethodType.MthdSaveCharge]);
        Assert.NotEmpty(charge.SaveCharge.SaveChargeResult);
        Assert.All(charge.SaveCharge.SaveChargeResult, r => Assert.Equal(Response.Types.SaveCharge.Types.SaveChargeResult.Types.Hc2Error.Hc2Success, r.Hc2Error));
        Assert.Null(c.Rt.Server!.Context.Cards.ActiveCabinet(id));

        var ok = await game.HandleAsync(b.PreLoad(card), CancellationToken.None);
        Assert.Equal(Error.Success, ok.Error);
        Assert.Equal(AcidError.AcidSuccess, ok.PreLoadCard.AcidError);
    }

    [Fact]
    public async Task Card_out_clears_this_cards_presence_at_once()
    {
        // [2026-12-08, from #15 by ahhlun] the game's card-out/charge request drops the card from presence now
        await using var c = await TestClient.Start();
        var game = c.Rt.Server!.Context.Game;
        var ended = new List<IReadOnlyList<long>>();
        game.CardSessionsEnded += ended.Add;
        var card = FakeCard.Make(43);
        var a = new FakeCab("CAB-A-SERIAL-0006");
        var pre = await game.HandleAsync(a.PreLoad(card), CancellationToken.None);
        uint pilot = pre.PreLoadCard.IsNewCard
            ? (await game.HandleAsync(a.Register(card, pre.PreLoadCard.SessionId), CancellationToken.None)).RegisterCard.PilotId
            : pre.PreLoadCard.AmId;
        await game.HandleAsync(a.Load(pre.PreLoadCard.SessionId, pilot), CancellationToken.None);
        var id = Assert.Single(c.Rt.Parity.Here.Active());

        // a charge with no open session on this cab changes nothing
        var other = new FakeCab("CAB-B-SERIAL-0007");
        await game.HandleAsync(other.Charge(), CancellationToken.None);
        Assert.Empty(ended);
        Assert.Contains(id, c.Rt.Parity.Here.Active());

        var charge = await game.HandleAsync(a.Charge(), CancellationToken.None);
        Assert.Equal(Error.Success, charge.Error);
        Assert.Equal(id, Assert.Single(Assert.Single(ended)));
        Assert.DoesNotContain(id, c.Rt.Parity.Here.Active());
    }

    [Fact]
    public async Task Same_cab_can_preload_again_after_save_charge()
    {
        await using var c = await TestClient.Start();
        var game = c.Rt.Server!.Context.Game;
        var card = FakeCard.Make(42);
        var a = new FakeCab("CAB-A-SERIAL-0005");
        var pre = await game.HandleAsync(a.PreLoad(card), CancellationToken.None);
        uint pilot = pre.PreLoadCard.IsNewCard
            ? (await game.HandleAsync(a.Register(card, pre.PreLoadCard.SessionId), CancellationToken.None)).RegisterCard.PilotId
            : pre.PreLoadCard.AmId;
        await game.HandleAsync(a.Load(pre.PreLoadCard.SessionId, pilot), CancellationToken.None);
        await game.HandleAsync(a.Charge(), CancellationToken.None);
        var again = await game.HandleAsync(a.PreLoad(card), CancellationToken.None);
        Assert.Equal(Error.Success, again.Error);
        Assert.Equal(AcidError.AcidSuccess, again.PreLoadCard.AcidError);
        Assert.False(string.IsNullOrEmpty(again.PreLoadCard.SessionId));
    }

}
