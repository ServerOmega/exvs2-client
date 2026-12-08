using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-07] Saving a result retries like a card update when the card changed underneath it or the
/// database is busy, counts the result once, and after the last try the cab gets a plain server error (never an
/// HTTP 500). Synthetic cards only.</summary>
public class RecordResultRetryTests
{
    private static async Task<(TestServer S, CardRecord Card)> One(int n)
    {
        var s = await TestServer.Start();
        var (_, pilot) = await new FakeCab().Login(s, FakeCard.Make(n));
        return (s, s.Ctx.Cards.FindByPilot(pilot)!);
    }

    [Fact]
    public async Task A_lost_race_is_retried_and_counts_once()
    {
        var (s, card) = await One(501);
        await using var _s = s;
        int calls = 0;
        var outcome = s.Ctx.Cards.RecordResult(card.CardId, card.Uid, "vsc", new byte[] { 1, 2, 3 }, DateTimeOffset.UtcNow, null, true, "local", c =>
        {
            if (++calls == 1) throw new ConcurrencyException();
            c.Profile.TotalWin++;
            return true;
        });
        Assert.Equal(ResultOutcome.Applied, outcome);
        Assert.Equal(2, calls);
        Assert.Equal(1, s.Ctx.Cards.ResultCount(card.CardId));
        Assert.Equal(card.Profile.TotalWin + 1, s.Ctx.Cards.FindByPilot(card.PilotId)!.Profile.TotalWin);
    }

    [Fact]
    public async Task After_the_last_try_the_error_goes_to_the_caller_and_nothing_is_kept()
    {
        var (s, card) = await One(502);
        await using var _s = s;
        int calls = 0;
        Assert.Throws<ConcurrencyException>(() => s.Ctx.Cards.RecordResult(card.CardId, card.Uid, "vsc", new byte[] { 4 }, DateTimeOffset.UtcNow, null, true, "local",
            _ => { calls++; throw new ConcurrencyException(); }));
        Assert.Equal(4, calls);
        Assert.Equal(0, s.Ctx.Cards.ResultCount(card.CardId));
    }

    [Fact]
    public void Busy_and_locked_are_retryable_other_errors_are_not()
    {
        Assert.True(CardStore.IsRetryable(new ConcurrencyException()));
        Assert.True(CardStore.IsRetryable(new SqliteException("busy", 5)));
        Assert.True(CardStore.IsRetryable(new SqliteException("locked", 6)));
        Assert.False(CardStore.IsRetryable(new SqliteException("constraint", 19)));
        Assert.False(CardStore.IsRetryable(new InvalidOperationException()));
    }

    [Fact]
    public async Task A_result_sent_while_the_database_is_briefly_locked_still_saves_once()
    {
        var (s, card) = await One(503);
        await using var _s = s;
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(503));
        // another writer holds the database a little longer than one busy wait
        var locker = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = s.Ctx.Db.Path, Pooling = false }.ToString());
        locker.Open();
        using (var b = locker.CreateCommand()) { b.CommandText = "BEGIN EXCLUSIVE"; b.ExecuteNonQuery(); }
        var release = Task.Run(async () => { await Task.Delay(5600); using var e = locker.CreateCommand(); e.CommandText = "COMMIT"; e.ExecuteNonQuery(); locker.Dispose(); });
        var resp = await s.Send(cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        await release;
        Assert.Equal(Error.Success, resp.Error);
        Assert.Equal(1, s.Ctx.Cards.ResultCount(card.CardId));
    }
}
