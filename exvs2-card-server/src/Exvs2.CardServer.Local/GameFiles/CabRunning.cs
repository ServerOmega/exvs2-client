using System.Diagnostics;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>Is the game running from this folder? Null = closed; otherwise why we think it runs.</summary>
public interface ICabRunningCheck
{
    string? RunningIn(string folder);
}

/// <summary>
/// A running <b>cab</b> counts only when <see cref="CabExe"/> is in <b>exactly</b> this folder (full path with a
/// trailing separator), so <c>EXVS2IB_V29_P2</c> never counts as <c>EXVS2IB_V29</c>, and the official LM
/// (<c>vsac29_Release_LM.exe</c>) in the same folder is not the cab. On Linux (Wine/Proton) the Windows path in the
/// command line is mapped back (<c>Z:\home\…</c>); a cab process whose folder can't be told counts as running, to be safe.
/// </summary>
public sealed class CabRunningCheck : ICabRunningCheck
{
    /// <summary>The cab game executable. The official LM (<c>vsac29_Release_LM.exe</c>) in the same folder is not the cab.</summary>
    public const string CabExe = "vsac29_Release.exe";

    /// <summary>Full path with trailing separators trimmed. For files and for equality of folders; prefer <see cref="SameFolder"/> or <see cref="IsUnder"/> for directories.</summary>
    public static string Norm(string path)
    {
        var p = Path.GetFullPath(path).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .TrimEnd(Path.DirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? p.ToUpperInvariant() : p;
    }

    /// <summary>
    /// Full path with a trailing directory separator, case-normalized on Windows. Prefix checks against this never
    /// treat <c>EXVS2IB_V29</c> as a parent of <c>EXVS2IB_V29_P2</c>.
    /// </summary>
    public static string NormDir(string path)
    {
        var p = Path.GetFullPath(path).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (p.Length > 0 && p[^1] != Path.DirectorySeparatorChar) p += Path.DirectorySeparatorChar;
        return OperatingSystem.IsWindows() ? p.ToUpperInvariant() : p;
    }

    public static bool SameFolder(string a, string b) => string.Equals(NormDir(a), NormDir(b), StringComparison.Ordinal);

    /// <summary>True when <paramref name="path"/> is <paramref name="parent"/> or a file or folder inside it (trailing-separator prefix).</summary>
    public static bool IsUnder(string parent, string path)
    {
        var root = NormDir(parent);
        var full = Path.GetFullPath(path).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (OperatingSystem.IsWindows()) full = full.ToUpperInvariant();
        if (string.Equals(full, root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal)) return true;
        return full.StartsWith(root, StringComparison.Ordinal);
    }

    public static bool IsGameExe(string fileName) =>
        fileName.StartsWith("vsac29", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    public static bool IsCabExe(string fileName) => string.Equals(fileName, CabExe, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The cab game exe (<see cref="CabExe"/>) is running from this exact folder. The official LM in the same folder
    /// does not count, so the web UI and the Client window agree (both use this rule).
    /// </summary>
    public string? RunningIn(string folder) =>
        RunningInFrom(folder, RunningExePaths(IsCabExe));

    /// <summary>Same exact-folder rule as <see cref="RunningIn"/>, with supplied exe paths (null = path couldn't be told). For tests.</summary>
    public static string? RunningInFrom(string folder, IEnumerable<string?> exePaths)
    {
        foreach (var path in exePaths)
        {
            if (path is null) return "a game is running and its folder can't be told; close it first";
            if (!IsCabExe(Path.GetFileName(path))) continue;   // official LM in this folder is not the cab
            var dir = Path.GetDirectoryName(path);
            if (dir is not null && SameFolder(dir, folder)) return "the game is running from this folder; close it first";
        }
        return null;
    }

    /// <summary>The last path segment of a command-line argument, Windows or Wine style.</summary>
    public static string LastSegment(string arg) => arg.Replace('\\', '/').Split('/').Last();

    /// <summary>A running executable whose file name matched, with process id. A null path means the path couldn't be told.</summary>
    public readonly record struct RunningExe(int Pid, string? Path);

    /// <summary>
    /// Full paths of running executables whose file name matches <paramref name="fileNameMatches"/>.
    /// A null path means a matching process was seen but its path couldn't be told (counts as running, to be safe).
    /// Shared by the exe patcher (any vsac29*.exe folder), the cab launcher, and the cab crash watcher.
    /// </summary>
    public static IEnumerable<string?> RunningExePaths(Func<string, bool> fileNameMatches) =>
        RunningExes(fileNameMatches).Select(e => e.Path);

    /// <summary>
    /// Same exact-path scan as <see cref="RunningExePaths"/>, including each process id so the crash watcher and
    /// the busy guard share one implementation (<c>EXVS2IB_V29</c> vs <c>EXVS2IB_V29_P2</c> stay distinct).
    /// </summary>
    public static IEnumerable<RunningExe> RunningExes(Func<string, bool> fileNameMatches)
    {
        Interlocked.Increment(ref _scans);
        if (OperatingSystem.IsWindows())
        {
            // [2026-11-23 responsiveness] Name first, path only for the few processes whose name matches. Reading
            // MainModule for every process on the PC took ~0.8 s per scan (147 processes), and the Client window, the
            // web UI and the crash watcher scan many times per refresh (once per cab, and more), so the window froze for
            // seconds at a time with several cabs. The process name comes with the process list for free; the path is
            // read with QueryFullProcessImageName (~0.01 ms) and only falls back to MainModule if that fails.
            // [2026-12-05 settings freeze] The process list (pid and name only) is reused for half a second: one status answer or
            // page load asked for it nine times, and every ask lists and disposes every process on the PC. The path is still read
            // fresh, and a process that has ended since the list was made is skipped.
            foreach (var (pid, name) in WindowsProcessNames())
            {
                RunningExe? hit;
                try { hit = Match(pid, name, () => ImagePathOfPid(pid), fileNameMatches); }
                catch (ProcessGoneException) { continue; }
                if (hit is { } found) yield return found;
            }
            yield break;
        }
        if (!Directory.Exists("/proc")) yield break;
        // [2026-12-06 perf] The /proc command lines are reused for half a second, like the Windows list above: the crash watcher
        // asks twice a second (cab and LM) and the router port check, the status answer and page loads ask too, and every ask
        // read the cmdline file of every process on the PC. The folder is still read fresh, and a process that ended is skipped.
        foreach (var (pid, args) in LinuxProcessArgs())
        {
            var exe = args.FirstOrDefault(a => fileNameMatches(LastSegment(a)));
            if (exe is null) continue;
            var d = "/proc/" + pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!Directory.Exists(d)) continue;   // ended since the list was made
            var folder = FolderOf(exe, () => { try { return new DirectoryInfo(Path.Combine(d, "cwd")).LinkTarget; } catch { return null; } }, WineDrive(d));
            yield return new RunningExe(pid, folder is null ? null : Path.Combine(folder, LastSegment(exe)));
        }
    }

    private static long _linuxListAt;
    private static (int Pid, string[] Args)[]? _linuxList;

    private static (int Pid, string[] Args)[] LinuxProcessArgs()
    {
        lock (WinListMu)
        {
            if (_linuxList is not null && System.Diagnostics.Stopwatch.GetElapsedTime(_linuxListAt) < ProcessListFor) return _linuxList;
        }
        var list = new List<(int, string[])>();
        foreach (var d in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(d), out var pid)) continue;
            string[] args;
            try { args = File.ReadAllText(Path.Combine(d, "cmdline")).Split('\0', StringSplitOptions.RemoveEmptyEntries); } catch { continue; }
            if (args.Length > 0) list.Add((pid, args));
        }
        var arr = list.ToArray();
        lock (WinListMu) { _linuxList = arr; _linuxListAt = System.Diagnostics.Stopwatch.GetTimestamp(); }
        return arr;
    }

