using Exvs2LmStandin.Relay;
using Xunit;

namespace Exvs2LmStandin.Tests;

public class StallNotesTests
{
    [Fact]
    public void Steady_ticks_say_nothing()
    {
        var n = new StallNotes(16.7);
        for (long t = 0; t < 5000; t += 17) Assert.Null(n.OnTick(t));
    }

    [Fact]
    public void A_late_timer_is_noted_once_per_half_minute_with_a_count()
    {
        var n = new StallNotes(16.7);
        Assert.Null(n.OnTick(0));
        var first = n.OnTick(900);                 // 900 ms gap
        Assert.NotNull(first);
        Assert.Contains("900 ms", first);
        Assert.Contains("1 time(s)", first);
        Assert.Null(n.OnTick(2000));               // late again, but inside the rate limit: counted, not logged
        Assert.Null(n.OnTick(3200));
        var second = n.OnTick(3200 + 30_000 + 1000);
        Assert.NotNull(second);
        Assert.Contains("3 time(s)", second);
    }

    [Fact]
    public void A_gap_up_to_the_limit_is_not_late()
    {
        var n = new StallNotes(16.7);
        n.OnTick(0);
        Assert.Null(n.OnTick(StallNotes.LateMs));
        Assert.NotNull(n.OnTick(StallNotes.LateMs * 2 + 1));
    }

    [Fact]
    public void A_quiet_cab_is_noted_once_and_again_when_it_is_back()
    {
        var said = false;
        Assert.Null(StallNotes.QuietNote(5_000, said, 0, out said));
        Assert.False(said);
        var note = StallNotes.QuietNote(10_500, said, 0, out said);
        Assert.NotNull(note);
        Assert.Contains("10 s", note);
        Assert.True(said);
        Assert.Null(StallNotes.QuietNote(60_000, said, 0, out said));   // still quiet: not repeated
        Assert.True(said);
        Assert.Null(StallNotes.QuietNote(3_000, said, 0, out said));    // a packet came, but not recently enough to call it back yet
        var back = StallNotes.QuietNote(500, said, 95_000, out said);
        Assert.NotNull(back);
        Assert.Contains("95 s", back);
        Assert.False(said);
        Assert.Null(StallNotes.QuietNote(500, said, 0, out said));
    }
}
