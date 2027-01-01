using System.Security.Cryptography;
using System.Text.Json;

namespace Exvs2.CardServer.Local.Update;

/// <summary>
/// [2026-12-04] Installs (or goes back) from outside the running Client. Windows won't move or delete a folder that holds the
/// running program, so swapping files from inside the Client failed with "access denied" part way. Now the Client only checks
/// the download and writes a plan (<c>data/updates/pending.json</c>); it starts the update helper (a copy of itself under
/// <c>data/updates/helper-*</c>) and closes. The helper waits for it to exit, runs <see cref="Apply"/> (journaled swap), then
/// starts the Client again and watches its start (<see cref="UpdateRecovery"/>).
/// </summary>
public static class UpdateApply
{
    public const string PlanFile = "pending.json";
    public const string LogFile = "update-helper.log";
    public const string HelperPrefix = "helper-";
    public const string KindInstall = "install";
    public const string KindGoBack = "go-back";

    public sealed record Plan(string Kind, string Version, string From, DateTimeOffset At);

    static string Work(string dataDir) => Path.Combine(dataDir, "updates");

    public static void WritePlan(string dataDir, Plan p)
    {
        Directory.CreateDirectory(Work(dataDir));
        var f = Path.Combine(Work(dataDir), PlanFile);
        File.WriteAllText(f + ".tmp", JsonSerializer.Serialize(p));
        File.Move(f + ".tmp", f, true);
    }

