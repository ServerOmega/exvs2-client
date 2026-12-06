using System.Diagnostics;
using System.Runtime.InteropServices;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>Closing one cab's own process. Tests replace it; nothing here runs unless the operator confirms.</summary>
public interface ICabProcessControl
{
    /// <summary>Process ids whose executable is exactly this path (EXVS2IB_V29 never matches EXVS2IB_V29_P2).</summary>
    IReadOnlyList<int> Find(string exePath);
    /// <summary>Asks the process to close (window close on Windows, SIGTERM on Linux). False if it couldn't be asked.</summary>
    bool AskToClose(int pid);
    bool HasExited(int pid);
    /// <summary>Ends exactly this one process id (not its tree, never by name).</summary>
    void Kill(int pid);
    /// <summary>
    /// [2026-11-28] Force stop: ends this cab's process and everything it started, and only that. Windows: the process tree.
    /// Linux: the cab's descendants plus every process of that cab's own Wine prefix (its wineserver, Proton's launcher and
    /// steam.exe), never another cab's prefix, the LM or the Client. Returns the pids it ended.
    /// </summary>
    IReadOnlyList<int> KillTree(CabKillTarget target) { Kill(target.Pid); return new[] { target.Pid }; }
}

/// <summary>What a force stop may end. <see cref="WinePrefix"/> is the cab's own Wine prefix folder on Linux (null on Windows);
/// <see cref="PrefixShared"/> is true when another running cab uses the same prefix, so the prefix-wide part is skipped.</summary>
public sealed record CabKillTarget(int Pid, string? WinePrefix = null, string? WineServer = null, bool PrefixShared = false);

public sealed class CabProcessControl : ICabProcessControl
{
    public IReadOnlyList<int> Find(string exePath) =>
        CabRunningCheck.RunningExes(n => string.Equals(n, ExactExeRunningCheck.CabExe, StringComparison.OrdinalIgnoreCase))
            .Where(e => e.Path is not null && ExactExeRunningCheck.SameExe(e.Path, exePath)).Select(e => e.Pid).ToList();

    public bool AskToClose(int pid)
    {
        ClientEnded.Asked(pid);   // so the cab watcher doesn't call this exit a crash
        try
        {
            if (OperatingSystem.IsWindows()) { using var p = Process.GetProcessById(pid); var sent = p.CloseMainWindow(); if (!sent) ClientEnded.Forget(pid); return sent; }
            return SysKill(pid, 15) == 0;   // SIGTERM to that one pid (Wine closes the game window)
        }
        catch (ArgumentException) { return true; }       // already gone
        catch (Exception) { ClientEnded.Forget(pid); return false; }
    }

    public bool HasExited(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.HasExited; }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    public void Kill(int pid)
    {
        ClientEnded.Ending(pid);
        CabRunningCheck.ForgetProcessList();
        try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: false); }
        catch (ArgumentException) { }
        catch { ClientEnded.Forget(pid); throw; }
    }

    public IReadOnlyList<int> KillTree(CabKillTarget t)
    {
        ClientEnded.Ending(t.Pid);
        if (OperatingSystem.IsWindows())
        {
            try { using var p = Process.GetProcessById(t.Pid); p.Kill(entireProcessTree: true); }
            catch (ArgumentException) { }
            catch { ClientEnded.Forget(t.Pid); throw; }
            return new[] { t.Pid };
        }
        return CabKill.KillLinux(t, SysKill);
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SysKill(int pid, int sig);
}
