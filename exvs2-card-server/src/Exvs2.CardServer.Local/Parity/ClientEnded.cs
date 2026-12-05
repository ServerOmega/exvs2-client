using System.Collections.Concurrent;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-11-22] Processes the Client itself is closing (Stop, Stop all, seat change, LM stop). The cab watcher checks here
/// before it calls an exit a crash: a process the Client ended (e.g. "didn't close in 5 s", exit code 0xFFFFFFFF from
/// TerminateProcess) is logged as INFO "ended by the Client", not as an ERROR crash. Entries expire after
/// <see cref="Keep"/>, so a later real crash of a reused pid is still reported.
/// </summary>
public static class ClientEnded
{
    public enum How { AskedToClose, Ended }
    public static TimeSpan Keep { get; } = TimeSpan.FromMinutes(2);
    private static readonly ConcurrentDictionary<int, (How How, DateTime AtUtc)> _pids = new();

    /// <summary>The Client asked this pid to close (window close / SIGTERM).</summary>
    public static void Asked(int pid) => _pids.AddOrUpdate(pid, (How.AskedToClose, DateTime.UtcNow), (_, old) => old.How == How.Ended ? (How.Ended, DateTime.UtcNow) : (How.AskedToClose, DateTime.UtcNow));
    /// <summary>The Client is ending this pid (it didn't close in time).</summary>
    public static void Ending(int pid) { Prune(); _pids[pid] = (How.Ended, DateTime.UtcNow); }
    /// <summary>The close or kill failed (the process is still running): don't mask a later real crash.</summary>
    public static void Forget(int pid) => _pids.TryRemove(pid, out _);
    private static void Prune()
    {
        var now = DateTime.UtcNow;
        foreach (var pair in _pids.Where(x => now - x.Value.AtUtc > Keep)) _pids.TryRemove(pair.Key, out _);
    }

    /// <summary>How the Client stopped this pid, if it did recently. Removes the entry.</summary>
    public static How? Take(int pid, DateTime? nowUtc = null)
    {
        if (!_pids.TryRemove(pid, out var v)) return null;
        return (nowUtc ?? DateTime.UtcNow) - v.AtUtc <= Keep ? v.How : null;
    }

    /// <summary>Tests.</summary>
    public static void Clear() => _pids.Clear();
}
