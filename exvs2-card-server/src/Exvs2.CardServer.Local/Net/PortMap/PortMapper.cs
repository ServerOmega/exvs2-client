using System.Globalization;
using System.Net;

namespace Exvs2.CardServer.Local.Net.PortMap;

/// <summary>
/// [2026-12-05] Asks the router to open each running cab's game UDP port (external = internal where the router allows),
/// renews the mapping, and removes it when the cab stops or the Client quits. Backends, best first: UPnP IGD, PCP, NAT-PMP.
/// Needs no administrator rights and changes nothing on this PC: it only talks to the router on the LAN.
/// <para>Call <see cref="SyncAsync"/> every few seconds with the cabs that are running now; it adds, renews and removes
/// as needed and does nothing when nothing changed. Failures retry with a growing pause (30 s up to 5 min).</para>
/// </summary>
public sealed class PortMapper : IAsyncDisposable
{
    /// <summary>Router mapping description: "EXVS2 Client cab 3". Also how a stale mapping of ours is recognized.</summary>
    public const string DescriptionPrefix = "EXVS2 Client cab";
    public const int LeaseSeconds = 3600;

    public const string LineOff = "Automatic router port opening is off.";
    public const string LineNoCabs = "Router ports open automatically when a cab starts.";
    public const string LineWorking = "Opening router ports...";
    public const string LineMapped = "Router ports opened automatically.";
    public const string LineFailed = "Your router did not allow automatic port opening (UPnP, PCP and NAT-PMP all failed); online matches may fail to connect.";
    public const string LinePartial = "Your router opened ports for some cabs but not all; online matches on the others may fail to connect.";
    public const string LineShared = "Your internet provider shares one public address between customers, so online matches may fail to connect.";

    public static string DescriptionFor(int seat) => DescriptionPrefix + " " + seat.ToString(CultureInfo.InvariantCulture);

    private sealed class Entry
    {
        public required PortWish Wish;
        public IPAddress? Lan;
        public IPortMapBackend? Backend;
        public int External;
        public bool Mapped;
        public DateTimeOffset LeaseEnds, NextRenew, RetryAt;
        public int Failures;
        public bool Shared;
        public bool Tried;
        public string? Why;
        public string Key => $"{Wish.Seat}:{Wish.Port}:{Lan}";
    }

    private readonly IPortMapDiscovery _discovery;
    private readonly Action<string>? _info, _warn;
    private readonly Func<DateTimeOffset> _now;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<Entry> _entries = new();
    private readonly List<Entry> _staleLeases = new();
    private IReadOnlyList<IPortMapBackend>? _backends;
    private IPortMapBackend? _active;
    private bool _cleaned, _enabled;
    private int _networkChanged;
    private PortMapStatus _status = PortMapStatus.Off;

    public PortMapper(IPortMapDiscovery discovery, Action<string>? info = null, Action<string>? warn = null, Func<DateTimeOffset>? now = null)
    {
        _discovery = discovery; _info = info; _warn = warn; _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public PortMapStatus Status => Volatile.Read(ref _status);
    /// <summary>Raised when <see cref="Status"/> changes.</summary>
    public event Action<PortMapStatus>? Changed;

    /// <summary>Rediscover the router on the next pass. Recorded leases are kept so they can be removed when this
    /// Client stops or the same router is reachable again. Deletes are not sent through a new network.</summary>
    public void NoteNetworkChanged() => Interlocked.Exchange(ref _networkChanged, 1);

    /// <summary>Makes the mappings match <paramref name="wishes"/>. <paramref name="enabled"/> false removes everything.</summary>
    public async Task<PortMapStatus> SyncAsync(IReadOnlyList<PortWish> wishes, bool enabled, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (Interlocked.Exchange(ref _networkChanged, 0) != 0)
            {
                // Keep the leases: a brief drop must not forget a permanent mapping. Do not unmap yet, because
                // the old router address may now name a different router on the new network.
                foreach (var e in _entries)
                    if (HoldsLease(e)) _staleLeases.Add(e);
                _entries.Clear();
                _backends = null;
                _active = null;
                _cleaned = false;
            }
            _enabled = enabled;
            var want = enabled ? wishes : Array.Empty<PortWish>();
            var resolved = want.Select(w => (Wish: w, Lan: _discovery.LanAddressFor(w.LanIp))).ToList();
            await ReclaimStaleLeasesAsync(ct);
            // 1. remove what is no longer wanted (cab stopped, seat changed, setting off)
            foreach (var e in _entries.ToList())
            {
                if (resolved.Any(r => r.Wish.Seat == e.Wish.Seat && r.Wish.Port == e.Wish.Port && Equals(r.Lan, e.Lan))) continue;
                await RemoveAsync(e, ct);
                _entries.Remove(e);
            }
            // 2. add the new ones
            foreach (var (w, lan) in resolved)
                if (!_entries.Any(e => e.Wish.Seat == w.Seat && e.Wish.Port == w.Port && Equals(e.Lan, lan)))
                    _entries.Add(new Entry { Wish = w, Lan = lan });
            // 3. open, renew or retry what is due
            var now = _now();
            foreach (var e in _entries)
            {
                if (ct.IsCancellationRequested) break;
                if (e.Mapped && now < e.NextRenew) continue;
                if (!e.Mapped && e.Tried && now < e.RetryAt) continue;
                await TryMapAsync(e, ct);
            }
            // a mapping whose lease ran out and could not be renewed is no longer open
            now = _now();
            foreach (var e in _entries) if (e.Mapped && e.LeaseEnds != DateTimeOffset.MaxValue && now >= e.LeaseEnds) e.Mapped = false;
            return Publish();
        }
        finally { _gate.Release(); }
    }

