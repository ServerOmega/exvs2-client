namespace Exvs2LmStandin.Relay;

/// <summary>
/// [2026-12-09] Plain log lines for the two ways the link to a cab can stall without any error: the LM's own link-frame
/// timer running late (Windows slows a program that sits behind a fullscreen game), and a cab that stops sending for a
/// while (its game is paused, minimized, alt-tabbed or switching display mode) and then comes back. Pure and cheap: no
/// addresses, no state beyond a few numbers. Nothing here changes what is sent to a cab.
/// </summary>
public sealed class StallNotes
{
    /// <summary>A cab that has sent nothing for this long is noted once per silence.</summary>
    public const long QuietNoteMs = 10_000;
    /// <summary>A cab that sends again within this long after a noted silence is noted as back.</summary>
    public const long BackWithinMs = 2_000;
    /// <summary>The timer is late when two link frames are further apart than this.</summary>
    public const long LateMs = 250;
    /// <summary>At most one late-timer line per this long (the count in the line says how many were seen).</summary>
    public const long RepeatMs = 30_000;

    private readonly double _tickMs;
    private long _last = -1, _lastSaid = long.MinValue / 2;
    private int _lateSince;
    private long _worstSince;

    public StallNotes(double tickMs) => _tickMs = tickMs;

    /// <summary>Call on every link-frame tick. Returns a line when the timer ran late (rate limited), else null.</summary>
    public string? OnTick(long nowMs)
    {
        var prev = _last;
        _last = nowMs;
        if (prev < 0) return null;
        var gap = nowMs - prev;
        if (gap <= LateMs) return null;
        _lateSince++;
        _worstSince = Math.Max(_worstSince, gap);
        if (nowMs - _lastSaid < RepeatMs) return null;
        var line = $"The LM's link-frame timer ran late: {gap} ms between frames (normally {_tickMs:0} ms), {_lateSince} time(s) since the last note, worst {_worstSince} ms. " +
                   "Cabs may see a slow link. Windows can slow a program that sits behind a fullscreen game, or this PC is very busy.";
        _lastSaid = nowMs;
        _lateSince = 0;
        _worstSince = 0;
        return line;
    }

    /// <summary>
    /// Call per cab on every tick with how long the cab has been quiet. <paramref name="said"/> is whether the note for the current
    /// silence was already logged; it comes back as the new value. <paramref name="silenceMs"/> is how long the noted silence lasted
    /// (the cab's packet that ended it minus the packet before it). Returns the text to log, or null for nothing to say.
    /// </summary>
    public static string? QuietNote(long quietMs, bool alreadySaid, long silenceMs, out bool said)
    {
        said = alreadySaid;
        if (!alreadySaid && quietMs >= QuietNoteMs)
        {
            said = true;
            return $"no packets for {quietMs / 1000} s (its game may be paused, minimized, alt-tabbed or busy); still waiting for it";
        }
        if (alreadySaid && quietMs < BackWithinMs)
        {
            said = false;
            return $"sending again after about {Math.Max(0, silenceMs) / 1000} s of silence";
        }
        return null;
    }
}
