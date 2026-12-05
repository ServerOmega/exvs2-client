using System.Diagnostics;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-11-28] Linux force stop for one cab. Under Wine/Proton the cab's <c>F:\vsac29_Release.exe</c> is not a child of
/// the Client or of Proton's launcher, and its prefix's wineserver, steam.exe and the python launcher stay behind when
/// only that one pid is ended. So: ask that prefix's wineserver to quit (<c>wineserver -k</c>), then SIGKILL the cab pid, its
/// descendants and every process whose environment names this cab's own prefix. Skips the prefix-wide part when another
/// running cab shares the prefix, and never touches this process, its parents, other prefixes or the LM.
/// </summary>
public static class CabKill
{
    /// <summary>The Wine prefix folder a cab's processes carry in WINEPREFIX: Proton keeps it in <c>pfx</c> under the compat data folder.</summary>
    public static string? WinePrefix(string gameFolder, LinuxRunner? linux, bool? windows = null)
    {
        var dir = CabLaunch.PrefixFolder(gameFolder, linux, windows);
        if (dir is null) return null;
        return (linux?.Kind ?? RunnerKind.Wine) == RunnerKind.Proton ? Path.Combine(dir, "pfx") : dir;
    }

    /// <summary>wineserver of the cab's runner when it can be found (Proton: files/bin or dist/bin; Wine: next to the wine binary).</summary>
    public static string? WineServer(LinuxRunner? linux)
    {
        var rp = linux?.RunnerPath;
        if (string.IsNullOrWhiteSpace(rp)) return null;
        var candidates = linux!.Kind switch
        {
            RunnerKind.Proton => new[] { Path.Combine(rp, "files", "bin", "wineserver"), Path.Combine(rp, "dist", "bin", "wineserver") },
            RunnerKind.Wine => new[] { Path.Combine(Path.GetDirectoryName(rp) ?? "", "wineserver") },
            _ => Array.Empty<string>(),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string NormPath(string p) => p.Length > 1 ? p.TrimEnd('/') : p;

    /// <summary>pids (same user) whose environment puts them in this Wine prefix (WINEPREFIX, or STEAM_COMPAT_DATA_PATH for Proton).</summary>
    internal static IReadOnlyList<int> InPrefix(string winePrefix, string procRoot = "/proc")
    {
        var wine = NormPath(winePrefix);
        var parent = Path.GetDirectoryName(wine);
        var res = new List<int>();
        foreach (var d in Directory.EnumerateDirectories(procRoot))
        {
            if (!int.TryParse(Path.GetFileName(d), out var pid)) continue;
            try
            {
                var env = File.ReadAllText(Path.Combine(d, "environ"));
                foreach (var kv in env.Split('\0'))
                {
                    if (kv.StartsWith("WINEPREFIX=", StringComparison.Ordinal) && NormPath(kv["WINEPREFIX=".Length..]) == wine) { res.Add(pid); break; }
                    // Proton: the compat data folder is the parent of pfx
                    if (Path.GetFileName(wine) == "pfx" && parent is not null && kv.StartsWith("STEAM_COMPAT_DATA_PATH=", StringComparison.Ordinal) && NormPath(kv["STEAM_COMPAT_DATA_PATH=".Length..]) == parent) { res.Add(pid); break; }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // gone, or another user's
        }
        return res;
    }

    private static int ParentOf(int pid, string procRoot)
    {
        try
        {
            var stat = File.ReadAllText(Path.Combine(procRoot, pid.ToString(), "stat"));
            var rest = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');   // state ppid ...
            return int.Parse(rest[1]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException) { return 0; }
    }

    internal static HashSet<int> DescendantsAndSelf(int pid, string procRoot = "/proc")
    {
        var parentOf = new Dictionary<int, int>();
        foreach (var d in Directory.EnumerateDirectories(procRoot))
            if (int.TryParse(Path.GetFileName(d), out var p)) parentOf[p] = ParentOf(p, procRoot);
        var set = new HashSet<int> { pid };
        var grew = true;
        while (grew)
        {
            grew = false;
            foreach (var (child, par) in parentOf)
                if (set.Contains(par) && set.Add(child)) grew = true;
        }
        return set;
    }

    /// <summary>This process and its parents: never ended.</summary>
    internal static HashSet<int> Protected(string procRoot = "/proc")
    {
        var keep = new HashSet<int>();
        for (var p = Environment.ProcessId; p > 1 && keep.Add(p);) p = ParentOf(p, procRoot);
        return keep;
    }

    /// <param name="signal">kill(pid, sig); returns 0 when sent.</param>
    public static IReadOnlyList<int> KillLinux(CabKillTarget t, Func<int, int, int> signal, string procRoot = "/proc", Func<string, string, bool>? wineserverKill = null)
    {
        var all = DescendantsAndSelf(t.Pid, procRoot);
        if (t.WinePrefix is { Length: > 0 } prefix && !t.PrefixShared)
        {
            if (t.WineServer is { Length: > 0 } ws) (wineserverKill ?? RunWineserverKill)(ws, prefix);
            foreach (var p in InPrefix(prefix, procRoot)) all.Add(p);
        }
        foreach (var keep in Protected(procRoot)) all.Remove(keep);
        var ended = new List<int>();
        foreach (var pid in all)
            if (signal(pid, 9) == 0) ended.Add(pid);
        return ended;
    }

    private static bool RunWineserverKill(string wineserver, string prefix)
    {
        try
        {
            var psi = new ProcessStartInfo(wineserver) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-k");
            psi.Environment["WINEPREFIX"] = prefix;
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch (InvalidOperationException) { } return false; }
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
