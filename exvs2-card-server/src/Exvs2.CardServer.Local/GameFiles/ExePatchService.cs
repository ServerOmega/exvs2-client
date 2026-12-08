using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Logging;

namespace Exvs2.CardServer.Local.GameFiles;

public sealed record ExePatchListItem(string Id, string Name, string Description, string Target, string OriginalSha256, int EditCount, bool IntegrityLocked, string SourceName);
public sealed record ExePatchFolderStatus(
    string Name, string Path, string State, string Label, IReadOnlyList<string> AppliedPatches, string? CurrentSha256, string? TargetName,
    bool HasOriginalBackup, string? Running, string? Note,
    IReadOnlyList<ExePatchCheck>? Patches = null, IReadOnlyList<string>? ChangedRanges = null, string? KnownAs = null,
    bool CanMarkOriginal = false, IReadOnlyList<string>? LedgerPatches = null, HookDllStatus? Hook = null)
{
    /// <summary>File name of the first original backup in the cab folder (<c>&lt;exe&gt;.bak-original-&lt;timestamp&gt;</c>), if present.</summary>
    public string? OriginalBackupName { get; init; }
}

/// <summary>One imported patch checked against the file: "applied", "partial" (some edits in place) or "not-applied".</summary>
public sealed record ExePatchCheck(string Id, string Name, string State, int ChangesInPlace, int ChangesTotal);
public sealed record ExePatchActionResult(bool Ok, string Message);

/// <summary>
/// Apply and undo private exe patch files against game folders on this PC. Patch bytes and official hashes are never
/// built in; they are loaded from a folder the operator keeps privately. Apply only while that cab (and any program
/// whose exe lives in that exact folder, such as an LM) is closed. The first original backup is never overwritten.
/// </summary>
public sealed class ExePatchService
{
    public const string BackupTag = ".bak-original-";
    public const long MaxTargetBytes = 512L * 1024 * 1024;
    public static readonly string[] Extensions = { ".json", ".yaml", ".yml", ".exvs2patch.json" };

    private readonly string _dataDir;
    private readonly GameFolderService _games;
    private readonly ICabRunningCheck _running;
    private readonly LogFeed? _log;
    private readonly Func<string> _patchesDir;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();

    public ExePatchService(string dataDir, GameFolderService games, ICabRunningCheck? running = null, LogFeed? log = null, Func<string>? patchesDir = null, Func<DateTime>? now = null)
    {
        _dataDir = dataDir;
        _games = games;
        _running = running ?? new CabRunningCheck();
        _log = log;
        _patchesDir = patchesDir ?? (() => Path.Combine(dataDir, "patches"));
        _now = now ?? (() => DateTime.Now);
        Directory.CreateDirectory(_dataDir);
        _stores = new ExeStores(_dataDir);
    }

    private readonly ExeStores _stores;

    /// <summary>Default private folder: <c>patches</c> under the Client data directory (configurable).</summary>
    private int _applying;
    /// <summary>True while a patch is being applied or undone (the updater waits for it).</summary>
    public bool Applying => System.Threading.Volatile.Read(ref _applying) > 0;

    /// <summary>Tests: pretend a patch is in progress so the update guard can be checked.</summary>
    internal void MarkApplyingForTest(bool on)
    {
        if (on) System.Threading.Interlocked.Increment(ref _applying);
        else System.Threading.Interlocked.Decrement(ref _applying);
    }

    public static string DefaultPatchesDir(string dataDir) => Path.Combine(dataDir, "patches");

    public string PatchesDir
    {
        get
        {
            var d = _patchesDir().Trim();
            if (string.IsNullOrWhiteSpace(d)) d = DefaultPatchesDir(_dataDir);
            return Path.GetFullPath(d);
        }
    }

    public IReadOnlyList<ExePatchListItem> ListPatches()
    {
        lock (_gate)
        {
            return LoadAll().Select(ToItem).ToList();
        }
    }

    public IReadOnlyList<ExePatchFolderStatus> ListFolderStatus()
    {
        lock (_gate)
        {
            var patches = LoadAll();
            return _games.List().Select(e => StatusLocked(e, patches)).ToList();
        }
    }

