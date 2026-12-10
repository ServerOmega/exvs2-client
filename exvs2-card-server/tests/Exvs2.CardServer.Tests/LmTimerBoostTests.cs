using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Tests;

public class LmTimerBoostTests
{
    private static (LmTimerBoost B, Func<(int Begin, int End)> Counts) Make(bool beginOk = true, string? off = "turned off for this program", bool beginThrows = false)
    {
        int begin = 0, end = 0;
        var b = new LmTimerBoost(() => { begin++; if (beginThrows) throw new InvalidOperationException(); return beginOk; }, () => end++, () => off);
        return (b, () => (begin, end));
    }

    [Fact]
    public void First_lm_takes_the_boost_and_the_last_one_gives_it_back()
    {
        var (b, c) = Make();
        var a = b.Acquire();
        var a2 = b.Acquire();
        Assert.Equal((1, 0), c());
        Assert.Equal(2, b.Users);
        a.Dispose();
        Assert.Equal((1, 0), c());
        a2.Dispose();
        Assert.Equal((1, 1), c());
        Assert.Equal(0, b.Users);
    }

    [Fact]
    public void Disposing_twice_gives_back_once()
    {
        var (b, c) = Make();
        var a = b.Acquire();
        var other = b.Acquire();
        a.Dispose(); a.Dispose();
        Assert.Equal(1, b.Users);
        other.Dispose();
        Assert.Equal((1, 1), c());
    }

    [Fact]
    public void One_plain_line_is_written_the_first_time_only()
    {
        var (b, _) = Make();
        var lines = new List<string>();
        using var a = b.Acquire(lines.Add);
        using var a2 = b.Acquire(lines.Add);
        var line = Assert.Single(lines);
        Assert.Contains("turned off for this program", line);
        Assert.Contains("1 ms timer step on", line);
    }

    [Fact]
    public void A_failing_request_is_ignored_and_reported_plainly()
    {
        var (b, c) = Make(beginOk: false, off: null, beginThrows: true);
        var lines = new List<string>();
        using (b.Acquire(lines.Add)) { }
        Assert.Contains("not changed", Assert.Single(lines));
        Assert.Contains("not available", lines[0]);
        Assert.Equal((1, 1), c());
    }

    [Fact]
    public void Shared_boost_never_throws_on_any_platform()
    {
        using var a = LmTimerBoost.Shared.Acquire();
        Assert.True(LmTimerBoost.Shared.Users >= 1);
    }
}
