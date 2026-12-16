using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>A running game process seen in one of the configured game folders.</summary>
public sealed record WatchedProc(int Pid, string Path);

/// <summary>What the watcher needs from the OS. Tests inject a fake.</summary>
public interface IProcessProbe
{
    /// <summary>Running processes whose file name is exactly <paramref name="exeName"/> with a known full path.</summary>
    IEnumerable<WatchedProc> Running(string exeName);
    /// <summary>Called once when a process is first seen, so its exit code can be read later (Windows keeps a handle).</summary>
    void Track(int pid);
    /// <summary>The exit code of a tracked process that has ended, or null when it can't be told. Releases the handle.</summary>
    int? ExitCode(int pid);
    /// <summary>
    /// Windows only: the exception code from the Application Error (event 1000) record for this process, or
    /// <see cref="CabWatch.HangExitCode"/> when the Application Hang (event 1002) record says Windows closed it because it
    /// stopped responding, or null. Never returns offsets or module details.
    /// </summary>
    Task<uint?> CrashCodeAsync(int pid, string exePath, DateTime exitedUtc, CancellationToken ct);
}

/// <summary>
/// Watches the cab (<c>vsac29_Release.exe</c>) and game LM (<c>vsac29_Release_LM.exe</c>) in each configured game
/// folder, by exact full path, and writes one log line when one ends. A crash or unexpected exit is an ERROR, e.g.
/// "Cab 2 (EXVS2IB_V29_P2) crashed at 9:48 PM, exit code 0xC0000005", so it shows under "Warnings and errors". A
/// clean exit (code 0) or an unknown code is INFO. Read-only: it never starts, stops or touches a process or file.
/// </summary>
public sealed class CabWatch : IAsyncDisposable
{
    public const string LmExe = "vsac29_Release_LM.exe";
    /// <summary>[2026-12-06] The exit code Windows gives a program it closed because it stopped responding (STATUS_APPLICATION_HANG,
    /// "Not Responding"). It is a freeze, not a crash, so the log says "stopped responding".</summary>
    public const uint HangExitCode = 0xCFFFFFFFu;
    private readonly Func<IReadOnlyList<GameFolderEntry>> _folders;
    private readonly LogFeed _log;
    private readonly IProcessProbe _probe;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeZoneInfo _tz;
    private readonly Func<GameFolderEntry, string>? _display;
    private readonly Dictionary<int, (string Label, string Path)> _seen = new();
    /// <summary>[2026-11-20] A watched process ended: its game folder and whether it was the game LM (false = the cab).
    /// The Client frees that cab's LM seat at once instead of waiting for the idle timeout.</summary>
    public event Action<string, bool>? Exited;