    public ExePatchFolderStatus Status(string folderName)
    {
        lock (_gate) return StatusLocked(_games.Find(folderName), LoadAll());
    }

    public ExePatchActionResult Apply(string folderName, IReadOnlyList<string> patchIds)
    {
        System.Threading.Interlocked.Increment(ref _applying);
        try
        {
        if (patchIds is null || patchIds.Count == 0) return new(false, "Pick at least one patch to apply.");
        lock (_gate)
        {
            var e = _games.Find(folderName);
            if (Busy(e.Path) is { } why) return new(false, "Not applied: " + why + ".");
            var all = LoadAll();
            var selected = new List<ExePatchFile>();
            foreach (var id in patchIds.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var p = all.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase) || x.Name.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (p is null) return new(false, "No patch file named '" + Path.GetFileName(id) + "' in the patches folder.");
                selected.Add(p);
            }
            if (selected.Select(p => p.Target.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
                return new(false, "Those patches target different files. Apply them separately.");
            var targetRel = selected[0].Target;
            var targetPath = ExePatchFormat.ResolveTarget(e.Path, targetRel);
            if (!File.Exists(targetPath)) return new(false, "The target file isn't in this folder: " + targetRel + ".");

            byte[] current;
            try { current = ReadTarget(targetPath); }
            catch (ExePatchException ex) { return new(false, ex.Message); }

            // Already fully applied (every selected patch's patched bytes are in place): no write.
            if (selected.All(p => IsApplied(current, p)))
            {
                _log?.Info("exepatches", $"patch already applied in {e.Name}: {string.Join(", ", selected.Select(p => p.Name))}");
                return new(true, "Already applied: " + Names(selected) + ".");
            }

            var plan = new byte[current.Length];
            Buffer.BlockCopy(current, 0, plan, 0, current.Length);
            var remaining = selected.ToList();
            var appliedOrder = new List<ExePatchFile>();
            // Apply in waves: a patch whose originalSha256 matches the current planned image, with original bytes present.
            while (remaining.Count > 0)
            {
                var hash = ExePatchFormat.Sha256Hex(plan);
                var next = remaining.Where(p => p.OriginalSha256 == hash).ToList();
                if (next.Count == 0)
                    return new(false, "This file is not the expected original (or an unknown version) for " + Names(remaining) + ".");
                if (Conflict(next) is { } c) return new(false, c);
                foreach (var p in next)
                {
                    if (MismatchOriginal(plan, p) is { } miss) return new(false, miss);
                    ApplyInPlace(plan, p);
                    appliedOrder.Add(p);
                    remaining.Remove(p);
                }
            }

            EnsureOriginalBackup(targetPath, current);
            try
            {
                AtomicWrite(targetPath, plan);
                var after = ReadTarget(targetPath);
                if (!after.AsSpan().SequenceEqual(plan))
                {
                    try { AtomicWrite(targetPath, current); } catch { }
                    return new(false, "The file didn't match after writing; the previous bytes were put back.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExePatchException)
            {
                try { if (current.AsSpan().SequenceEqual(ReadTarget(targetPath)) == false) AtomicWrite(targetPath, current); } catch { }
                return new(false, "Couldn't write the file: " + ex.Message);
            }
            RecordLedger(e, targetRel, appliedOrder, current, plan);
            _log?.Info("exepatches", $"applied {Names(appliedOrder)} in {e.Name}");
            return new(true, "Applied " + Names(appliedOrder) + ". The original was backed up; you can undo from this page.");
        }
            }
        finally { System.Threading.Interlocked.Decrement(ref _applying); }
    }

    public ExePatchActionResult Undo(string folderName, string? targetRel = null)
    {
        System.Threading.Interlocked.Increment(ref _applying);
        try
        {
        lock (_gate)
        {
            var e = _games.Find(folderName);
            if (Busy(e.Path) is { } why) return new(false, "Not undone: " + why + ".");
            var patches = LoadAll();
            var status = StatusLocked(e, patches);
            var rel = targetRel ?? status.TargetName ?? GuessTarget(e.Path, patches);
            if (string.IsNullOrEmpty(rel)) return new(false, "There's no target file to restore in this folder.");
            var targetPath = ExePatchFormat.ResolveTarget(e.Path, rel);
            var bak = FirstBackup(targetPath);
            if (bak is null) return new(false, "No original backup yet. This page only restores a backup it made the first time a patch was applied.");
            if (Busy(e.Path) is { } why2) return new(false, "Not undone: " + why2 + ".");
            byte[] original;
            try { original = ReadTarget(bak); }
            catch (ExePatchException ex) { return new(false, "Can't read the original backup: " + ex.Message); }
            try
            {
                AtomicWrite(targetPath, original);
                var after = ReadTarget(targetPath);
                if (!after.AsSpan().SequenceEqual(original))
                    return new(false, "The file didn't match the backup after restore.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExePatchException)
            {
                return new(false, "Couldn't restore the file: " + ex.Message);
            }
            var ledger = _stores.Ledger();
            if (ledger.RemoveAll(x => SameFolder(x.Folder, e.Path) && SameTarget(x.Target, rel)) > 0) _stores.SaveLedger(ledger);
            _log?.Info("exepatches", $"restored the original backup in {e.Name}");
            return new(true, "Restored the original file from the first backup.");
        }
            }
        finally { System.Threading.Interlocked.Decrement(ref _applying); }
    }

    public ExePatchListItem Import(string fileName, byte[] content)
    {
        if (content is null || content.Length == 0) throw new ExePatchException("The uploaded file is empty.");
        if (content.Length > ExePatchFormat.MaxFileBytes) throw new ExePatchException("The patch file is larger than 1 MB.");
        var name = SafePatchFileName(fileName);
        var text = DecodeText(content);
        var parsed = ExePatchFormat.Parse(text, name);
        lock (_gate)
        {
            var dir = PatchesDir;
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, name);
            if (File.Exists(dest))
            {
                // Same contents: fine. Different: don't overwrite a private file silently.
                var existing = File.ReadAllBytes(dest);
                if (!existing.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(text)) && !existing.AsSpan().SequenceEqual(content))
                    throw new ExePatchException("A different patch file with that name is already in the patches folder. Rename one of them.");
            }
            else
            {
                var tmp = dest + ".tmp";
                File.WriteAllBytes(tmp, content[0] == 0xEF ? content : Encoding.UTF8.GetBytes(text));
                File.Move(tmp, dest, false);
            }
            _log?.Info("exepatches", "imported patch file '" + name + "' (" + parsed.Name + ")");
            return ToItem(parsed);
        }
    }

    public ExePatchListItem ImportFromPath(string path)
    {
        path = (path ?? "").Trim().Trim('"');
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new ExePatchException("Give the full path of a patch file on this PC.");
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw new ExePatchException("Network paths can't be used; copy the file onto this PC first.");
        var bytes = File.ReadAllBytes(path);
        return Import(Path.GetFileName(path), bytes);
    }

    public void RemoveImported(string id)
    {
        lock (_gate)
        {
            var name = SafePatchFileName(id);
            var dest = Path.Combine(PatchesDir, name);
            if (!File.Exists(dest)) throw new ExePatchException("No patch file with that name in the patches folder.");
            File.Delete(dest);
            _log?.Info("exepatches", "removed patch file '" + name + "' from the patches folder (only the copy here).");
        }
    }

    public static string SafePatchFileName(string? fileName)
    {
        var name = Path.GetFileName((fileName ?? "").Trim());
        if (string.IsNullOrWhiteSpace(name)) throw new ExePatchException("The patch file needs a name.");
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new ExePatchException("The patch file name has an invalid character.");
        if (!IsPatchFileName(name)) throw new ExePatchException("Use a .json, .yaml, .yml or .exvs2patch.json patch file.");
        if (name.Length > 120) throw new ExePatchException("The patch file name is too long.");
        return name;
    }

    public static bool IsPatchFileName(string name)
    {
        foreach (var ext in Extensions)
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // ---------------- internals ----------------

    private string? Busy(string folder)
    {
        if (_running.RunningIn(folder) is { } why) return why;
        if (CabRunningCheck.ProgramRunningFrom(folder) is { } other) return other;
        return null;
    }

    private List<ExePatchFile> LoadAll()
    {
        var dir = PatchesDir;
        if (!Directory.Exists(dir)) return new();
        var list = new List<ExePatchFile>();
        var errors = 0;
        foreach (var path in Directory.EnumerateFiles(dir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsPatchFileName(Path.GetFileName(path))) continue;
            if (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            try { list.Add(ExePatchFormat.Parse(File.ReadAllText(path), Path.GetFileName(path))); }
            catch (Exception ex) when (ex is ExePatchException or IOException or UnauthorizedAccessException)
            {
                errors++;
                _log?.Warn("exepatches", "Skipped '" + Path.GetFileName(path) + "': " + ex.Message);
            }
        }
        return list;
    }

    // [2026-11-19] item 15: the status reads and hashes the whole exe (~40 MB); reuse it while nothing it depends on changed
    // (exe size/time, first backup, loaded patches, ledger, marked originals). "Running" is always fresh.
    private readonly Dictionary<string, (string Stamp, ExePatchFolderStatus Status)> _statusCache = new(StringComparer.OrdinalIgnoreCase);
    private static string FileStamp(string? path) { try { var f = new FileInfo(path ?? ""); return f.Exists ? $"{f.Length}:{f.LastWriteTimeUtc.Ticks}" : "-"; } catch (Exception) { return "?"; } }
    private string Stamp(string targetPath, List<ExePatchFile> patches) => string.Join("|", FileStamp(targetPath), FirstBackup(targetPath) ?? "-", FileStamp(FirstBackup(targetPath)),
        string.Join(",", patches.Select(p => p.Id)), FileStamp(Path.Combine(_dataDir, "exe-patch-ledger.json")), FileStamp(Path.Combine(_dataDir, "exe-originals.json")));

    private static bool Settled(string? path)
    {
        try { var f = new FileInfo(path ?? ""); return !f.Exists || DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromSeconds(2); }
        catch (Exception) { return false; }
    }

    private ExePatchFolderStatus StatusLocked(GameFolderEntry e, List<ExePatchFile> patches)
    {
        var rel = GuessTarget(e.Path, patches);
        var path = rel is null ? null : ExePatchFormat.ResolveTarget(e.Path, rel);
        var stamp = path is null ? null : Stamp(path, patches);
        if (stamp is not null && _statusCache.TryGetValue(e.Path, out var hit) && hit.Stamp == stamp)
            return hit.Status with { Name = e.Name, Running = Busy(e.Path) };
        var st = StatusUncached(e, patches);
        // [2026-12-07] like git's "racy" rule: an exe written in the last moments may be written again within the same
        // file-time tick (same size and time, other bytes), so only a settled file is cached
        if (stamp is not null && Settled(path)) _statusCache[e.Path] = (stamp, st);
        return st;
    }

    private ExePatchFolderStatus StatusUncached(GameFolderEntry e, List<ExePatchFile> patches)
    {
        var running = Busy(e.Path);
        var targetRel = GuessTarget(e.Path, patches);
        if (targetRel is null)
            return new(e.Name, e.Path, "none", "No target file", Array.Empty<string>(), null, null, false, running,
                "No vsac29_Release.exe (or a file a patch names) in this folder.");
        var targetPath = ExePatchFormat.ResolveTarget(e.Path, targetRel);
        byte[] data;
        string sha;
        try { data = ReadTarget(targetPath); sha = ExePatchFormat.Sha256Hex(data); }
        catch (ExePatchException ex)
        {
            var failedBak = FirstBackup(targetPath);
            return new(e.Name, e.Path, "error", "Can't read", Array.Empty<string>(), null, targetRel, failedBak is not null, running, ex.Message)
            { OriginalBackupName = failedBak is null ? null : Path.GetFileName(failedBak) };
        }
        var bak = FirstBackup(targetPath);

        // 1. Known original: built-in fingerprint, one the operator marked, or the original a loaded patch names.
        var known = ExeFingerprints.Find(ExeFingerprints.BuiltIn.Concat(_stores.Marked()), targetRel, sha, data.LongLength);
        var forTarget = patches.Where(p => SameTarget(p.Target, targetRel)).ToList();

        // 3. Each imported patch: applied / partly applied / not applied, from its own patched bytes at its offsets.
        var checks = forTarget.Select(p =>
        {
            var inPlace = p.Edits.Count(ed => ed.Offset >= 0 && ed.Offset + ed.Patched.Length <= data.Length && !ed.Patched.AsSpan().SequenceEqual(ed.Original)
                && data.AsSpan((int)ed.Offset, ed.Patched.Length).SequenceEqual(ed.Patched));
            var changing = p.Edits.Count(ed => !ed.Patched.AsSpan().SequenceEqual(ed.Original));
            var state = changing > 0 && inPlace == changing ? "applied" : inPlace > 0 ? "partial" : "not-applied";
            return new ExePatchCheck(p.Id, p.Name, state, inPlace, changing);
        }).ToList();
        var applied = checks.Where(c => c.State == "applied").Select(c => c.Name).ToList();
        var partial = checks.Where(c => c.State == "partial").Select(c => c.Name).ToList();

        // Ledger: what this Client applied that produced exactly this file (names survive removing the patch file).
        var ledger = _stores.Ledger().Where(x => SameFolder(x.Folder, e.Path) && SameTarget(x.Target, targetRel)).ToList();
        var ledgerNames = ledger.Count > 0 && ledger[^1].AfterSha256 == sha ? ledger.Where(x => x.AfterSha256 == sha || IsChainTo(ledger, x, sha)).Select(x => x.PatchName).Distinct().ToList() : new List<string>();

        // 2. Not an original: compare with the Client's first original backup to list the changed byte ranges.
        var ranges = new List<string>();
        var differsFromBackup = false; var sameAsBackup = false;
        byte[]? origBytes = null;
        if (known is null && bak is not null)
        {
            try
            {
                origBytes = ReadTarget(bak);
                if (ExePatchFormat.Sha256Hex(origBytes) != sha) { differsFromBackup = true; ranges = ChangedRanges(origBytes, data); }
                else sameAsBackup = true;
            }
            catch (ExePatchException) { }
        }
        var originalForPatch = forTarget.Any(p => p.OriginalSha256 == sha);
        var names = applied.Concat(ledgerNames).Distinct().ToList();

        // [2026-11-19] item 15: bytes that differ from the first original backup but that no fully applied patch explains.
        var unexplained = differsFromBackup && origBytes is not null && names.Count > 0
            && Unexplained(origBytes, data, forTarget.Where(p => applied.Contains(p.Name)).SelectMany(p => p.Edits).ToList(), ledgerNames.Except(applied).Any());

        string state, label, note;
        if (known is not null || (sameAsBackup && applied.Count == 0 && partial.Count == 0) || (originalForPatch && applied.Count == 0 && partial.Count == 0))
        {
            state = "original"; label = "Original";
            note = known is not null
                ? $"Matches the original {known.Label}{(known.Source == "built-in" ? "" : " (marked as original on this PC)")}."
                : sameAsBackup ? "Same as the first original backup this Client made before patching."
                : "Matches the unpatched file that " + Names(forTarget.Where(p => p.OriginalSha256 == sha)) + " expects.";
        }
        else if (names.Count > 0)
        {
            state = unexplained ? "patched-plus" : "patched";
            label = "Patched: " + string.Join(", ", names) + (unexplained ? " + unknown changes" : "");
            note = "Applied: " + string.Join(", ", names) + "." + (partial.Count > 0 ? " Partly applied: " + string.Join(", ", partial) + "." : "")
                + (ledgerNames.Except(applied).Any() ? " (Known from this Client's record of what it applied.)" : "")
                + (unexplained ? " Other bytes also differ from the first original backup, and no loaded patch explains them." : "");
        }
        else if (ExeFingerprints.FindPatched(targetRel, sha, data.LongLength) is { } kp)
        {
            names = kp.Patches.ToList();
            state = "patched"; label = "Patched: " + string.Join(", ", kp.Patches);
            note = $"Matches the known {kp.Source} exe with: {string.Join(", ", kp.Patches)}.";
        }
        else if (differsFromBackup || partial.Count > 0)
        {
            state = "modified"; label = "Patched (unknown changes)";
            note = (differsFromBackup ? $"Modified from the original backup: {ranges.Count} changed range(s)." : "")
                + (partial.Count > 0 ? " Partly applied: " + string.Join(", ", partial) + "." : "");
        }
        else
        {
            state = "unknown"; label = "Unknown version";
            note = "Not a known original exe and no loaded patch is fully in place. If you're sure this is the untouched exe, mark it as original.";
        }
        var hook = HookStatus(e.Path, state);
        return new(e.Name, e.Path, state, label, names, sha, targetRel, bak is not null, running, note.Trim(),
            checks, ranges, known?.Label, state == "unknown", ledgerNames, hook)
        { OriginalBackupName = bak is null ? null : Path.GetFileName(bak) };
    }

    /// <summary>[2026-11-19] The XINPUT hook DLL in a game folder: ours or not (hash), its last RESULT line, and a
    /// warning when it sits next to an already patched exe (it only patches the original 1.13 and does nothing then).</summary>
    internal static HookDllStatus? HookStatus(string folder, string exeState)
    {
        var dll = System.IO.Path.Combine(folder, ExeFingerprints.HookDllName);
        if (!File.Exists(dll)) return null;
        bool known; string? hash = null;
        try { using var fs = File.OpenRead(dll); hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant(); known = ExeFingerprints.KnownHookDllSha256.Contains(hash); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { known = false; }
        string? last = null;
        try
        {
            var log = System.IO.Path.Combine(folder, "xinput-hook.log");
            if (File.Exists(log))
            {
                using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var r = new StreamReader(fs);
                foreach (var line in r.ReadToEnd().Split('\n'))
                    if (line.Contains("RESULT", StringComparison.OrdinalIgnoreCase) || line.Contains("patched in memory", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("nothing applied", StringComparison.OrdinalIgnoreCase)) last = line.Trim();
                if (last is { Length: > 200 }) last = last[..200];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        string? warn = exeState is "modified" || (exeState is "patched" or "patched-plus" && hash != ExeFingerprints.HookDll110Sha256)
            ? (hash == ExeFingerprints.HookDll110Sha256
                ? "The hook DLL checks every site against the original bytes; with unknown changes in this exe some patches may be refused (see xinput-hook.log)."
                : "The hook DLL only patches the original exe; next to this patched exe it changes nothing. Restore the original exe or remove the DLL.")
            : !known ? "XINPUT9_1_0.dll isn't the known hook build." : null;
        return new HookDllStatus(true, known, last, warn);
    }

    /// <summary>True when some byte that differs from the original isn't inside an applied patch's edit. When a name comes
    /// only from the ledger (its patch file is gone) the edits are unknown, so nothing is called unexplained.</summary>
    internal static bool Unexplained(byte[] orig, byte[] data, IReadOnlyList<ExePatchEdit> edits, bool ledgerOnlyNames)
    {
        if (ledgerOnlyNames) return false;
        if (orig.Length != data.Length) return true;
        for (var i = 0; i < data.Length; i++)
        {
            if (orig[i] == data[i]) continue;
            var covered = false;
            foreach (var ed in edits) if (i >= ed.Offset && i < ed.Offset + ed.Patched.Length) { covered = true; break; }
            if (!covered) return true;
        }
        return false;
    }

    private static bool IsChainTo(List<ExePatchLedgerEntry> ledger, ExePatchLedgerEntry x, string finalSha)
    {
        // An earlier apply whose result was the start of a later one, ending at the current file.
        var cur = x.AfterSha256;
        for (var guard = 0; guard < 32; guard++)
        {
            if (cur == finalSha) return true;
            var next = ledger.FirstOrDefault(y => y.BeforeSha256 == cur);
            if (next is null) return false;
            cur = next.AfterSha256;
        }
        return false;
    }

    /// <summary>Changed byte ranges between two images ("0x1a2b-0x1a2f (5 bytes)"), merged when closer than 16 bytes; max 50 listed.</summary>
    public static List<string> ChangedRanges(byte[] a, byte[] b, int max = 50)
    {
        var l = new List<string>();
        if (a.Length != b.Length) l.Add($"size {a.Length} → {b.Length} bytes");
        var n = Math.Min(a.Length, b.Length);
        long start = -1, last = -1; var count = 0;
        void Flush() { if (start < 0) return; count++; if (l.Count < max) l.Add($"{ExePatchFormat.OffsetText(start)}-{ExePatchFormat.OffsetText(last)} ({last - start + 1} bytes)"); start = -1; }
        for (var i = 0; i < n; i++)
        {
            if (a[i] == b[i]) continue;
            if (start >= 0 && i - last > 16) Flush();
            if (start < 0) start = i;
            last = i;
        }
        Flush();
        if (count > max) l.Add($"… and {count - max} more");
        return l;
    }

    /// <summary>Operator: mark the exe in this folder as an original (when no built-in fingerprint knows it). Hash and size only.</summary>
    public ExePatchActionResult MarkOriginal(string folderName)
    {
        lock (_gate)
        {
            var e = _games.Find(folderName);
            var targetRel = GuessTarget(e.Path, LoadAll());
            if (targetRel is null) return new(false, "There's no game exe in this folder.");
            var path = ExePatchFormat.ResolveTarget(e.Path, targetRel);
            byte[] data;
            try { data = ReadTarget(path); } catch (ExePatchException ex) { return new(false, ex.Message); }
            var sha = ExePatchFormat.Sha256Hex(data);
            var marked = _stores.Marked();
            if (ExeFingerprints.Find(ExeFingerprints.BuiltIn.Concat(marked), targetRel, sha, data.LongLength) is not null)
                return new(true, "This exe is already known as original.");
            marked.Add(new KnownExe(Path.GetFileName(targetRel), sha, data.LongLength, "exe marked on " + _now().ToString("yyyy-MM-dd"), "operator"));
            _stores.SaveMarked(marked);
            _log?.Warn("exepatches", $"the exe in {e.Name} was marked as original by the operator (hash only)");
            return new(true, "Marked as original. Every folder with this exact file now shows Original.");
        }
    }

    private void RecordLedger(GameFolderEntry e, string targetRel, List<ExePatchFile> order, byte[] before, byte[] after)
    {
        try
        {
            var ledger = _stores.Ledger();
            var beforeSha = ExePatchFormat.Sha256Hex(before); var afterSha = ExePatchFormat.Sha256Hex(after);
            foreach (var p in order)
                ledger.Add(new ExePatchLedgerEntry(e.Path, targetRel.Replace('\\', '/'), p.Name, p.Id, p.Integrity ?? ExePatchFormat.IntegrityStamp(p), beforeSha, afterSha, _now()));
            _stores.SaveLedger(ledger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log?.Warn("exepatches", "couldn't update the patch record: " + ex.Message); }
    }

    private static bool SameFolder(string a, string b) => CabRunningCheck.Norm(a) == CabRunningCheck.Norm(b);

    private static bool RangesPresent(byte[] data, ExePatchFile p) =>
        p.Edits.All(e => e.Offset + e.Original.Length <= data.Length);

    private static bool SameTarget(string a, string b) =>
        string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static string? GuessTarget(string folder, List<ExePatchFile> patches)
    {
        foreach (var p in patches)
        {
            try
            {
                var path = ExePatchFormat.ResolveTarget(folder, p.Target);
                if (File.Exists(path)) return p.Target.Replace('\\', '/');
            }
            catch (ExePatchException) { }
        }
        try
        {
            var found = Directory.EnumerateFiles(folder, "vsac29_Release*.exe").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (found is not null) return Path.GetFileName(found);
        }
        catch (IOException) { }
        return null;
    }

    private static bool IsApplied(byte[] data, ExePatchFile p)
    {
        foreach (var e in p.Edits)
        {
            if (e.Offset < 0 || e.Offset + e.Patched.Length > data.Length) return false;
            if (!data.AsSpan((int)e.Offset, e.Patched.Length).SequenceEqual(e.Patched)) return false;
        }
        return true;
    }

    private static string? MismatchOriginal(byte[] data, ExePatchFile p)
    {
        foreach (var e in p.Edits)
        {
            if (e.Offset + e.Original.Length > data.Length)
                return $"Edit at {ExePatchFormat.OffsetText(e.Offset)} is past the end of the file.";
            if (!data.AsSpan((int)e.Offset, e.Original.Length).SequenceEqual(e.Original))
                return $"The bytes at {ExePatchFormat.OffsetText(e.Offset)} are not the expected original bytes. The file wasn't changed.";
        }
        return null;
    }

    private static void ApplyInPlace(byte[] data, ExePatchFile p)
    {
        foreach (var e in p.Edits)
            Buffer.BlockCopy(e.Patched, 0, data, (int)e.Offset, e.Patched.Length);
    }

    private static string? Conflict(List<ExePatchFile> sameBase)
    {
        var ranges = new List<(string Name, long Start, long End, byte[] Bytes)>();
        foreach (var p in sameBase)
        foreach (var e in p.Edits)
        {
            var start = e.Offset; var end = e.Offset + e.Patched.Length;
            foreach (var r in ranges)
            {
                if (start < r.End && end > r.Start)
                {
                    var overlapLen = (int)(Math.Min(end, r.End) - Math.Max(start, r.Start));
                    var a = e.Patched.AsSpan((int)(Math.Max(start, r.Start) - start), overlapLen);
                    var b = r.Bytes.AsSpan((int)(Math.Max(start, r.Start) - r.Start), overlapLen);
                    if (!a.SequenceEqual(b))
                        return $"Patches '{p.Name}' and '{r.Name}' overlap with different bytes; they weren't applied.";
                }
            }
            ranges.Add((p.Name, start, end, e.Patched));
        }
        return null;
    }

    private void EnsureOriginalBackup(string targetPath, byte[] original)
    {
        if (FirstBackup(targetPath) is not null) return;
        var stamp = _now().ToString("yyyyMMdd-HHmmss-fff");
        var bak = targetPath + BackupTag + stamp;
        for (int i = 2; File.Exists(bak); i++) bak = targetPath + BackupTag + stamp + "-" + i;
        var tmp = bak + ".tmp";
        File.WriteAllBytes(tmp, original);
        File.Move(tmp, bak, false);
        // Never overwrite: if a race created another backup, leave both, FirstBackup picks the earliest.
    }

    public static string? FirstBackup(string targetPath)
    {
        var dir = Path.GetDirectoryName(targetPath)!;
        var prefix = Path.GetFileName(targetPath) + BackupTag;
        try
        {
            return Directory.GetFiles(dir, prefix + "*")
                .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.Ordinal)
                .FirstOrDefault();
        }
        catch (IOException) { return null; }
    }

    private static void AtomicWrite(string path, byte[] data)
    {
        var dir = Path.GetDirectoryName(path)!;
        var tmp = Path.Combine(dir, Path.GetFileName(path) + ".tmp-patch-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
        }
    }

    private static byte[] ReadTarget(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new ExePatchException("The target file isn't there.");
        if (info.Length > MaxTargetBytes) throw new ExePatchException("The target file is larger than 512 MB; it wasn't opened.");
        return File.ReadAllBytes(path);
    }

    private static string DecodeText(byte[] content)
    {
        if (content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB && content[2] == 0xBF)
            return Encoding.UTF8.GetString(content, 3, content.Length - 3);
        return Encoding.UTF8.GetString(content);
    }

    private static ExePatchListItem ToItem(ExePatchFile p) =>
        new(p.Id, p.Name, p.Description, p.Target, p.OriginalSha256, p.Edits.Count, !string.IsNullOrEmpty(p.Integrity), p.SourceName);

    private static string Names(IEnumerable<ExePatchFile> p) => string.Join(", ", p.Select(x => x.Name));
}
