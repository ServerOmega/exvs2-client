using System.Diagnostics;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Local.Lm;

/// <summary>Start and stop one Official, Lite or Custom LM executable by exact path (never by name).</summary>
public interface ILmExeHost
{
    IReadOnlyList<int> Find(string exePath);
    int Start(string exePath, string workDir, string arguments = "");
    void Stop(int pid);
    bool IsRunning(int pid);
}

/// <summary>Default host: starts the exe in its folder. [2026-12-04] Stop force-quits that process tree by default;
/// with <see cref="ForceQuit"/> off it asks the program to close first, then ends it if it stays up.</summary>
public sealed class LmExeHost : ILmExeHost
{
    public TimeSpan CloseWait { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>[2026-12-04] Default on: Stop ends the LM process tree at once (Windows process tree; Linux, that pid and its descendants).</summary>
    public bool ForceQuit { get; set; } = true;

    public IReadOnlyList<int> Find(string exePath)
    {
        var name = Path.GetFileName(exePath);
        return CabRunningCheck.RunningExes(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
            .Where(e => e.Path is not null && ExactExeRunningCheck.SameExe(e.Path, exePath))
            .Select(e => e.Pid).ToList();
    }

    public int Start(string exePath, string workDir, string arguments = "")
    {
        var work = string.IsNullOrWhiteSpace(workDir) ? (Path.GetDirectoryName(exePath) ?? "") : workDir;
        ProcessStartInfo psi;
        if (!OperatingSystem.IsWindows() && exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var wine = FindWine() ?? throw new InvalidOperationException("Wine wasn't found, so the official LM can't start on this Linux PC.");
            psi = new ProcessStartInfo(wine)
            {
                WorkingDirectory = work,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(exePath);
            if (!string.IsNullOrWhiteSpace(arguments))
                foreach (var a in arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)) psi.ArgumentList.Add(a);
        }
        else
        {
            psi = new ProcessStartInfo(exePath)
            {
                WorkingDirectory = work,
                Arguments = arguments ?? "",
                UseShellExecute = false,
            };
        }
        var p = Process.Start(psi) ?? throw new InvalidOperationException("The LM program didn't start.");
        return p.Id;
    }

    private static string? FindWine()
    {
        foreach (var name in new[] { "wine", "wine64" })
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (Exception ex) when (ex is ArgumentException or IOException) { }
            }
        }
        return null;
    }

    public void Stop(int pid)
    {
        var ctl = new CabProcessControl();
        if (!ForceQuit)
        {
            try { ctl.AskToClose(pid); } catch { }
            var until = DateTime.UtcNow + CloseWait;
            while (DateTime.UtcNow < until)
            {
                if (ctl.HasExited(pid)) return;
                Thread.Sleep(50);
            }
        }
        try { ctl.KillTree(new CabKillTarget(pid)); } catch { }
    }

    public bool IsRunning(int pid) => !new CabProcessControl().HasExited(pid);
}