    /// <summary>[2026-12-16 load exit] A cab process ended, after the exit code and any crash record are known.
    /// Raised for the cab only, not the LM. The Client uses it to tell a quit or a process end during loading
    /// from a crash, a hang, or a stop this Client asked for.</summary>
    public readonly record struct CabStop(string Folder, int? ExitCode, uint? CrashCode, bool ClosedByClient, DateTime ExitedUtc);
    public event Action<CabStop>? Stopped;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);

    /// <param name="display">[2026-11-22] The cab's shown name ("Cab 3 (Server B)", the user's saved server name), same as the Client window rows; null = folder name.</param>
    public CabWatch(Func<IReadOnlyList<GameFolderEntry>> folders, LogFeed log, IProcessProbe? probe = null, Func<DateTime>? utcNow = null, TimeZoneInfo? tz = null, Func<GameFolderEntry, string>? display = null)
    {
        _folders = folders; _log = log; _probe = probe ?? new OsProcessProbe(); _utcNow = utcNow ?? (() => DateTime.UtcNow); _tz = tz ?? TimeZoneInfo.Local; _display = display;
    }

    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await TickAsync(_cts.Token); } catch (OperationCanceledException) { break; } catch (Exception) { /* never break the Client */ }
            try { await Task.Delay(Interval, _cts.Token); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Label for the log: "Cab 2 (EXVS2IB_V29_P2)", or "LM (EXVS2IB_V29)" for the game LM.</summary>
    public static string Label(IReadOnlyList<GameFolderEntry> all, GameFolderEntry g, bool lm, string? shown = null)
    {
        var leaf = new DirectoryInfo(g.Path.TrimEnd('\\', '/')).Name;
        if (lm) return $"LM ({leaf})";
        var n = (shown ?? g.Name ?? "").Trim();
        var named = n.Length > 0 && !n.Equals(leaf, StringComparison.OrdinalIgnoreCase);
        var idx = all.ToList().IndexOf(g) + 1;
        return named ? $"{n} ({leaf})" : $"Cab {idx} ({leaf})";
    }

    private string? Shown(GameFolderEntry g)
    {
        if (_display is null) return null;
        try { return _display(g); } catch (Exception) { return null; }
    }

    public static string Code(int code) => code is < 0 or > 255 ? "0x" + unchecked((uint)code).ToString("X8", CultureInfo.InvariantCulture) : code.ToString(CultureInfo.InvariantCulture);

    /// <summary>One pass: note new processes, report the ones that ended. Public for tests.</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        var folders = _folders();
        // [2026-12-06 perf] No game folders and nothing being watched: there is nothing to look for, so the process list isn't read.
        if (folders.Count == 0 && _seen.Count == 0) return;
        // [2026-11-23 responsiveness] The shown name (which reads the cab's files and the process list) is worked out only
        // for a process seen for the first time, not for every folder every second.
        var wanted = new Dictionary<string, (GameFolderEntry Folder, bool Lm)>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var g in folders)
        {
            wanted[ExactExeRunningCheck.Norm(Path.Combine(g.Path, ExactExeRunningCheck.CabExe))] = (g, false);
            wanted[ExactExeRunningCheck.Norm(Path.Combine(g.Path, LmExe))] = (g, true);
        }
        var now = new HashSet<int>();
        foreach (var exe in new[] { ExactExeRunningCheck.CabExe, LmExe })
            foreach (var p in _probe.Running(exe))
            {
                if (!wanted.TryGetValue(ExactExeRunningCheck.Norm(p.Path), out var w)) continue;   // other folders: not ours
                now.Add(p.Pid);
                if (_seen.ContainsKey(p.Pid)) continue;
                var label = w.Lm ? Label(folders, w.Folder, true) : Label(folders, w.Folder, false, Shown(w.Folder));
                _seen[p.Pid] = (label, p.Path);
                _probe.Track(p.Pid);
            }
        foreach (var (pid, info) in _seen.Where(kv => !now.Contains(kv.Key)).ToList())
        {
            _seen.Remove(pid);
            var at = _utcNow();
            var code = _probe.ExitCode(pid);
            // first, so the seat is free at once (the crash lookup below can take a few seconds)
            var isLm = string.Equals(Path.GetFileName(info.Path), LmExe, StringComparison.OrdinalIgnoreCase);
            try { Exited?.Invoke(Path.GetDirectoryName(info.Path) ?? "", isLm); } catch (Exception) { /* never break the watcher */ }
            var mine = ClientEnded.Take(pid, at);
            uint? crash = null;
            // A process the Client ended itself never gets a crash lookup: its 0xFFFFFFFF is ours, not the game's.
            if (mine != ClientEnded.How.Ended && (code is null or not 0)) { try { crash = await _probe.CrashCodeAsync(pid, info.Path, at, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { } }
            // A force-end can race with the crash lookup after a close request. Prefer the later force-end mark.
            if (ClientEnded.Take(pid, _utcNow()) is { } later) mine = later;
            Report(info.Label, at, code, crash, mine);
            var folder = Path.GetDirectoryName(info.Path) ?? "";
            // [2026-12-06] A cab that left with a non-zero code (or a crash or freeze): add what its hook log and live file said last.
            if (!isLm && mine is null && (crash is not null || code is { } nz && nz != 0))
                foreach (var line in HookExitContext.Lines(folder)) _log.Info("cabs", $"{info.Label}: {line}");
            // [2026-12-16 load exit] after the crash lookup, so a crash is not labeled as the process being ended
            if (!isLm)
                try { Stopped?.Invoke(new CabStop(folder, code, crash, mine is not null, at)); } catch (Exception) { /* never break the watcher */ }
        }
    }

    private void Report(string label, DateTime atUtc, int? code, uint? crash, ClientEnded.How? mine = null)
    {
        var when = TimeZoneInfo.ConvertTimeFromUtc(atUtc, _tz).ToString("h:mm tt", CultureInfo.InvariantCulture);
        var shown = crash is { } c ? "0x" + c.ToString("X8", CultureInfo.InvariantCulture) : code is { } x ? Code(x) : null;
        // [2026-12-06] Windows closed it because it stopped responding (event 1002 or exit code 0xCFFFFFFF): a freeze, not a crash.
        var hung = crash == HangExitCode || (crash is null && code is { } h && unchecked((uint)h) == HangExitCode);
        // [2026-11-22] Stops the Client did itself (Stop, Stop all, seat change, LM stop) are not crashes.
        if (mine == ClientEnded.How.Ended) { _log.Info("cabs", $"{label} was ended by the Client at {when} (it didn't close in time)."); return; }
        if (mine == ClientEnded.How.AskedToClose)
        {
            if (hung) _log.Warn("cabs", $"{label} stopped responding while the Client was closing it at {when}.");
            else if (crash is not null) _log.Warn("cabs", $"{label} crashed while the Client was closing it at {when}, exit code {shown}.");
            else _log.Info("cabs", $"{label} was closed by the Client at {when}" + (code is { } e && e != 0 ? $" (exit code {Code(e)})." : "."));
            return;
        }
        if (hung) { _log.Error("cabs", $"{label} stopped responding and Windows closed it at {when}."); return; }
        var isCrash = crash is not null || code is { } k && unchecked((uint)k) >= 0xC0000000u;
        if (isCrash) _log.Error("cabs", $"{label} crashed at {when}, exit code {shown}.");
        else if (code is { } n && n != 0) _log.Error("cabs", $"{label} exited unexpectedly at {when}, exit code {shown}.");
        else if (code is 0) _log.Info("cabs", $"{label} closed at {when}.");
        else _log.Info("cabs", $"{label} closed at {when} (exit code unknown).");
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
        _cts.Dispose();
    }
}

