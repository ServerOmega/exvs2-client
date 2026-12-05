using Exvs2.CardServer.Local.Arrange;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-04] When a cab or official LM window goes away but that folder's exact process is still running, end that
/// process tree. Only processes tied to a configured cab or LM folder (exact exe path), never a match by name across
/// the system. A process is left alone until a real game window has been seen, so a cab that is still starting is not
/// killed. Read-only towards other processes until it decides to end one it already tracks.
/// </summary>
public sealed class CabWindowQuit : IAsyncDisposable
{
    public static TimeSpan DefaultLinger { get; } = TimeSpan.FromSeconds(2);
    private readonly Func<IReadOnlyList<GameFolderEntry>> _folders;
    private readonly ICabProcessControl _procs;
    private readonly Func<int, IReadOnlyList<CabWindow>> _windowsOf;
    private readonly Func<GameFolderEntry, int, CabKillTarget> _target;
    private readonly LogFeed _log;
    private readonly Func<GameFolderEntry, string>? _display;
    private readonly Func<string, bool>? _alreadyStopping;
    private readonly Func<DateTime> _utcNow;
    private readonly Dictionary<int, Seen> _seen = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan Linger { get; init; } = DefaultLinger;

    private sealed record Seen(string Label, bool HadWindow, DateTime? GoneUtc);

    public CabWindowQuit(
        Func<IReadOnlyList<GameFolderEntry>> folders,
        ICabProcessControl procs,
        Func<int, IReadOnlyList<CabWindow>> windowsOf,
        Func<GameFolderEntry, int, CabKillTarget> target,
        LogFeed log,
        Func<GameFolderEntry, string>? display = null,
        Func<string, bool>? alreadyStopping = null,
        Func<DateTime>? utcNow = null)
    {
        _folders = folders; _procs = procs; _windowsOf = windowsOf; _target = target; _log = log;
        _display = display; _alreadyStopping = alreadyStopping; _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { Tick(); } catch (Exception) { /* never break the Client */ }
            try { await Task.Delay(Interval, _cts.Token); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One pass. Public for tests.</summary>
    public IReadOnlyList<int> Tick()
    {
        var folders = _folders();
        var now = _utcNow();
        var live = new HashSet<int>();
        var ended = new List<int>();
        foreach (var g in folders)
        {
            foreach (var lm in new[] { false, true })
            {
                var exe = Path.Combine(g.Path, lm ? CabWatch.LmExe : ExactExeRunningCheck.CabExe);
                IReadOnlyList<int> pids;
                try { pids = _procs.Find(exe); } catch (Exception) { continue; }
                foreach (var pid in pids)
                {
                    if (pid <= 0 || _procs.HasExited(pid)) continue;
                    live.Add(pid);
                    if (Busy(g.Name)) continue;
                    var win = CabWindowMatch.MainWindow(pid, SafeWindows(pid));
                    if (!_seen.TryGetValue(pid, out var st))
                    {
                        var label = CabWatch.Label(folders, g, lm, Shown(g));
                        _seen[pid] = new Seen(label, win is not null, null);
                        continue;
                    }
                    if (win is not null) { _seen[pid] = st with { HadWindow = true, GoneUtc = null }; continue; }
                    if (!st.HadWindow) continue;
                    var gone = st.GoneUtc ?? now;
                    if (st.GoneUtc is null) { _seen[pid] = st with { GoneUtc = now }; continue; }
                    if (now - gone < Linger) continue;
                    if (Busy(g.Name)) continue;
                    ClientEnded.Ending(pid);
                    try { _procs.KillTree(_target(g, pid)); }
                    catch (Exception ex) { ClientEnded.Forget(pid); _log.Warn("cabs", $"{st.Label}: couldn't end the leftover process (pid {pid}): {ex.Message}"); continue; }
                    _log.Info("cabs", $"{st.Label} window closed; ending the process that was still running (pid {pid}).");
                    _seen.Remove(pid);
                    ended.Add(pid);
                }
            }
        }
        foreach (var pid in _seen.Keys.Where(p => !live.Contains(p)).ToList()) _seen.Remove(pid);
        return ended;
    }

    private IReadOnlyList<CabWindow> SafeWindows(int pid)
    {
        try { return _windowsOf(pid) ?? Array.Empty<CabWindow>(); }
        catch (Exception) { return Array.Empty<CabWindow>(); }
    }

    private bool Busy(string name)
    {
        try { return _alreadyStopping?.Invoke(name) == true; } catch (Exception) { return false; }
    }

    private string? Shown(GameFolderEntry g)
    {
        if (_display is null) return null;
        try { return _display(g); } catch (Exception) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
        _cts.Dispose();
    }
}
