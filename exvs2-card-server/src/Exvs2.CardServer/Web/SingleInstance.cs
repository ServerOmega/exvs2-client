using System.Diagnostics;
using System.Globalization;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19] Item 25: one Client per data folder, based on a lock the OS holds, not on a file existing.
///
/// - data/client.lock is opened with FileShare.None. The OS frees that handle when the process ends (even on a crash),
///   so a leftover client.lock file from an earlier run never blocks a start: it is simply opened again.
/// - data/client.instance says which process holds it (pid, start time) and whether it's "running" or "closing".
///   Exit marks it closing first, so a relaunch while the old copy is still shutting down (it can take a few seconds to
///   stop the card server and LM) waits for it instead of saying "already running".
/// - A holder whose process is gone is stale; the start retries briefly while the OS releases the handle.
/// - A second launch while one really runs drops data/client.show; the running copy sees it and shows its window.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string LockFile = "client.lock", InfoFile = "client.instance", ShowFile = "client.show";
    public enum Outcome { Acquired, AlreadyRunning }

    private readonly string _dir;
    private FileStream? _lock;
    private FileSystemWatcher? _watch;
    private Timer? _poll;
    private int _showing;

    /// <summary>Raised (on a worker thread) when another launch asks this copy to show its window.</summary>
    public event Action? ShowRequested;

    private SingleInstance(string dir, FileStream lockHandle) { _dir = dir; _lock = lockHandle; }

    /// <summary>
    /// Takes the lock. Waits up to <paramref name="waitForClosing"/> while the holder is closing (or already gone and
    /// the OS hasn't released it yet); returns null right away when another copy is running normally.
    /// </summary>
    public static SingleInstance? TryAcquire(string dataDir, out Outcome outcome, TimeSpan? waitForClosing = null, TimeSpan? retryEvery = null)
    {
        Directory.CreateDirectory(dataDir);
        var start = DateTime.UtcNow;
        var deadline = start + (waitForClosing ?? TimeSpan.FromSeconds(15));
        var shortDeadline = start + TimeSpan.FromSeconds(Math.Min(3, (deadline - start).TotalSeconds));
        var step = retryEvery ?? TimeSpan.FromMilliseconds(250);
        while (true)
        {
            try
            {
                var fs = new FileStream(Path.Combine(dataDir, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var me = new SingleInstance(dataDir, fs);
                me.WriteInfo("running");
                me.TryDelete(ShowFile);   // an old, unanswered request
                outcome = Outcome.Acquired;
                return me;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            var holder = ReadInfo(dataDir);
            var gone = holder is not null && !Alive(holder.Value.Pid, holder.Value.Started);
            var closing = holder?.State == "closing";
            if (!gone && !closing && holder is not null)
            {
                outcome = Outcome.AlreadyRunning;
                return null;
            }
            // closing, gone (OS still releasing), or no info yet (the other copy is starting up this instant)
            // waiting on a closing copy can take a while; an unknown or vanished holder only gets a short grace period
            if (DateTime.UtcNow >= (closing ? deadline : shortDeadline)) { outcome = Outcome.AlreadyRunning; return null; }
            Thread.Sleep(step);
        }
    }

    /// <summary>Asks the running copy to show its window. True when it picked the request up within <paramref name="wait"/>.</summary>
    public static bool RequestShow(string dataDir, TimeSpan? wait = null)
    {
        var file = Path.Combine(dataDir, ShowFile);
        try { File.WriteAllText(file, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        var until = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(3));
        while (DateTime.UtcNow < until)
        {
            if (!File.Exists(file)) return true;
            Thread.Sleep(100);
        }
        try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>Starts answering show requests from later launches.</summary>
    public void ListenForShow()
    {
        if (_watch is not null) return;
        try
        {
            _watch = new FileSystemWatcher(_dir, ShowFile) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
            _watch.Created += (_, _) => CheckShow();
            _watch.Changed += (_, _) => CheckShow();
            _watch.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException) { _watch = null; }
        _poll = new Timer(_ => CheckShow(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));   // in case the watcher misses one
    }

    private void CheckShow()
    {
        if (Interlocked.Exchange(ref _showing, 1) == 1) return;
        try
        {
            var file = Path.Combine(_dir, ShowFile);
            if (!File.Exists(file)) return;
            TryDelete(ShowFile);
            ShowRequested?.Invoke();
        }
        finally { Volatile.Write(ref _showing, 0); }
    }

    /// <summary>Exit started: a relaunch now waits for this copy to finish instead of saying it's already running.</summary>
    public void MarkClosing() { if (_lock is not null) WriteInfo("closing"); }

    /// <summary>Frees the lock (done during Exit, and on dispose).</summary>
    public void Release()
    {
        _poll?.Dispose(); _poll = null;
        _watch?.Dispose(); _watch = null;
        if (_lock is null) return;
        TryDelete(InfoFile);
        _lock.Dispose(); _lock = null;
    }

    public void Dispose() => Release();

    private void WriteInfo(string state)
    {
        using var p = Process.GetCurrentProcess();
        var started = SafeStart(p)?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? "";
        var tmp = Path.Combine(_dir, InfoFile + ".tmp");
        try
        {
            File.WriteAllText(tmp, $"{Environment.ProcessId}\n{started}\n{state}\n");
            File.Move(tmp, Path.Combine(_dir, InfoFile), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static (int Pid, DateTime? Started, string State)? ReadInfo(string dir)
    {
        try
        {
            var lines = File.ReadAllLines(Path.Combine(dir, InfoFile));
            if (lines.Length < 3 || !int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return null;
            DateTime? started = DateTime.TryParse(lines[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var s) ? s.ToUniversalTime() : null;
            return (pid, started, lines[2].Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The process is still there (same pid and, when known, the same start time, so a reused pid doesn't count).</summary>
    internal static bool Alive(int pid, DateTime? started)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            if (started is { } s && SafeStart(p) is { } actual && Math.Abs((actual.ToUniversalTime() - s).TotalSeconds) > 2) return false;
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    private static DateTime? SafeStart(Process p)
    {
        try { return p.StartTime; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }

    private void TryDelete(string name)
    {
        try { File.Delete(Path.Combine(_dir, name)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
