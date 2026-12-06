using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-05] A repeat card read keeps the pending session, a session id with stray spaces or capitals still finds its
/// session, a cab whose id does not match finishes with its own pending session for the same card, and every refusal has its own
/// internal reason (the game-facing error is unchanged).
/// </summary>
public class CardRegisterSessionTests
{
    // ---------- repeat PreLoad keeps the pending session ----------

    [Fact]
    public async Task A_repeat_PreLoad_of_the_same_new_card_keeps_the_session_and_Register_works()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(81);
        var first = await s.Send(cab.PreLoad(card));
        var second = await s.Send(cab.PreLoad(card));
        Assert.True(second.PreLoadCard.IsNewCard);
        Assert.Equal(first.PreLoadCard.SessionId, second.PreLoadCard.SessionId);
        Assert.Single(s.Ctx.Cards.OpenSessions());
        // the id from the first read still works after the second read
        var reg = await s.Send(cab.Register(card, first.PreLoadCard.SessionId));
        Assert.Equal(Error.Success, reg.Error);
        Assert.True(reg.RegisterCard.IsRegistered);
    }

    [Fact]
    public async Task A_different_card_on_the_same_cab_still_ends_the_pending_session()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var a = FakeCard.Make(82); var b = FakeCard.Make(83);
        var first = await s.Send(cab.PreLoad(a));
        var second = await s.Send(cab.PreLoad(b));
        Assert.NotEqual(first.PreLoadCard.SessionId, second.PreLoadCard.SessionId);
        Assert.Single(s.Ctx.Cards.OpenSessions());
        // the first card's session is gone, so its Register is refused
        Assert.Equal(Error.ErrRequest, (await s.Send(cab.Register(a, first.PreLoadCard.SessionId))).Error);
        Assert.Equal(Error.Success, (await s.Send(cab.Register(b, second.PreLoadCard.SessionId))).Error);
    }

    [Fact]
    public async Task The_same_new_card_on_another_cab_gets_its_own_session()
    {
        await using var s = await TestServer.Start();
        var cab1 = new FakeCab("CAB-ONE-SERIAL-0001"); var cab2 = new FakeCab("CAB-TWO-SERIAL-0002");
        var card = FakeCard.Make(84);
        var a = await s.Send(cab1.PreLoad(card));
        var b = await s.Send(cab2.PreLoad(card));
        Assert.NotEqual(a.PreLoadCard.SessionId, b.PreLoadCard.SessionId);
    }

    // ---------- tolerant session lookup ----------

    [Fact]
    public async Task Register_finds_the_session_with_spaces_and_upper_case()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(85);
        var pre = await s.Send(cab.PreLoad(card));
        var messy = "  " + pre.PreLoadCard.SessionId.ToUpperInvariant() + "\t";
        Assert.NotNull(s.Ctx.Cards.GetSession(messy));
        var reg = await s.Send(cab.Register(card, messy));
        Assert.Equal(Error.Success, reg.Error);
        // the answer carries the real session id, so the rest of the visit uses it
        Assert.Equal(pre.PreLoadCard.SessionId, reg.RegisterCard.SessionId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_session_id_finds_nothing(string? id)
    {
        Assert.Null(CardStore.NormalizeSessionId(id));
    }

    [Fact]
    public void A_session_id_is_trimmed_and_lower_cased_and_a_huge_one_is_dropped()
    {
        Assert.Equal("abcdef0123", CardStore.NormalizeSessionId(" ABCdef0123 "));
        Assert.Null(CardStore.NormalizeSessionId(new string('a', 65)));
    }

    // ---------- the cab's own pending session when the id doesn't match ----------

    [Fact]
    public async Task A_wrong_or_empty_session_id_still_finishes_with_the_cabs_own_pending_session_for_the_same_card()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(86);
        var pre = await s.Send(cab.PreLoad(card));
        var reg = await s.Send(cab.Register(card, ""));
        Assert.Equal(Error.Success, reg.Error);
        Assert.Equal(pre.PreLoadCard.SessionId, reg.RegisterCard.SessionId);
        Assert.NotEqual(0u, reg.RegisterCard.PilotId);
    }

    [Fact]
    public async Task A_wrong_session_id_with_a_different_card_is_still_refused()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        await s.Send(cab.PreLoad(FakeCard.Make(87)));
        Assert.Equal(Error.ErrRequest, (await s.Send(cab.Register(FakeCard.Make(88), "0123456789abcdef0123456789abcdef"))).Error);
        Assert.Equal(0, s.Ctx.Cards.CardCount());
    }

    [Fact]
    public async Task A_register_with_no_pending_session_anywhere_is_refused_and_creates_no_card()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var reg = await s.Send(cab.Register(FakeCard.Make(89), "0123456789abcdef0123456789abcdef"));
        Assert.Equal(Error.ErrRequest, reg.Error);
        Assert.Equal("unknown session", reg.ErrorMsg);   // the game-facing error is unchanged
        Assert.Equal(0, s.Ctx.Cards.CardCount());
    }

    [Fact]
    public async Task Registration_closed_still_answers_the_same_way_with_a_pending_session()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Cards.AllowRegistration = true;
        await using var s = await TestServer.Start(cfg);
        var cab = new FakeCab();
        var card = FakeCard.Make(90);
        var pre = await s.Send(cab.PreLoad(card));
        s.Ctx.Config.Config.Cards.AllowRegistration = false;
        Assert.Equal(Error.ErrServiceSuspend, (await s.Send(cab.Register(card, pre.PreLoadCard.SessionId))).Error);
    }

    // ---------- internal refusal reasons ----------

    static SessionInfo Pending(CardKeys k) => new("s", null, k.Key, "pcb#x", DateTimeOffset.UtcNow.AddMinutes(5));

    [Fact]
    public void Refusal_reasons_are_told_apart()
    {
        var a = CardKeys.Derive("11111111111111111111", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        var b = CardKeys.Derive("22222222222222222222", "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB");
        Assert.Equal(GameService.RegisterRefusal.None, GameService.ClassifyRegister("s", Pending(a), a));
        Assert.Equal(GameService.RegisterRefusal.EmptySessionId, GameService.ClassifyRegister("", null, a));
        Assert.Equal(GameService.RegisterRefusal.EmptySessionId, GameService.ClassifyRegister("   ", null, a));
        Assert.Equal(GameService.RegisterRefusal.EmptySessionId, GameService.ClassifyRegister(null, null, null));
        Assert.Equal(GameService.RegisterRefusal.NotFound, GameService.ClassifyRegister("abc", null, a));
        Assert.Equal(GameService.RegisterRefusal.KeyMismatch, GameService.ClassifyRegister("s", Pending(a), b));
        Assert.Equal(GameService.RegisterRefusal.NoCardValues, GameService.ClassifyRegister("s", new SessionInfo("s", 5, null, "pcb#x", DateTimeOffset.UtcNow.AddMinutes(5)), null));
    }

    [Fact]
    public async Task The_game_facing_error_is_the_same_for_every_refusal()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var pre = await s.Send(cab.PreLoad(FakeCard.Make(91)));
        var mismatch = await s.Send(cab.Register(FakeCard.Make(92), pre.PreLoadCard.SessionId));
        var missing = await s.Send(cab.Register(FakeCard.Make(91), "ffffffffffffffffffffffffffffffff"));   // finishes via the cab, so use another cab for a true miss
        var otherCab = await s.Send(new FakeCab("OTHER-CAB-SERIAL-0009").Register(FakeCard.Make(93), "ffffffffffffffffffffffffffffffff"));
        Assert.Equal(Error.ErrRequest, mismatch.Error);
        Assert.Equal("unknown session", mismatch.ErrorMsg);
        Assert.Equal(Error.ErrRequest, otherCab.Error);
        Assert.Equal("unknown session", otherCab.ErrorMsg);
        Assert.Equal(Error.Success, missing.Error);
    }
}
