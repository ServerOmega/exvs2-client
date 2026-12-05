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

    /// <summary>Probes when the last probe is older than <see cref="Every"/>, then returns the revision. Never throws.</summary>
    public long Check()
    {
        lock (_gate)
        {
            var now = _now();
            if (_last is not null && now - _at < Every) return _rev;
            _at = now;
            string sig;
            try { sig = _src.Available ? _src.Probe() : ""; }
            catch (Exception) { return _rev; }   // a driver hiccup is not a change
            if (_last is null) { _last = sig; return _rev; }
            if (!string.Equals(sig, _last, StringComparison.Ordinal)) { _last = sig; _rev++; }
            return _rev;
        }
    }
}