/// <summary>Real OS probe. Windows: keeps a process handle to read the exit code; reads events 1000 (crash) and 1002 (hang) with wevtutil.</summary>
public sealed class OsProcessProbe : IProcessProbe
{
    private readonly Dictionary<int, Process> _handles = new();

    public IEnumerable<WatchedProc> Running(string exeName)
    {
        // Same exact-path scan as the busy guard (CabRunningCheck.RunningExePaths): EXVS2IB_V29 vs EXVS2IB_V29_P2 stay distinct.
        foreach (var e in CabRunningCheck.RunningExes(n => string.Equals(n, exeName, StringComparison.OrdinalIgnoreCase)))
            if (e.Path is not null) yield return new WatchedProc(e.Pid, e.Path);
    }

    public void Track(int pid)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { var p = Process.GetProcessById(pid); _ = p.Handle; lock (_handles) _handles[pid] = p; } catch { }
    }

    public int? ExitCode(int pid)
    {
        Process? p;
        lock (_handles) { if (!_handles.Remove(pid, out p)) return null; }
        using (p)
        {
            try { return p.WaitForExit(500) ? p.ExitCode : null; } catch { return null; }
        }
    }

    public async Task<uint?> CrashCodeAsync(int pid, string exePath, DateTime exitedUtc, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;
        // Windows writes the record a moment after the process ends.
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
            var text = await RunAsync("wevtutil", "qe Application /q:\"*[System[((Provider[@Name='Application Error'] and EventID=1000) or (Provider[@Name='Application Hang'] and EventID=1002)) and TimeCreated[timediff(@SystemTime) <= 300000]]]\" /f:text /rd:true /c:10", ct);
            if (text is not null && AppErrorParser.Find(text, pid, exePath) is { } code) return code;
        }
        return null;
    }

    private static async Task<string?> RunAsync(string file, string args, CancellationToken ct)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true });
            if (p is null) return null;
            var read = p.StandardOutput.ReadToEndAsync(ct);
            using var to = CancellationTokenSource.CreateLinkedTokenSource(ct); to.CancelAfter(TimeSpan.FromSeconds(10));
            await p.WaitForExitAsync(to.Token);
            return await read;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return null; }
    }
}

/// <summary>Reads only the exception code from Application Error (event 1000) text, matched by process id and exe path.
/// An Application Hang (event 1002) record for that process gives <see cref="CabWatch.HangExitCode"/>.</summary>
public static partial class AppErrorParser
{
    [GeneratedRegex(@"Exception code:\s*0x([0-9a-fA-F]{1,8})")] private static partial Regex CodeRx();
    [GeneratedRegex(@"Faulting process id:\s*0x([0-9a-fA-F]+)")] private static partial Regex PidRx();
    [GeneratedRegex(@"Faulting application path:\s*(.+)")] private static partial Regex PathRx();
    // Application Hang (1002): "Process ID: 1a2c" (hex, no 0x) and "Application Path: C:\...".
    [GeneratedRegex(@"(?<![A-Za-z])Process ID:\s*(?:0x)?([0-9a-fA-F]+)")] private static partial Regex HangPidRx();
    [GeneratedRegex(@"(?<![A-Za-z])Application Path:\s*(.+)")] private static partial Regex HangPathRx();
    [GeneratedRegex(@"Event ID:\s*1002\b|Source:\s*Application Hang")] private static partial Regex HangRx();

