using System.Security.Cryptography;
using System.Text.Json;

namespace Exvs2.CardServer.Local.Update;

/// <summary>
/// [2026-12-04] Keeps a Client update from leaving a broken program folder.
/// <list type="bullet">
/// <item>Start check: after an install, <c>data/updates/start-check.json</c> names the new version. The old process stays a few
/// seconds as a watcher; the new process removes the file once it is up (<see cref="ConfirmStarted"/>). If the new process ends
/// before that, <see cref="RestoreAfterFailedStart"/> puts the files from <c>previous/</c> back and the old version starts again.</item>
/// <item>Interrupted swap: <see cref="Updater"/> writes <c>previous.new/swap.json</c> (file names and the new files' SHA-256) before it
/// moves anything. If the program is stopped part way, <see cref="RepairInterruptedSwap"/> finishes the swap on the next start when
/// every new file is already in place, and otherwise puts the old files back.</item>
/// </list>
/// Only program files are moved (<see cref="Updater.IsProgramFile"/>): never settings, cards, databases or game folders.
/// </summary>
public static class UpdateRecovery
{
    public const string StartCheckFile = "start-check.json";
    public const string NoteFile = "restore-note.json";
    public const string JournalFile = "swap.json";
    public const string FailedDir = "previous.failed";
    /// <summary>Environment variable a watched relaunch carries: the watcher's process id (the new process then doesn't wait for it to exit).</summary>
    public const string WatcherEnv = "EXVS2_UPDATE_WATCHER";

    public sealed record StartCheck(string To, string From, DateTimeOffset At);
    public sealed record Journal(string From, string[] Names, Dictionary<string, string> Sha);

    static string Work(string dataDir) => Path.Combine(dataDir, "updates");

    // ---- start check -------------------------------------------------------------------------------------------------

    public static void WriteStartCheck(string dataDir, string to, string from)
    {
        Directory.CreateDirectory(Work(dataDir));
        File.WriteAllText(Path.Combine(Work(dataDir), StartCheckFile), JsonSerializer.Serialize(new StartCheck(to, from, DateTimeOffset.Now)));
    }