    /// <summary>Removes every mapping this PC made and goes back to idle. Quick: each router call is short.</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var e in _entries.ToList()) { await RemoveAsync(e, ct); _entries.Remove(e); }
            foreach (var e in _staleLeases.ToList()) { await RemoveAsync(e, ct); _staleLeases.Remove(e); }
            _enabled = false;
            Publish();
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { await StopAsync(cts.Token); } catch (OperationCanceledException) { }
    }

    bool HoldsLease(Entry e) => e.Backend is not null && e.Lan is not null && e.External != 0 && (e.Mapped || e.LeaseEnds > _now());

    /// <summary>When a stale lease's LAN address is on this PC again, the same router is reachable: remove the old mapping.</summary>
    private async Task ReclaimStaleLeasesAsync(CancellationToken ct)
    {
        if (_staleLeases.Count == 0) return;
        IReadOnlyCollection<IPAddress> own;
        try { own = _discovery.OwnAddresses(); }
        catch (Exception) { return; }
        foreach (var e in _staleLeases.ToList())
        {
            if (e.Lan is null || !own.Contains(e.Lan)) continue;
            await RemoveAsync(e, ct);
            _staleLeases.Remove(e);
        }
    }

    private async Task RemoveAsync(Entry e, CancellationToken ct)
    {
        if (e.Backend is null || e.Lan is null || e.External == 0) return;
        if (e.Mapped || e.LeaseEnds > _now())
        {
            try { await e.Backend.UnmapAsync(e.Lan, e.Wish.Port, e.External, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            _info?.Invoke($"Closed the router port (UDP {e.External}) for cab {e.Wish.Seat}.");
        }
    }

    private async Task EnsureBackendsAsync(IPAddress? lan, CancellationToken ct)
    {
        if (_backends is not null) return;
        try { _backends = await _discovery.DiscoverAsync(lan, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _backends = Array.Empty<IPortMapBackend>(); }
        _active = null;
    }

    private async Task TryMapAsync(Entry e, CancellationToken ct)
    {
        e.Tried = true;
        if (e.Lan is null) { Fail(e, "this PC has no LAN address"); return; }
        await EnsureBackendsAsync(e.Lan, ct);
        var backends = _backends ?? Array.Empty<IPortMapBackend>();
        if (backends.Count == 0) { Fail(e, "no router answered (UPnP, PCP and NAT-PMP found nothing)"); _backends = null; return; }
        var order = new List<IPortMapBackend>();
        if (e.Backend is not null && backends.Contains(e.Backend)) order.Add(e.Backend);
        if (_active is not null && !order.Contains(_active)) order.Add(_active);
        order.AddRange(backends.Where(b => !order.Contains(b)));
        var req = new MapRequest(e.Lan, e.Wish.Port, e.External != 0 ? e.External : e.Wish.Port, LeaseSeconds, DescriptionFor(e.Wish.Seat));
        // [2026-12-09] every method's answer goes in the message, so a failure says UPnP, PCP and NAT-PMP were all tried
        var whys = new List<string>();
        foreach (var b in order)
        {
            MapOutcome o;
            try { o = await b.MapAsync(req, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { o = MapOutcome.Fail(ex.GetType().Name); }
            if (!o.Ok) { whys.Add(b.Name + ": " + (o.Why ?? "refused")); continue; }
            var first = !e.Mapped;
            var changedExt = e.External != 0 && e.External != o.ExternalPort;
            e.Backend = b; _active = b; e.External = o.ExternalPort; e.Mapped = true; e.Failures = 0; e.Why = null;
            var lease = o.LeaseSeconds;
            if (lease <= 0) { e.LeaseEnds = DateTimeOffset.MaxValue; e.NextRenew = DateTimeOffset.MaxValue; }   // permanent: removed on stop
            else
            {
                e.LeaseEnds = _now().AddSeconds(lease);
                e.NextRenew = _now().AddSeconds(Math.Max(30, Math.Min(lease / 3, lease - 60)));
            }
            e.Shared = o.ExternalIp is { } ip && PortMapNet.IsNotPublic(ip);
            if (first || changedExt)
            {
                _info?.Invoke(o.ExternalPort == e.Wish.Port
                    ? $"Opened router port UDP {o.ExternalPort} for cab {e.Wish.Seat} ({b.Name})."
                    : $"Opened router port UDP {e.Wish.Port} for cab {e.Wish.Seat} as {o.ExternalPort} ({b.Name}).");
                if (e.Shared) _warn?.Invoke("The router's public address is shared or private, so players outside your network may not reach this cab.");
            }
            if (!_cleaned)
            {
                _cleaned = true;
                var wished = _entries.Select(x => x.Wish.Port).ToHashSet();
                var stale = Enumerable.Range(PortWish.FirstSeat, PortWish.LastSeat).Select(PortWish.PortOfSeat).Where(p => !wished.Contains(p)).ToList();
                try
                {
                    var n = await b.CleanStaleAsync(stale, _discovery.OwnAddresses(), ct);
                    if (n > 0) _info?.Invoke($"Removed {n} old router port mapping(s) left by an earlier run.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
            }
            return;
        }
        // all backends said no: keep the old mapping alive until its lease ends, retry later, and look for the router again
        if (e.Mapped && e.LeaseEnds > _now()) { e.RetryAt = _now().AddSeconds(30); e.NextRenew = e.RetryAt; return; }
        Fail(e, FailedWhy(whys));
        _backends = null;
    }

    /// <summary>"UPnP: ..., PCP: ... and NAT-PMP: ..." in the order they were tried; methods the router didn't offer are
    /// named too, so the message always says all three were tried.</summary>
    internal static string FailedWhy(IReadOnlyList<string> whys)
    {
        var all = whys.ToList();
        foreach (var m in new[] { "UPnP", "PCP", "NAT-PMP" })
            if (!all.Any(w => w.StartsWith(m + ":", StringComparison.Ordinal))) all.Add(m + ": not offered by the router");
        return all.Count == 1 ? all[0] : string.Join(", ", all.Take(all.Count - 1)) + " and " + all[^1];
    }

    private void Fail(Entry e, string why)
    {
        var firstFail = e.Failures == 0;
        e.Mapped = false; e.Failures++; e.Why = why;
        var pause = Math.Min(300, 30 * (1 << Math.Min(e.Failures - 1, 4)));
        e.RetryAt = _now().AddSeconds(pause);
        if (firstFail) _warn?.Invoke($"Couldn't open the router port UDP {e.Wish.Port} for cab {e.Wish.Seat}: {why}. Online matches may fail to connect.");
    }

    private PortMapStatus Publish()
    {
        var ports = _entries.Select(e => new MappedPort(e.Wish.Seat, e.Wish.Port, e.Mapped ? e.External : 0, e.Mapped, e.Mapped ? e.Backend?.Name : null))
            .OrderBy(p => p.Seat).ToList();
        PortMapState st;
        string line;
        var via = _entries.FirstOrDefault(e => e.Mapped)?.Backend?.Name;
        if (!_enabled) { st = PortMapState.Off; line = LineOff; }
        else if (_entries.Count == 0) { st = PortMapState.NoCabs; line = LineNoCabs; }
        else if (_entries.Any(e => !e.Tried)) { st = PortMapState.Working; line = LineWorking; }
        else
        {
            var ok = _entries.Count(e => e.Mapped);
            if (ok == 0) { st = PortMapState.Failed; line = LineFailed; }
            else if (ok < _entries.Count) { st = PortMapState.Partial; line = LinePartial; }
            else if (_entries.Any(e => e.Mapped && e.Shared)) { st = PortMapState.Shared; line = LineShared; }
            else { st = PortMapState.Mapped; line = LineMapped; }
        }
        var s = new PortMapStatus(st, line, ports, via);
        var old = Interlocked.Exchange(ref _status, s);
        if (old.State != s.State || old.Ports.Count != s.Ports.Count || !old.Ports.SequenceEqual(s.Ports))
            try { Changed?.Invoke(s); } catch (Exception) { }
        return s;
    }
}