    public static uint? Find(string text, int pid, string exePath)
    {
        foreach (var block in text.Split("Event[", StringSplitOptions.RemoveEmptyEntries))
        {
            if (HangRx().IsMatch(block))
            {
                var hp = HangPidRx().Match(block);
                if (!hp.Success || !int.TryParse(hp.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hid) || hid != pid) continue;
                var hpath = HangPathRx().Match(block);
                if (hpath.Success && !ExactExeRunningCheck.SameExe(hpath.Groups[1].Value.Trim(), exePath)) continue;
                return CabWatch.HangExitCode;
            }
            var p = PidRx().Match(block);
            if (!p.Success || !int.TryParse(p.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) || id != pid) continue;
            var path = PathRx().Match(block);
            if (path.Success && !ExactExeRunningCheck.SameExe(path.Groups[1].Value.Trim(), exePath)) continue;
            var c = CodeRx().Match(block);
            if (c.Success && uint.TryParse(c.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)) return code;
        }
        return null;
    }
}

/// <summary>
/// [2026-12-06] What to add to the log when a cab leaves with a non-zero code: the last few lines of the hook log from its latest
/// run, and the game phase from xinput-hook-live.json. Read-only; short lines only; nothing from the card or the network.
/// </summary>
public static class HookExitContext
{
    public const int MaxLines = 5, MaxLineChars = 160;
    private const int TailBytes = 16 * 1024;

    /// <summary>Plain log lines for this cab folder, or none when the cab has no hook log.</summary>
    public static IReadOnlyList<string> Lines(string folder)
    {
        var res = new List<string>();
        try
        {
            var log = Path.Combine(folder, "xinput-hook.log");
            if (File.Exists(log))
            {
                var tail = TailLines(log);
                if (tail.Count > 0) res.Add("last hook log lines: " + string.Join(" | ", tail));
            }
            var live = Path.Combine(folder, "xinput-hook-live.json");
            if (File.Exists(live) && Phase(File.ReadAllText(live)) is { } ph) res.Add("game phase when it stopped: " + PhaseName(ph));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return res;
    }

    /// <summary>The last non-empty lines of the hook log's latest run (after its newest "xinput-hook ... pid N" header), each cut short.</summary>
    public static List<string> TailLines(string path)
    {
        string text;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var start = Math.Max(0, fs.Length - TailBytes);
            fs.Seek(start, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, System.Text.Encoding.UTF8);
            text = sr.ReadToEnd();
            if (start > 0) { var nl = text.IndexOf('\n'); if (nl >= 0) text = text[(nl + 1)..]; }
        }
        var all = text.Split('\n').Select(l => l.Trim('\r', ' ', '\t')).Where(l => l.Length > 0).ToList();
        var hdr = all.FindLastIndex(l => Regex.IsMatch(l, @"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d xinput-hook .* pid \d+$"));
        if (hdr >= 0) all = all.GetRange(hdr, all.Count - hdr);
        return all.Skip(Math.Max(0, all.Count - MaxLines)).Select(l => l.Length > MaxLineChars ? l[..MaxLineChars] + "…" : l).ToList();
    }

    public static int? Phase(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && doc.RootElement.TryGetProperty("phase", out var p) && p.TryGetInt32(out var v) ? v : null;
    }

    /// <summary>[2026-12-16 load exit] Phase and the time the hook wrote it. Null when the file has no phase or no timestamp,
    /// so a leftover file cannot be treated as the phase at the moment the process ended.</summary>
    public readonly record struct PhaseAt(int Phase, DateTimeOffset At);

    public static PhaseAt? ReadPhase(string folder)
    {
        try
        {
            var live = Path.Combine(folder, "xinput-hook-live.json");
            if (!File.Exists(live)) return null;
            return ParsePhase(File.ReadAllText(live));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    public static PhaseAt? ParsePhase(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        if (!root.TryGetProperty("v", out var ver) || !ver.TryGetInt32(out var v) || v != 1) return null;
        if (!root.TryGetProperty("phase", out var phase) || !phase.TryGetInt32(out var n)) return null;
        if (!root.TryGetProperty("ts", out var ts) || !ts.TryGetInt64(out var unix) || unix <= 0) return null;
        return new PhaseAt(n, DateTimeOffset.FromUnixTimeMilliseconds(unix));
    }

    public static string PhaseName(int phase) => phase switch
    {
        0 => "0 (menus or searching)",
        2 or 3 => phase.ToString(CultureInfo.InvariantCulture) + " (versus screen)",
        4 => "4 (in battle)",
        >= 5 and <= 7 => phase.ToString(CultureInfo.InvariantCulture) + " (result screen)",
        _ => phase.ToString(CultureInfo.InvariantCulture),
    };
}
