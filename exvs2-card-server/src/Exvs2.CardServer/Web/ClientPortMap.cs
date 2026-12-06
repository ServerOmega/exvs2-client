using System.Net;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Net.PortMap;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>A cab process that is running now: its game folder id, seat (TERMINAL No. 1-16, null = not known yet) and the
/// LAN address its config.ini gives it (null = automatic).</summary>
public sealed record RunningCab(string FolderId, int Pid, int? Seat, string? PcbIp);

/// <summary>
/// [2026-12-05] Opens the router port for every running cab, automatically (Settings › This PC › "Open router ports for my
/// cabs automatically", on by default). Each cab's game UDP port is 48000 + its seat, so seat 1 is UDP 48001; see
/// docs/ROUTER-PORTS.md. A few seconds after a cab starts its port is mapped (UPnP, then PCP, then NAT-PMP); when the cab
/// stops, the setting goes off or the Client quits, the mapping is removed. No administrator rights, no firewall or system change,
/// no extra addresses. The result (state words and port numbers only) goes to the matchmaker with the presence report.
/// </summary>
public sealed class ClientPortMap : IAsyncDisposable
{
    private readonly ClientRuntime _rt;
    private readonly PortMapper _mapper;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _poke = new(0, 1);
    private readonly Dictionary<int, (string FolderId, int? Seat, string? Ip)> _seen = new();
    private Task? _loop;

    /// <summary>How often the running cabs are looked at.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>Tests replace this; production lists the running cab processes in the Client's game folders.</summary>
    public Func<IReadOnlyList<RunningCab>> RunningCabs { get; set; }

    public ClientPortMap(ClientRuntime rt, IPortMapDiscovery? discovery = null)
    {
        _rt = rt;
        _mapper = new PortMapper(discovery ?? new PortMapDiscovery(),
            info: m => _rt.Log.Info("network", m), warn: m => _rt.Log.Warn("network", m));
        RunningCabs = ScanProcesses;
    }

    public PortMapper Mapper => _mapper;
    public PortMapStatus Status => _mapper.Status;

    public void Start() => _loop ??= Task.Run(LoopAsync);

    /// <summary>Look again now (the setting changed).</summary>
    public void Poke() { try { _poke.Release(); } catch (SemaphoreFullException) { } }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await TickAsync(_cts.Token); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _rt.Log.Warn("network", "Router port check failed: " + ex.Message); }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            wait.CancelAfter(Interval);
            try { await _poke.WaitAsync(wait.Token); }
            catch (OperationCanceledException) when (!_cts.IsCancellationRequested) { /* the interval passed */ }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One pass (public for tests): the cabs that run now become the mappings that should exist.</summary>
    public async Task<PortMapStatus> TickAsync(CancellationToken ct = default)
    {
        var on = _rt.Settings.RouterPortMap;
        var wishes = new List<PortWish>();
        if (on)
        {
            foreach (var c in RunningCabs())
            {
                if (c.Seat is not int seat || !PortWish.ValidSeat(seat)) continue;   // seat unknown: the port isn't known, so nothing is guessed
                IPAddress? ip = null;
                if (c.PcbIp is { Length: > 0 } s && IPAddress.TryParse(s, out var parsed)) ip = parsed;
                var w = PortWish.ForSeat(seat, ip);
                if (!wishes.Any(x => x.Port == w.Port)) wishes.Add(w);
            }
        }
        return await _mapper.SyncAsync(wishes, on, ct);
    }

    private IReadOnlyList<RunningCab> ScanProcesses()
    {
        var folders = _rt.Games.List();
        // [2026-12-06 perf] No game folders: no cab can be one of ours, so the process list isn't read.
        if (folders.Count == 0) { _seen.Clear(); return Array.Empty<RunningCab>(); }
        var byExe = new Dictionary<string, GameFolderEntry>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var g in folders) byExe[CabRunningCheck.Norm(Path.Combine(g.Path, CabRunningCheck.CabExe))] = g;
        var list = new List<RunningCab>();
        var live = new HashSet<int>();
        foreach (var p in CabRunningCheck.RunningExes(CabRunningCheck.IsCabExe))
        {
            if (p.Path is null || !byExe.TryGetValue(CabRunningCheck.Norm(p.Path), out var g)) continue;
            live.Add(p.Pid);
            if (!_seen.TryGetValue(p.Pid, out var info) || info.Seat is null)
            {
                int? seat = null; string? ip = null;
                try { var st = _rt.Games.State(g.Id); seat = st.Terminal; ip = st.PcbIp; }
                catch (GameFolderException) { }
                _seen[p.Pid] = info = (g.Id, seat, ip);
            }
            list.Add(new RunningCab(info.FolderId, p.Pid, info.Seat, info.Ip));
        }
        foreach (var pid in _seen.Keys.Where(k => !live.Contains(k)).ToList()) _seen.Remove(pid);
        return list;
    }

    /// <summary>The words and port numbers the Client sends with its presence report. No addresses.</summary>
    public PortMapReport? Report()
    {
        var s = _mapper.Status;
        if (s.State is PortMapState.Off or PortMapState.NoCabs) return null;
        return new PortMapReport(s.State.ToString().ToLowerInvariant(), s.Via, s.Ports.Select(p => new PortMapReportPort(p.InternalPort, p.ExternalPort, p.Mapped)).ToList());
    }

    /// <summary>Shown on Settings › This PC.</summary>
    public object View()
    {
        var st = Status;
        var on = _rt.Settings.RouterPortMap;
        // the setting is the truth for on/off; before the first pass (or just after a change) the mapper may not have caught up
        var (state, line) = !on ? (PortMapState.Off, PortMapper.LineOff)
            : st.State == PortMapState.Off ? (PortMapState.NoCabs, PortMapper.LineNoCabs) : (st.State, st.Line);
        return new
        {
            on,
            state = state.ToString().ToLowerInvariant(),
            line,
            via = st.Via,
            ports = st.Ports.Select(p => new { seat = p.Seat, port = p.InternalPort, externalPort = p.ExternalPort, mapped = p.Mapped }),
        };
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
        await _mapper.DisposeAsync();   // removes the mappings
        _cts.Dispose();
    }
}