    public static StartCheck? ReadStartCheck(string dataDir)
    {
        try
        {
            var f = Path.Combine(Work(dataDir), StartCheckFile);
            return File.Exists(f) ? JsonSerializer.Deserialize<StartCheck>(File.ReadAllText(f)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The new process is up: remove the start check. Returns the version it was waiting for, or null when there was none.</summary>
    public static string? ConfirmStarted(string dataDir)
    {
        var c = ReadStartCheck(dataDir);
        try { File.Delete(Path.Combine(Work(dataDir), StartCheckFile)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return c?.To;
    }

    public enum WatchOutcome { Started, NotStarted, StillStarting, NoCheck }

    /// <summary>
    /// Waits until the new process confirms its start (the check file is gone), ends without confirming, or the time runs out.
    /// A process that is still running when the time is up is left alone.
    /// </summary>
    public static WatchOutcome WaitForStart(string dataDir, Func<bool> exited, TimeSpan timeout, TimeSpan? poll = null)
    {
        if (ReadStartCheck(dataDir) is null) return WatchOutcome.NoCheck;
        var until = DateTime.UtcNow + timeout;
        var step = poll ?? TimeSpan.FromMilliseconds(500);
        while (true)
        {
            if (!File.Exists(Path.Combine(Work(dataDir), StartCheckFile))) return WatchOutcome.Started;
            if (exited())
            {
                // it may have confirmed just before it ended
                return File.Exists(Path.Combine(Work(dataDir), StartCheckFile)) ? WatchOutcome.NotStarted : WatchOutcome.Started;
            }
            if (DateTime.UtcNow >= until) return WatchOutcome.StillStarting;
            Thread.Sleep(step);
        }
    }

    /// <summary>
    /// The new version didn't start: move its program files to <c>previous.failed/</c>, put <c>previous/</c> back, skip that version
    /// for automatic installs and leave a note the next start shows. Null when done, else why not (nothing is changed then).
    /// </summary>
    public static string? RestoreAfterFailedStart(string appDir, string dataDir)
    {
        var check = ReadStartCheck(dataDir);
        var prev = Path.Combine(appDir, Updater.PreviousDir);
        var verFile = Path.Combine(prev, "version.txt");
        if (!Directory.Exists(prev) || !File.Exists(verFile)) return "There is no earlier version to put back.";
        var oldVersion = File.ReadAllText(verFile).Trim();
        var olds = Directory.GetFiles(prev).Select(Path.GetFileName).Cast<string>().Where(Updater.IsProgramFile).ToList();
        if (olds.Count == 0) return "The earlier version's files are missing.";
        var failed = Path.Combine(appDir, FailedDir);
        try { if (Directory.Exists(failed)) Directory.Delete(failed, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Directory.CreateDirectory(failed);
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var n in Directory.GetFiles(appDir).Select(Path.GetFileName).Cast<string>().Where(Updater.IsProgramFile))
                Retry(() => File.Move(Path.Combine(appDir, n), Path.Combine(failed, n), true), () => moved.Add((Path.Combine(appDir, n), Path.Combine(failed, n))));
            foreach (var n in olds)
                Retry(() => File.Move(Path.Combine(prev, n), Path.Combine(appDir, n)), () => moved.Add((Path.Combine(prev, n), Path.Combine(appDir, n))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            for (int i = moved.Count - 1; i >= 0; i--) { try { File.Move(moved[i].To, moved[i].From, true); } catch { } }
            return "The earlier version couldn't be put back (" + ex.Message + ").";
        }
        try { Directory.Delete(prev, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            Directory.CreateDirectory(Work(dataDir));
            if (check?.To is { Length: > 0 } bad) File.WriteAllText(Path.Combine(Work(dataDir), "skip.txt"), bad);
            File.Delete(Path.Combine(Work(dataDir), "ready.json"));
            File.Delete(Path.Combine(Work(dataDir), StartCheckFile));
            var text = $"Version {check?.To ?? "the new version"} didn't start, so version {oldVersion} was put back. It won't be installed again automatically; a newer version will.";
            File.WriteAllText(Path.Combine(Work(dataDir), NoteFile), JsonSerializer.Serialize(new { text, at = DateTimeOffset.Now }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>The note a restore left for the next start (read once, then removed). Null when there is none.</summary>
    public static string? TakeNote(string dataDir)
    {
        var f = Path.Combine(Work(dataDir), NoteFile);
        try
        {
            if (!File.Exists(f)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            var text = doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() : null;
            File.Delete(f);
            return text;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { try { File.Delete(f); } catch { } return null; }
    }

    /// <summary>Runs a file or folder operation, retrying for about 3 s: a program that just ended (or a virus scanner looking
    /// at a new exe) can hold a file for a moment on Windows. The last failure is thrown.</summary>
    public static void Retry(Action move, Action? done = null)
    {
        for (int i = 0; ; i++)
        {
            try { move(); done?.Invoke(); return; }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && i < RetryCount) { Thread.Sleep(RetryDelay); }
        }
    }

    public static int RetryCount { get; set; } = 10;
    public static TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(300);

    // ---- interrupted swap ----------------------------------------------------------------------------------------------

    public static string Sha(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
    }

    public static void WriteJournal(string fresh, Journal j) => File.WriteAllText(Path.Combine(fresh, JournalFile), JsonSerializer.Serialize(j));

    /// <summary>
    /// A swap that was stopped part way leaves <c>previous.new/</c>. When every new file is already in place, the swap is finished
    /// (old files become <c>previous/</c>); otherwise each old file is put back. The running program's own file is never replaced.
    /// Returns a plain sentence for the log, or null when there was nothing to repair.
    /// </summary>
    public static string? RepairInterruptedSwap(string appDir, string? dataDir = null, string? runningExe = null)
    {
        var fresh = Path.Combine(appDir, Updater.PreviousDir + ".new");
        if (!Directory.Exists(fresh)) return null;
        var prev = Path.Combine(appDir, Updater.PreviousDir);
        runningExe = runningExe is null ? null : Path.GetFullPath(runningExe);
        Journal? j = null;
        try { var jf = Path.Combine(fresh, JournalFile); if (File.Exists(jf)) j = JsonSerializer.Deserialize<Journal>(File.ReadAllText(jf)); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        var olds = Directory.GetFiles(fresh).Select(Path.GetFileName).Cast<string>().Where(Updater.IsProgramFile).ToList();
        var verFile = Path.Combine(fresh, "version.txt");

        if (j is null && !File.Exists(verFile))
            return TidyLeftover(appDir, fresh, olds, runningExe);

        bool finished;
        if (j is not null)
            finished = j.Names.Length > 0 && j.Names.All(n => File.Exists(Path.Combine(appDir, n)) && j.Sha.TryGetValue(n, out var want) && SafeSha(Path.Combine(appDir, n)) == want);
        else
            finished = File.Exists(verFile);   // a swap without a journal had written version.txt only after every file was in

        try
        {
            if (finished)
            {
                if (!File.Exists(verFile)) File.WriteAllText(verFile, j?.From ?? "");
                try { File.Delete(Path.Combine(fresh, JournalFile)); } catch (IOException) { }
                if (Directory.Exists(prev)) Retry(() => Directory.Delete(prev, true));
                Retry(() => Directory.Move(fresh, prev));
                ClearReady(dataDir);
                return "An update was stopped part way after every new file was in place; it was finished.";
            }
            var skipped = new List<string>();
            foreach (var n in olds)
            {
                var dst = Path.Combine(appDir, n);
                if (runningExe is not null && string.Equals(Path.GetFullPath(dst), runningExe, StringComparison.OrdinalIgnoreCase) && File.Exists(dst)) { skipped.Add(n); continue; }
                Retry(() => File.Move(Path.Combine(fresh, n), dst, true));
            }
            if (skipped.Count > 0)
                return "An update was stopped part way. The earlier files were put back except " + string.Join(", ", skipped) + ", which is running now; close the Client and start it again.";
            Retry(() => Directory.Delete(fresh, true));
            ClearReady(dataDir);
            return "An update was stopped part way, so the earlier version's files were put back. Check for updates to try again.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "An update was stopped part way and couldn't be repaired (" + ex.Message + "). Get a fresh copy of the Client.";
        }
    }

    /// <summary>
    /// previous.new with no journal and no version.txt: left by an earlier build whose in-place install failed part way (the folder
    /// can then hold only some of the earlier files). Which version is complete can't be told, so nothing in the program folder is
    /// replaced: only files it is missing are put back, and whatever is left is moved aside to previous.failed.
    /// </summary>
    static string TidyLeftover(string appDir, string fresh, List<string> olds, string? runningExe)
    {
        try
        {
            var putBack = new List<string>();
            foreach (var n in olds)
            {
                var dst = Path.Combine(appDir, n);
                if (File.Exists(dst)) continue;
                if (runningExe is not null && string.Equals(Path.GetFullPath(dst), runningExe, StringComparison.OrdinalIgnoreCase)) continue;
                Retry(() => File.Move(Path.Combine(fresh, n), dst));
                putBack.Add(n);
            }
            var failed = Path.Combine(appDir, FailedDir);
            if (Directory.Exists(failed)) Retry(() => Directory.Delete(failed, true));
            if (Directory.EnumerateFileSystemEntries(fresh).Any()) Retry(() => Directory.Move(fresh, failed));
            else Retry(() => Directory.Delete(fresh, true));
            return putBack.Count > 0
                ? "An earlier update attempt left files behind. Missing program files were put back (" + string.Join(", ", putBack) + ") and the rest were moved to " + FailedDir + "."
                : "An earlier update attempt left files behind; they were moved to " + FailedDir + ". The program files in use were not changed.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "An earlier update attempt left files behind that are still in use (" + ex.Message + "). Close every Client and start it again.";
        }
    }

    static string? SafeSha(string path) { try { return Sha(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } }

    static void ClearReady(string? dataDir)
    {
        if (dataDir is null) return;
        try { File.Delete(Path.Combine(Work(dataDir), "ready.json")); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
