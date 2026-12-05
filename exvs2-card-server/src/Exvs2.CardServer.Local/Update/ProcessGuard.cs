using System.Diagnostics;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Local.Update;

public enum BlockerKind { Client, Cab, Lm }

/// <summary>A running program that must be closed before an update is applied. <see cref="Folder"/> is the game folder's
/// own name (never a full path); null when the program's folder couldn't be told.</summary>
public sealed record Blocker(BlockerKind Kind, int Pid, string Exe, string? Folder)
{
    public string Text => Kind switch
    {
        BlockerKind.Client => $"another EXVS2 Client is open (process {Pid})",
        BlockerKind.Cab => $"a cab is running ({Exe}{(Folder is null ? "" : " in " + Folder)}, process {Pid})",
        _ => $"the LM is running ({Exe}{(Folder is null ? "" : " in " + Folder)}, process {Pid})",
    };
}

/// <summary>One running process as the guard sees it. <see cref="Path"/> is null when it couldn't be read.</summary>
public readonly record struct ProcInfo(int Pid, string Name, string? Path);

/// <summary>
/// [2026-12-02 update safeguards] What must be closed before the Client replaces any of its files, launches an
/// installer or swaps a hook DLL: any other <c>exvs2-client</c> (or card server) process, any cab
/// <c>vsac29_Release.exe</c> and the official LM <c>vsac29_Release_LM.exe</c>. Windows lists processes by name; Linux
/// (Wine / Proton) uses the same /proc scan the cab launcher uses, so a cab started as <c>Z:\home\…\vsac29_Release.exe</c>
/// or <c>F:\vsac29_Release.exe</c> is found. A matching process whose folder can't be told still counts, to be safe.
/// This class only looks; it never touches a process.
/// </summary>
public static class ProcessGuard
{
    public const string CabExe = CabRunningCheck.CabExe;           // vsac29_Release.exe
    public const string LmExe = "vsac29_Release_LM.exe";
    public static readonly string[] ClientNames = { "exvs2-client", "exvs2-card-server" };

    static bool IsCab(string file) => string.Equals(file, CabExe, StringComparison.OrdinalIgnoreCase);
    static bool IsLm(string file) => string.Equals(file, LmExe, StringComparison.OrdinalIgnoreCase);
    static bool IsClient(string file)
    {
        var n = file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
        return ClientNames.Any(c => string.Equals(c, n, StringComparison.OrdinalIgnoreCase));
    }

    static string? Leaf(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var dir = path.Replace('\\', '/');
        var cut = dir.LastIndexOf('/');
        if (cut <= 0) return null;
        var parent = dir[..cut].TrimEnd('/');
        var name = parent[(parent.LastIndexOf('/') + 1)..];
        return name.Length == 0 || name.Length > 64 ? null : name;
    }

    /// <summary>Pure classification (tests and the real scan share it). <paramref name="selfPid"/> is never a blocker.</summary>
    public static IReadOnlyList<Blocker> Classify(IEnumerable<ProcInfo> procs, int selfPid)
    {
        var list = new List<Blocker>();
        foreach (var p in procs)
        {
            if (p.Pid == selfPid) continue;
            var file = p.Path is { Length: > 0 } ? p.Path.Replace('\\', '/').Split('/').Last() : p.Name;
            if (IsCab(file) || IsCab(p.Name)) list.Add(new Blocker(BlockerKind.Cab, p.Pid, CabExe, Leaf(p.Path)));
            else if (IsLm(file) || IsLm(p.Name)) list.Add(new Blocker(BlockerKind.Lm, p.Pid, LmExe, Leaf(p.Path)));
            else if (IsClient(file) || IsClient(p.Name)) list.Add(new Blocker(BlockerKind.Client, p.Pid, file, null));
        }
        return list.OrderBy(b => b.Kind).ThenBy(b => b.Pid).ToList();
    }

    /// <summary>Scans this PC's processes. <paramref name="lister"/> and <paramref name="selfPid"/> are for tests.</summary>
    public static IReadOnlyList<Blocker> Scan(Func<IEnumerable<ProcInfo>>? lister = null, int? selfPid = null)
        => Classify((lister ?? SystemProcesses).Invoke(), selfPid ?? Environment.ProcessId);

    /// <summary>"a cab is running (…), the LM is running (…) and another EXVS2 Client is open (…)" ; null when nothing blocks.</summary>
    public static string? Describe(IReadOnlyList<Blocker> list)
    {
        if (list.Count == 0) return null;
        var parts = list.Take(6).Select(b => b.Text).ToList();
        var more = list.Count - parts.Count;
        var s = parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
        return more > 0 ? s + $" (and {more} more)" : s;
    }

    /// <summary>The real process list: only the programs this guard cares about, with their paths where readable.</summary>
    public static IEnumerable<ProcInfo> SystemProcesses()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    string name;
                    try { name = p.ProcessName; } catch { continue; }
                    var exe = name + ".exe";
                    if (!(IsCab(exe) || IsLm(exe) || IsClient(name))) continue;
                    yield return new ProcInfo(p.Id, exe, CabRunningCheck.ImagePath(p));
                }
            }
            yield break;
        }
        // Linux: game programs run under Wine / Proton, so use the shared /proc command-line scan (maps Z:\ and Wine drives)
        foreach (var e in CabRunningCheck.RunningExes(IsCab)) yield return new ProcInfo(e.Pid, CabExe, e.Path ?? CabExe);
        foreach (var e in CabRunningCheck.RunningExes(IsLm)) yield return new ProcInfo(e.Pid, LmExe, e.Path ?? LmExe);
        if (!Directory.Exists("/proc")) yield break;
        foreach (var d in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(d), out var pid)) continue;
            string? target = null;
            try { target = new FileInfo(Path.Combine(d, "exe")).LinkTarget; } catch { }
            var file = target is null ? null : target.Replace('\\', '/').Split('/').Last();
            if (file is null)
            {
                try { file = File.ReadAllText(Path.Combine(d, "cmdline")).Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Replace('\\', '/').Split('/').Last(); }
                catch { continue; }
            }
            if (file is not null && IsClient(file)) yield return new ProcInfo(pid, file, null);
        }
    }
}
