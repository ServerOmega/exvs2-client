using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-10] A card in use keeps its session: every request that carries the session renews it, so the 30 minutes run from
/// the last use, not from the card read (the game got ErrTokenExpire in the middle of an evening of matches).
/// </summary>
public class CardSessionSlidingTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);

    [Fact]
    public async Task Renewing_moves_the_expiry_to_thirty_minutes_after_the_use()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        var clock = new Clock();
        var store = new CardStore(ctx.Db, clock);
        var (rec, _) = store.Create(CardKeys.Derive("99990000000000000101", "FAKECHIP0000000101DEADBEEFCAFE0000"), ctx.Config.Config);
        var sid = store.OpenSession(rec.CardId, null, "pcb-a", Ttl);

        clock.Now += TimeSpan.FromMinutes(25);
        Assert.True(store.RenewSession(sid, Ttl));
        clock.Now += TimeSpan.FromMinutes(25);                 // 50 minutes after login: used to be expired at 30
        Assert.NotNull(store.GetSession(sid));
        Assert.True(store.RenewSession(sid, Ttl));
        clock.Now += TimeSpan.FromMinutes(29);
        Assert.NotNull(store.GetSession(sid));
        clock.Now += TimeSpan.FromMinutes(2);                  // idle for 31 minutes: gone, as before
        Assert.Null(store.GetSession(sid));
    }

    [Fact]
    public async Task Renewing_never_revives_an_expired_session_or_shortens_one_or_extends_a_pending_one()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        var clock = new Clock();
        var store = new CardStore(ctx.Db, clock);
        var (rec, _) = store.Create(CardKeys.Derive("99990000000000000102", "FAKECHIP0000000102DEADBEEFCAFE0000"), ctx.Config.Config);

        var bound = store.OpenSession(rec.CardId, null, "pcb-a", Ttl);
        var before = store.GetSession(bound)!.ExpiresAt;
        Assert.True(store.RenewSession(bound, TimeSpan.FromMinutes(1)));   // a shorter ttl never pulls the expiry in
        Assert.Equal(before, store.GetSession(bound)!.ExpiresAt);

        var pending = store.OpenSession(null, new byte[32], "pcb-b", Ttl);   // waiting for RegisterCard: not a use of a card
        Assert.False(store.RenewSession(pending, Ttl));
        Assert.Equal(clock.Now + Ttl, store.GetSession(pending)!.ExpiresAt);

        clock.Now += TimeSpan.FromMinutes(31);
        Assert.False(store.RenewSession(bound, Ttl));
        Assert.Null(store.GetSession(bound));
        Assert.False(store.RenewSession("no-such-session", Ttl));
        Assert.False(store.RenewSession(null, Ttl));
        Assert.False(store.RenewSession(new string('a', 65), Ttl));
    }

    [Fact]
    public async Task A_result_save_renews_the_session_and_a_wrong_or_ended_session_still_gets_ErrTokenExpire()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(103));

        // pretend the card was read 29 minutes ago: 1 minute of the session is left
        using (var c = s.Ctx.Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "UPDATE card_sessions SET expires_at=$e WHERE session_id=$s";
            cmd.Parameters.AddWithValue("$e", DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$s", session);
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        Assert.True(s.Ctx.Cards.GetSession(session)!.ExpiresAt < DateTimeOffset.UtcNow.AddMinutes(2));

        var pr = cab.R(MethodType.MthdSavePracticeResult);
        pr.SavePracticeResult = ProtoRequired.Fill(new Request.Types.SavePracticeResult { SessionId = session, PilotId = pilot });
        Assert.Equal(Error.Success, (await s.Send(pr)).Error);
        Assert.True(s.Ctx.Cards.GetSession(session)!.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(25));

        // the owner check is unchanged: another session id, or an ended session, is still refused
        var other = cab.R(MethodType.MthdSavePracticeResult);
        other.SavePracticeResult = ProtoRequired.Fill(new Request.Types.SavePracticeResult { SessionId = "0123456789abcdef0123456789abcdef", PilotId = pilot });
        Assert.Equal(Error.ErrTokenExpire, (await s.Send(other)).Error);
        s.Ctx.Cards.EndSessionsByPcb(Redact.Serial(cab.Serial));
        Assert.Equal(Error.ErrTokenExpire, (await s.Send(pr)).Error);
    }
}
