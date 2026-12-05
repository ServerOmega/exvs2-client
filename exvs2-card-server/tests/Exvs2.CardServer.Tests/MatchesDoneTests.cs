using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

// [2026-11-20 status] the Client counts online results per card and sends the count with presence, so the matchmaker's
// /status stops counting the cab as "in a match" as soon as the result is saved
public class MatchesDoneTests
{
    [Fact]
    public void Counts_per_card_and_marks_the_card_seen()
    {
        var now = DateTimeOffset.UnixEpoch;
        var lp = new LocalPlayers(() => now);
        Assert.Equal(0, lp.MatchesDone(5));
        lp.MatchDone(5); lp.MatchDone(5); lp.MatchDone(6);
        Assert.Equal(2, lp.MatchesDone(5));
        Assert.Equal(1, lp.MatchesDone(6));
        Assert.Contains(5L, lp.Active());
    }
}
