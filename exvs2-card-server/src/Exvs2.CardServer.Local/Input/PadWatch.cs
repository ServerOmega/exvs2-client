namespace Exvs2.CardServer.Local.Input;

/// <summary>
/// [2026-12-03 hotplug] Notices a controller being plugged in or unplugged while the Controls page (or Setup's Controls
/// step) is open, without a Refresh. It asks the pad source for its cheap <see cref="IPadSource.Probe"/> at most once per
/// <see cref="Every"/> (Windows: XInput slots and the connected DirectInput / WinMM joysticks) and bumps
/// <see cref="Rev"/> when the answer changes. The page sees the new Rev on its live pad poll and reloads the pad list.
/// Only runs while a page asks, so nothing polls when no one is looking.
/// </summary>
public sealed class PadWatch
{
    private readonly IPadSource _src;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private string? _last;
    private DateTime _at = DateTime.MinValue;
    private long _rev;

    public PadWatch(IPadSource src, Func<DateTime>? now = null, TimeSpan? every = null)
    {
        _src = src;
        _now = now ?? (() => DateTime.UtcNow);
        Every = every ?? TimeSpan.FromSeconds(1);
    }

    public TimeSpan Every { get; }
    public IPadSource Source => _src;

    /// <summary>The pad list revision: starts at 0, +1 each time the set of plugged-in pads changes.</summary>
    public long Rev { get { lock (_gate) return _rev; } }

    /// <summary>
    /// Probes when the last probe is older than <see cref="Every"/>, then returns the revision. Never throws, and never makes a
    /// page wait on a slow driver: one probe runs at a time, the caller waits at most <see cref="Wait"/> for it, and anyone who
    /// arrives while a probe is still running gets the last revision straight away. [2026-12-05 controller freeze]
    /// </summary>
    public long Check()
    {
        Task run;
        lock (_gate)
        {
            var now = _now();
            if (_running is not null || (_last is not null && now - _at < Every)) return _rev;
            _at = now;
            var src = _src;
            // The task ends by taking _gate, which this block still holds, so _running is always set before it is cleared.
            run = _running = Task.Run(() =>
            {
                string? sig = null;
                try { sig = src.Available ? src.Probe() : ""; }
                catch (Exception) { }   // a driver hiccup is not a change
                lock (_gate) { _running = null; if (sig is not null) Apply(sig); }
            });
        }
        run.Wait(Wait);
        lock (_gate) return _rev;
    }

    /// <summary>How long one page request may wait for a probe that is still running (the probe itself is never cut short).</summary>
    public TimeSpan Wait { get; init; } = TimeSpan.FromMilliseconds(400);

    private Task? _running;

    private void Apply(string sig)
    {
        if (_last is null) { _last = sig; return; }
        if (!string.Equals(sig, _last, StringComparison.Ordinal)) { _last = sig; _rev++; }
    }
}