    private sealed class ProcessGoneException : Exception { }

    private static readonly object WinListMu = new();
    private static long _winListAt;
    private static (int Pid, string Name)[]? _winList;
    /// <summary>How long one Windows process list may be reused (0 = never). Tests set it.</summary>
    public static TimeSpan ProcessListFor { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Forget the remembered process list (a cab was just started or stopped by the Client).</summary>
    public static void ForgetProcessList() { lock (WinListMu) { _winList = null; _linuxList = null; } }

    private static (int Pid, string Name)[] WindowsProcessNames()
    {
        lock (WinListMu)
        {
            if (_winList is not null && System.Diagnostics.Stopwatch.GetElapsedTime(_winListAt) < ProcessListFor) return _winList;
        }
        var list = new List<(int, string)>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                string name;
                try { name = p.ProcessName; } catch { continue; }   // exited meanwhile
                list.Add((p.Id, name));
            }
        }
        var arr = list.ToArray();
        lock (WinListMu) { _winList = arr; _winListAt = System.Diagnostics.Stopwatch.GetTimestamp(); }
        return arr;
    }

    /// <summary>Path of the process with this id; null when it can't be read; <see cref="ProcessGoneException"/> when it has ended.</summary>
    private static string? ImagePathOfPid(int pid)
    {
        try { if (WinImage.Path(pid) is { Length: > 0 } fast) return fast; } catch (Exception) { }
        try { using var p = Process.GetProcessById(pid); return ImagePath(p); }
        catch (ArgumentException) { throw new ProcessGoneException(); }
        catch (Exception) { return null; }
    }

    /// <summary>The folder of every running game process (null = unknown folder).</summary>
    public static IEnumerable<string?> GameProcessFolders()
    {
        foreach (var path in RunningExePaths(IsGameExe))
            yield return path is null ? null : Path.GetDirectoryName(path);
    }

    /// <summary>
    /// Any running program whose executable lives in <b>exactly</b> this folder (the game, an LM, or anything else).
    /// Same exact-path rule as <see cref="RunningIn"/>, so a sibling folder with a longer name is not a match.
    /// </summary>
    public static string? ProgramRunningFrom(string folder)
    {
        Interlocked.Increment(ref _scans);
        if (OperatingSystem.IsWindows())
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    var path = ImagePath(p);
                    if (string.IsNullOrEmpty(path)) continue;
                    var dir = Path.GetDirectoryName(path);
                    if (dir is not null && SameFolder(dir, folder))
                        return "a program from this folder is running (the game or the LM); close it first";
                }
            }
            return null;
        }
        if (!Directory.Exists("/proc")) return null;
        foreach (var d in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(d), out _)) continue;
            string[] args;
            try { args = File.ReadAllText(Path.Combine(d, "cmdline")).Split('\0', StringSplitOptions.RemoveEmptyEntries); } catch { continue; }
            foreach (var a in args)
            {
                if (!a.Replace('\\', '/').EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                var dir = FolderOf(a, () => { try { return new DirectoryInfo(Path.Combine(d, "cwd")).LinkTarget; } catch { return null; } }, WineDrive(d));
                if (dir is not null && SameFolder(dir, folder))
                    return "a program from this folder is running (the game or the LM); close it first";
            }
        }
        return null;
    }

    /// <summary>
    /// One process from the Windows process list: the name is checked first (free), and the path is read only when the
    /// name matches. ProcessName has no extension, so it is tried as &lt;name&gt;.exe too. A null path (couldn't be read)
    /// still counts, to be safe.
    /// </summary>
    internal static RunningExe? Match(int pid, string processName, Func<string?> path, Func<string, bool> fileNameMatches)
    {
        if (!fileNameMatches(processName + ".exe") && !fileNameMatches(processName)) return null;
        var full = path();
        if (full is null) return new RunningExe(pid, null);
        return fileNameMatches(Path.GetFileName(full)) ? new RunningExe(pid, full) : null;
    }

    private static long _scans;
    /// <summary>[2026-11-23] How many process-list scans ran since the Client started (tests and diagnostics).</summary>
    public static long ScanCount => Interlocked.Read(ref _scans);

    /// <summary>
    /// Windows: the full path of a process's executable, or null when it can't be read. QueryFullProcessImageName needs
    /// only PROCESS_QUERY_LIMITED_INFORMATION and reads one string, where <see cref="Process.MainModule"/> opens the
    /// process with VM read rights and walks its module list (slow, and refused for more processes).
    /// </summary>
    public static string? ImagePath(Process p)
    {
        if (OperatingSystem.IsWindows())
        {
            try { if (WinImage.Path(p.Id) is { Length: > 0 } fast) return fast; } catch (Exception) { }
        }
        try { return p.MainModule?.FileName; } catch (Exception) { return null; }
    }

    private static class WinImage
    {
        private const uint QueryLimitedInformation = 0x1000;
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, System.Text.StringBuilder name, ref int size);

        public static string? Path(int pid)
        {
            var h = OpenProcess(QueryLimitedInformation, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new System.Text.StringBuilder(1024);
                var n = sb.Capacity;
                return QueryFullProcessImageNameW(h, 0, sb, ref n) && n > 0 ? sb.ToString(0, n) : null;
            }
            finally { CloseHandle(h); }
        }
    }

    /// <summary>
    /// [2026-11-28] A Wine drive letter as the process's own prefix maps it: <c>&lt;WINEPREFIX&gt;/dosdevices/f:</c> is a link to the
    /// folder it stands for. The Linux cab runs as <c>F:\vsac29_Release.exe</c> (F: is its game folder, the 21-31 fix), so without
    /// this a running cab's folder "can't be told", Stop found no process to end, and Play said another game was running.
    /// <paramref name="procDir"/> is <c>/proc/&lt;pid&gt;</c>. Null when the process has no prefix or the drive has no link.
    /// </summary>
    internal static Func<char, string?> WineDrive(string procDir) => letter =>
    {
        try
        {
            string? prefix = null;
            foreach (var kv in File.ReadAllText(Path.Combine(procDir, "environ")).Split('\0'))
                if (kv.StartsWith("WINEPREFIX=", StringComparison.Ordinal)) { prefix = kv["WINEPREFIX=".Length..]; break; }
            if (string.IsNullOrWhiteSpace(prefix)) return null;
            return DriveTarget(prefix, letter);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    };

    /// <summary>The folder <c>&lt;prefix&gt;/dosdevices/&lt;letter&gt;:</c> links to (relative links resolve from dosdevices), or null.</summary>
    internal static string? DriveTarget(string winePrefix, char letter)
    {
        var dir = Path.Combine(winePrefix, "dosdevices");
        var link = new FileInfo(Path.Combine(dir, char.ToLowerInvariant(letter) + ":"));
        var target = link.LinkTarget;
        if (string.IsNullOrEmpty(target)) return null;
        var full = Path.GetFullPath(Path.Combine(dir, target)).TrimEnd('/');
        return full.Length == 0 ? "/" : full;
    }

    /// <summary>The folder of a game exe argument as seen on Linux: "Z:\a\b\vsac.exe" → "/a/b"; a bare name uses the cwd.
    /// Another drive letter ("F:\vsac.exe") is mapped through <paramref name="drive"/> (the process's own Wine drive links), else null.</summary>
    public static string? FolderOf(string exeArg, Func<string?> cwd, Func<char, string?>? drive = null)
    {
        var a = exeArg.Replace('\\', '/');
        if (a.Length > 2 && a[1] == ':' && char.ToUpperInvariant(a[0]) == 'Z') a = a[2..];
        else if (a.Length > 2 && a[1] == ':')
        {
            if (drive?.Invoke(a[0]) is not { Length: > 0 } root) return null;   // another Wine drive we can't map
            var rel = Path.GetDirectoryName(a[2..].TrimStart('/'));
            return string.IsNullOrEmpty(rel) ? root : Path.GetFullPath(Path.Combine(root, rel));
        }
        var dir = Path.GetDirectoryName(a);
        if (string.IsNullOrEmpty(dir)) return cwd();
        return dir.StartsWith('/') ? dir : (cwd() is { } c ? Path.GetFullPath(Path.Combine(c, dir)) : null);
    }
}