    public static Plan? ReadPlan(string dataDir)
    {
        try
        {
            var f = Path.Combine(Work(dataDir), PlanFile);
            return File.Exists(f) ? JsonSerializer.Deserialize<Plan>(File.ReadAllText(f)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public static void ClearPlan(string dataDir)
    {
        try { File.Delete(Path.Combine(Work(dataDir), PlanFile)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A plain sentence the next Client start shows once (Updates page and Logs).</summary>
    public static void Note(string dataDir, string text)
    {
        try
        {
            Directory.CreateDirectory(Work(dataDir));
            File.WriteAllText(Path.Combine(Work(dataDir), UpdateRecovery.NoteFile), JsonSerializer.Serialize(new { text, at = DateTimeOffset.Now }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The helper has no window or log feed: it appends plain lines to <c>data/updates/update-helper.log</c>.</summary>
    public static void Log(string dataDir, string line)
    {
        try
        {
            Directory.CreateDirectory(Work(dataDir));
            File.AppendAllText(Path.Combine(Work(dataDir), LogFile), $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {line}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Carries out the waiting plan. Call it only while no Client runs from <paramref name="appDir"/> (the helper does, after the
    /// Client exits). Null when done (start the Client), else a plain one-line reason; the program folder is then unchanged.
    /// The plan is removed either way, so it never runs twice.
    /// </summary>
    public static string? Apply(string appDir, string dataDir, string? runningExe = null)
    {
        var plan = ReadPlan(dataDir);
        if (plan is null) return "There was no update waiting to be installed.";
        try
        {
            return plan.Kind == KindGoBack ? GoBack(appDir, dataDir, plan, runningExe) : Install(appDir, dataDir, plan, runningExe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "The update couldn't be installed (" + ex.Message + ").";
        }
        finally { ClearPlan(dataDir); }
    }

    static string? Install(string appDir, string dataDir, Plan plan, string? runningExe)
    {
        var work = Work(dataDir);
        if (!AppVersion.TryParse(plan.Version, out _))
            return "The downloaded update is missing, so nothing was installed. Check for updates again.";
        var staged = Path.GetFullPath(Path.Combine(work, plan.Version, "staged"));
        var workFull = Path.GetFullPath(work);
        if (!staged.StartsWith(workFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !staged.StartsWith(workFull + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return "The downloaded update is missing, so nothing was installed. Check for updates again.";
        if (!Directory.Exists(staged)) return "The downloaded update is missing, so nothing was installed. Check for updates again.";
        if (!ReadyVersionMatches(work, plan.Version))
            return "The downloaded update is missing, so nothing was installed. Check for updates again.";
        if (VerifiedMaterialBad(work) is { } badSig)
            return "The downloaded update's signature couldn't be checked again (" + badSig + "), so nothing was installed.";
        if (StagedFilesChanged(work, staged) is { } changed)
        {
            try { File.Delete(Path.Combine(work, "ready.json")); Directory.Delete(Path.Combine(work, plan.Version), true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return "The downloaded update was changed after it was checked (" + changed + "), so it was discarded. Check for updates again.";
        }
        var err = Swap(appDir, dataDir, staged, plan.From, keepIncoming: false, runningExe);
        if (err is not null) return err;
        PlaceNativeShim(appDir, staged);
        try { File.Delete(Path.Combine(work, "ready.json")); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try { Directory.Delete(Path.Combine(work, plan.Version), true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        UpdateRecovery.WriteStartCheck(dataDir, plan.Version, plan.From);
        Log(dataDir, $"installed {plan.Version} (earlier version {plan.From} kept in previous)");
        return null;
    }

    static void PlaceNativeShim(string appDir, string staged)
    {
        var src = Path.Combine(staged, "native", "libexvs2reuse.so");
        if (!File.Exists(src)) return;
        try
        {
            var destDir = Path.Combine(appDir, "native");
            Directory.CreateDirectory(destDir);
            File.Copy(src, Path.Combine(destDir, "libexvs2reuse.so"), true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static string? GoBack(string appDir, string dataDir, Plan plan, string? runningExe)
    {
        var prev = Path.Combine(appDir, Updater.PreviousDir);
        var verFile = Path.Combine(prev, "version.txt");
        if (!Directory.Exists(prev) || !File.Exists(verFile)) return "There is no earlier version to go back to.";
        var pv = File.ReadAllText(verFile).Trim();
        if (PreviousHashesChanged(prev) is { } badPrev)
            return "The earlier version's files couldn't be checked (" + badPrev + "), so nothing was changed.";
        // same folder (same volume) as the program, so the folder rename can't cross drives
        var hold = Path.Combine(appDir, Updater.PreviousDir + ".back");
        if (Directory.Exists(hold)) UpdateRecovery.Retry(() => Directory.Delete(hold, true));
        UpdateRecovery.Retry(() => Directory.Move(prev, hold));
        File.Delete(Path.Combine(hold, "version.txt"));
        var err = Swap(appDir, dataDir, hold, plan.From, keepIncoming: false, runningExe);
        if (err is not null)
        {
            try { if (!Directory.Exists(prev)) { Directory.Move(hold, prev); File.WriteAllText(verFile, pv); } } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return err;
        }
        try { Directory.Delete(hold, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var work = Work(dataDir);
        try { Directory.CreateDirectory(work); File.WriteAllText(Path.Combine(work, "skip.txt"), plan.From); File.Delete(Path.Combine(work, "ready.json")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Note(dataDir, $"Went back to version {pv}. Version {plan.From} won't be installed again automatically; a newer version will.");
        Log(dataDir, $"went back to {pv} (from {plan.From})");
        return null;
    }

    /// <summary>Null when every staged file still has the SHA-256 recorded at download; else the first name that differs.
    /// A missing or incomplete ready.json is treated as changed, so install fails closed.</summary>
    public static string? StagedFilesChanged(string work, string staged)
    {
        try
        {
            var f = Path.Combine(work, "ready.json");
            if (!File.Exists(f)) return "ready.json";
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            if (!doc.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object) return "ready.json";
            var want = files.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
            var have = Directory.GetFiles(staged).Select(Path.GetFileName).Cast<string>().ToHashSet();
            var shim = Path.Combine(staged, "native", "libexvs2reuse.so");
            if (File.Exists(shim)) have.Add("native/libexvs2reuse.so");
            foreach (var n in have) if (!want.ContainsKey(n)) return n;
            foreach (var (n, sha) in want)
            {
                var path = n.Contains('/') || n.Contains('\\') ? Path.Combine(staged, n.Replace('/', Path.DirectorySeparatorChar)) : Path.Combine(staged, n);
                if (!File.Exists(path) || UpdateRecovery.Sha(path) != sha) return n;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return "unreadable"; }
    }

    /// <summary>
    /// Move app files → previous/, incoming → app. Any failure puts every file back. A journal (names + the new files' SHA-256) is
    /// written into previous.new/ first and files are swapped one name at a time, so a stop part way can be finished or undone on
    /// the next start (<see cref="UpdateRecovery.RepairInterruptedSwap"/>). Each move retries for a few seconds, because a program
    /// that just closed (or a virus scanner looking at a new exe) can hold a file for a moment.
    /// </summary>
    public static string? Swap(string appDir, string? dataDir, string incoming, string currentVersion, bool keepIncoming, string? runningExe = null)
    {
        appDir = Path.GetFullPath(appDir);
        if (UpdateRecovery.RepairInterruptedSwap(appDir, dataDir, runningExe) is { } fixedNote && dataDir is not null) Log(dataDir, fixedNote);
        var prev = Path.Combine(appDir, Updater.PreviousDir);
        var fresh = prev + ".new";
        if (Directory.Exists(fresh))
            return "Files from an earlier update are still in use in the program folder, so nothing was changed. Close every Client and try again.";
        var running = Path.GetFileName(runningExe ?? "");
        var names = Directory.GetFiles(incoming).Select(Path.GetFileName).Where(n => n is not null && Updater.IsProgramFile(n)).Cast<string>()
            .OrderBy(n => n.Equals(running, StringComparison.OrdinalIgnoreCase) ? 2 : (n.StartsWith("exvs2-client", StringComparison.Ordinal) || n.StartsWith("exvs2-card-server", StringComparison.Ordinal)) && !n.EndsWith(".json", StringComparison.Ordinal) ? 1 : 0)
            .ThenBy(n => n, StringComparer.Ordinal).ToList();
        if (names.Count == 0) return "The update has no program files.";
        Directory.CreateDirectory(fresh);
        var moved = new List<(string From, string To)>();
        void Move(string from, string to) => UpdateRecovery.Retry(() => File.Move(from, to), () => moved.Add((from, to)));
        try
        {
            UpdateRecovery.WriteJournal(fresh, new UpdateRecovery.Journal(currentVersion, names.ToArray(), names.ToDictionary(n => n, n => UpdateRecovery.Sha(Path.Combine(incoming, n)))));
            // old program files the update doesn't carry go first, so the folder ends with exactly the new set
            foreach (var n in Directory.GetFiles(appDir).Select(Path.GetFileName).Cast<string>().Where(Updater.IsProgramFile).Where(n => !names.Contains(n)))
                Move(Path.Combine(appDir, n), Path.Combine(fresh, n));
            foreach (var n in names)
            {
                var dst = Path.Combine(appDir, n);
                if (File.Exists(dst)) Move(dst, Path.Combine(fresh, n));
                if (keepIncoming) UpdateRecovery.Retry(() => File.Copy(Path.Combine(incoming, n), dst), () => moved.Add((Path.Combine(incoming, n), dst)));
                else Move(Path.Combine(incoming, n), dst);
            }
            File.WriteAllText(Path.Combine(fresh, "version.txt"), currentVersion);
            WritePreviousHashes(fresh);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            for (int i = moved.Count - 1; i >= 0; i--) { try { File.Move(moved[i].To, moved[i].From, true); } catch (Exception) { } }
            try { Directory.Delete(fresh, true); } catch (Exception) { }
            return "The program files couldn't be replaced (" + ex.Message + "). Nothing was changed.";
        }
        // Every new file is in. Make previous.new the new previous/; if that fails, the journal stays and the next start finishes it.
        try
        {
            if (Directory.Exists(prev)) UpdateRecovery.Retry(() => Directory.Delete(prev, true));
            UpdateRecovery.Retry(() => Directory.Move(fresh, prev));
            try { File.Delete(Path.Combine(prev, UpdateRecovery.JournalFile)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (dataDir is not null) Log(dataDir, "the new files are in place; the earlier version's folder will be tidied on the next start (" + ex.Message + ")");
        }
        return null;
    }

    static bool ReadyVersionMatches(string work, string planVersion)
    {
        try
        {
            var f = Path.Combine(work, "ready.json");
            if (!File.Exists(f)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            var v = doc.RootElement.TryGetProperty("version", out var e) ? e.GetString() : null;
            return v == planVersion;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return false; }
    }

    static string? VerifiedMaterialBad(string work)
    {
        try
        {
            var sumsPath = Path.Combine(work, "verified.sums");
            var sigPath = Path.Combine(work, "verified.sig");
            if (File.Exists(sumsPath) && File.Exists(sigPath))
            {
                var keysPath = Path.Combine(work, "verified.keys");
                IEnumerable<string>? keys = File.Exists(keysPath) ? File.ReadAllLines(keysPath) : null;
                return UpdateSignature.Verify(File.ReadAllBytes(sumsPath), File.ReadAllText(sigPath), keys) ? null : "signature";
            }
            var msha = Path.Combine(work, "verified.manifest.sha");
            var mbody = Path.Combine(work, "verified.manifest");
            var msig = Path.Combine(work, "verified.manifest.sig");
            if (!File.Exists(msha) || !File.Exists(mbody) || !File.Exists(msig)) return "signature";
            IEnumerable<string>? manifestKeys = File.Exists(Path.Combine(work, "verified.keys")) ? File.ReadAllLines(Path.Combine(work, "verified.keys")) : null;
            return ReleaseManifest.Read(File.ReadAllBytes(mbody), File.ReadAllText(msig), manifestKeys) is null ? "signature" : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "unreadable"; }
    }

    static void WritePreviousHashes(string prev)
    {
        try
        {
            var map = Directory.GetFiles(prev).Where(f => Updater.IsProgramFile(Path.GetFileName(f)))
                .ToDictionary(f => Path.GetFileName(f)!, UpdateRecovery.Sha);
            File.WriteAllText(Path.Combine(prev, "files.sha256"), JsonSerializer.Serialize(map));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static string? PreviousHashesChanged(string prev)
    {
        try
        {
            var f = Path.Combine(prev, "files.sha256");
            if (!File.Exists(f)) return "files.sha256";
            var want = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(f)) ?? new();
            foreach (var (n, sha) in want)
            {
                var p = Path.Combine(prev, n);
                if (!File.Exists(p) || UpdateRecovery.Sha(p) != sha) return n;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return "unreadable"; }
    }
}
