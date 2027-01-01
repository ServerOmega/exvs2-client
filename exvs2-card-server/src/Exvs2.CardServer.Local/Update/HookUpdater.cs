using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;

namespace Exvs2.CardServer.Local.Update;

/// <summary>The hook shipped with this Client (hook\ next to the program): version text, DLL hash and its own protocol, if it says.</summary>
public sealed record ShippedHookInfo(string? Version, string? Sha256, HookNet Net)
{
    public const string InfoFile = "HOOK.json";

    /// <summary>VERSION.txt, the DLL's SHA-256 and the optional HOOK.json ({"netProto":2,"minProto":1,"maxProto":2}). Never throws.</summary>
    public static ShippedHookInfo Read(string shippedDir)
    {
        string? ver = null, sha = null; var net = HookNet.Unknown;
        try { var v = Path.Combine(shippedDir, "VERSION.txt"); if (File.Exists(v)) ver = AllowedHooks.Clean(File.ReadAllText(v).Trim().Split('\n')[0].Trim()) is { Length: > 0 } c ? c : null; } catch (IOException) { }
        try { var d = Path.Combine(shippedDir, ExeFingerprints.HookDllName); if (File.Exists(d)) sha = HookTrust.HashOf(d); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            var f = Path.Combine(shippedDir, InfoFile);
            if (File.Exists(f))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                int? I(string k) => doc.RootElement.TryGetProperty(k, out var e) && e.TryGetInt32(out var i) ? i : null;
                net = HookNet.Make(I("netProto") ?? 0, I("minProto"), I("maxProto"));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        return new(ver, sha, net);
    }
}

public enum HookUpdateState { None, Available, Downloading, Ready, Installing, Failed }

public sealed record HookUpdateStatus(HookUpdateState State, string Message, string? Installed, string? Available, string? Notes, bool Prerelease, string? PreviousVersion);

/// <summary>
/// [2026-12-02 hook-only update] A new hook DLL from the signed update feed without a new Client build.
/// The feed's manifest is verified first (signature), then the archive's SHA-256 from it, then the DLL's own SHA-256
/// from it again after unpacking. Nothing in hook\ changes until <see cref="Install"/>, which refuses while any cab or LM
/// (or another Client) runs, backs the old files up to hook\previous\&lt;version&gt;\ and swaps each file in with a same-folder
/// rename, undoing the swap if any step fails. <see cref="Revert"/> puts the last backup back under the same rule.
/// Game folders are not touched here: the Client's normal "install the shipped hook into folders that aren't running" step
/// runs afterwards (<see cref="Installed"/>), and it also skips any running folder.
/// </summary>
public sealed class HookUpdater
{
    public const string PreviousDir = "previous";
    public const int KeepBackups = 3;
    static readonly string[] FileNames = { ExeFingerprints.HookDllName, "VERSION.txt", "xinput-hook.ini", ShippedHookInfo.InfoFile };
    public const long MaxArchiveBytes = 64L * 1024 * 1024;

    private readonly string _shipped, _work;
    private readonly Func<string?> _busy;
    private readonly HttpClient _http;
    private readonly LogFeed? _log;
    private readonly AppVersion _client;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ManifestRelease? _pending;
    private HookUpdateStatus _status = new(HookUpdateState.None, "No hook update.", null, null, null, false, null);

    public event Action? Changed;
    /// <summary>Raised after the shipped hook files were swapped (or reverted): push the shipped hook into idle game folders.</summary>
    public event Action? Installed;
    public HookUpdateStatus Status => _status with { PreviousVersion = PreviousVersion() };
    public string ShippedDir => _shipped;

    /// <param name="busy">null = free to replace; otherwise why not (a cab, the LM or another Client is open).</param>
    public HookUpdater(string shippedDir, string dataDir, Func<string?> busy, HttpClient http, AppVersion client, LogFeed? log = null)
    {
        _shipped = Path.GetFullPath(shippedDir); _work = Path.Combine(dataDir, "updates", "hook"); _busy = busy; _http = http; _client = client; _log = log;
        var rv = ReadyVersion();
        if (rv is not null && Directory.Exists(Path.Combine(_work, rv, "staged")))
            _status = _status with { State = HookUpdateState.Ready, Available = rv, Message = $"Hook {rv} is downloaded and verified." };
    }

    private void Set(HookUpdateStatus s) { _status = s; try { Changed?.Invoke(); } catch { } }
    private void Set(HookUpdateState st, string msg) => Set(_status with { State = st, Message = msg });

    /// <summary>Called with every verified manifest: remembers the hook release worth offering (or clears it).</summary>
    public void OnManifest(IReadOnlyList<ManifestRelease> releases, UpdateChannel channel)
    {
        if (_status.State is HookUpdateState.Downloading or HookUpdateState.Installing) return;
        var cur = ShippedHookInfo.Read(_shipped);
        AppVersion? curVer = AppVersion.TryParse(cur.Version, out var v) ? v : null;
        var pick = ReleaseManifest.PickHook(releases, channel, curVer, cur.Sha256, _client);
        // after a revert don't offer (or auto-install) the same hook again; a newer one is fine
        if (pick is not null && SkippedVersion() is { } skip && pick.Version <= skip) pick = null;
        if (_status.State is HookUpdateState.Ready && pick is not null && _status.Available == pick.Version.ToString()) return;   // already staged
        _pending = pick;
        if (pick is null)
        {
            var needs = releases.Any(r => r.Component == "hook" && r.Hook?.MinClient is { } mc && _client < mc);
            Set(new(HookUpdateState.None, needs ? "A newer hook needs a newer Client first." : "Hook is up to date.", cur.Version, null, null, false, null));
            return;
        }
        Set(new(HookUpdateState.Available, $"Hook {pick.Version} is available{(pick.Prerelease ? " (pre-release)" : "")}.", cur.Version, pick.Version.ToString(), Trim(pick.Notes), pick.Prerelease, null));
        _log?.Info("update", $"hook update available: {pick.Version}");
    }

    static string Trim(string n) => n.Length > 20_000 ? n[..20_000] + "…" : n;

    /// <summary>Downloads, verifies and stages the available hook. Nothing in hook\ changes.</summary>
    public async Task<HookUpdateStatus> DownloadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var rel = _pending;
            if (rel?.Hook is not { } hb) { Set(HookUpdateState.Failed, "Check for updates first."); return _status; }
            var asset = rel.Assets.First(a => a.Rid == ReleaseManifest.HookRid);
            Set(HookUpdateState.Downloading, $"Downloading hook {rel.Version}…");
            var ver = rel.Version.ToString();
            var dir = Path.Combine(_work, ver);
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { }
            Directory.CreateDirectory(dir);
            byte[] archive;
            try
            {
                using var resp = await _http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                using var ms = new MemoryStream();
                var buf = new byte[81920]; long total = 0; int n;
                await using var body = await resp.Content.ReadAsStreamAsync(ct);
                while ((n = await body.ReadAsync(buf, ct)) > 0)
                {
                    total += n; if (total > MaxArchiveBytes) throw new IOException("download is larger than allowed");
                    ms.Write(buf, 0, n);
                }
                archive = ms.ToArray();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            { return Fail(dir, "The hook download failed (" + ex.GetType().Name + "). It will be tried again later."); }
            if (!asset.Sha256.Equals(Convert.ToHexString(SHA256.HashData(archive)), StringComparison.OrdinalIgnoreCase))
                return Fail(dir, "The downloaded hook doesn't match its checksum, so it was not installed.");
            var staged = Path.Combine(dir, "staged");
            try { Extract(archive, staged); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { return Fail(dir, "The hook archive couldn't be unpacked: " + ex.Message); }
            var dll = Path.Combine(staged, ExeFingerprints.HookDllName);
            if (!File.Exists(dll)) return Fail(dir, $"The hook archive has no {ExeFingerprints.HookDllName}.");
            if (!hb.DllSha256.Equals(Hash(dll), StringComparison.OrdinalIgnoreCase))
                return Fail(dir, "The hook DLL in the archive isn't the one the release names, so it was not installed.");
            var files = Directory.GetFiles(staged).ToDictionary(f => Path.GetFileName(f), f => Hash(f));
            File.WriteAllText(Path.Combine(_work, "ready.json"), JsonSerializer.Serialize(new { version = ver, dll = hb.DllSha256, files }));
            Set(_status with { State = HookUpdateState.Ready, Message = $"Hook {ver} is downloaded and verified." });
            _log?.Info("update", $"hook {ver} downloaded and verified (signature, archive and DLL SHA-256)");
            return _status;
        }
        finally { _gate.Release(); }
    }

    private HookUpdateStatus Fail(string dir, string msg)
    {
        try { Directory.Delete(dir, true); } catch { }
        _log?.Warn("update", msg);
        Set(HookUpdateState.Failed, msg);
        return _status;
    }

    static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    /// <summary>Unpacks only the four hook file names, flat or under one top folder; refuses anything else (links, paths, extra files).</summary>
    public static void Extract(byte[] archive, string to)
    {
        Directory.CreateDirectory(to);
        using var z = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        foreach (var e in z.Entries)
        {
            if (e.FullName.EndsWith('/')) continue;
            var parts = e.FullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is < 1 or > 2 || parts.Any(p => p is "." or "..")) continue;
            var name = parts[^1];
            if (!FileNames.Contains(name, StringComparer.Ordinal) || e.Length > MaxArchiveBytes) continue;
            using var src = e.Open(); using var f = File.Create(Path.Combine(to, name));
            src.CopyTo(f);
        }
    }

    private AppVersion? SkippedVersion()
    {
        try { var f = Path.Combine(_work, "skip.txt"); return File.Exists(f) && AppVersion.TryParse(File.ReadAllText(f).Trim(), out var v) ? v : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private string? ReadyVersion()
    {
        try { var f = Path.Combine(_work, "ready.json"); return File.Exists(f) ? JsonDocument.Parse(File.ReadAllText(f)).RootElement.GetProperty("version").GetString() : null; }
        catch { return null; }
    }

    /// <summary>Replaces the shipped hook files with the staged ones. Null when done, otherwise why not.</summary>
    public string? Install()
    {
        if (_busy() is { } busy) return "Not now: " + busy + ".";
        if (!_gate.Wait(0)) return "A hook check or download is still running; try again in a moment.";
        try { return InstallCore(); } finally { _gate.Release(); }
    }

    private string? InstallCore()
    {
        var rv = ReadyVersion();
        if (rv is null || !AppVersion.TryParse(rv, out _)) return "No verified hook update is downloaded.";
        var staged = Path.GetFullPath(Path.Combine(_work, rv, "staged"));
        var workFull = Path.GetFullPath(_work);
        if (!staged.StartsWith(workFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !staged.StartsWith(workFull + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return "The downloaded hook update is missing; check again.";
        if (!Directory.Exists(staged)) return "The downloaded hook update is missing; check again.";
        if (StagedChanged(staged) is { } changed)
        {
            try { File.Delete(Path.Combine(_work, "ready.json")); Directory.Delete(Path.Combine(_work, rv), true); } catch { }
            _log?.Warn("update", "staged hook files changed after they were verified (" + changed + "); discarded");
            Set(HookUpdateState.Failed, "The downloaded hook was changed after it was checked, so it was discarded. Check for updates again.");
            return _status.Message;
        }
        Set(HookUpdateState.Installing, $"Installing hook {rv}…");
        var cur = ShippedHookInfo.Read(_shipped);
        var err = Swap(staged, cur.Version ?? "unknown", cur.Sha256);
        if (err is not null) { Set(HookUpdateState.Failed, err); return err; }
        try { File.Delete(Path.Combine(_work, "ready.json")); Directory.Delete(Path.Combine(_work, rv), true); } catch { }
        _pending = null;
        Set(new(HookUpdateState.None, $"Hook {rv} installed.", rv, null, null, false, null));
        _log?.Info("update", $"hook {rv} installed (previous {cur.Version ?? "unknown"} kept in hook\\{PreviousDir})");
        try { Installed?.Invoke(); } catch (Exception ex) when (ex is not OperationCanceledException) { _log?.Warn("update", "hook push to game folders failed: " + ex.Message); }
        return null;
    }

    private string? StagedChanged(string staged)
    {
        try
        {
            var f = Path.Combine(_work, "ready.json");
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            var want = doc.RootElement.GetProperty("files").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
            foreach (var n in Directory.GetFiles(staged).Select(Path.GetFileName)) if (n is null || !want.ContainsKey(n)) return n;
            foreach (var (n, sha) in want) { var p = Path.Combine(staged, n); if (!File.Exists(p) || Hash(p) != sha) return n; }
            var dll = doc.RootElement.GetProperty("dll").GetString() ?? "";
            return Hash(Path.Combine(staged, ExeFingerprints.HookDllName)) == dll ? null : ExeFingerprints.HookDllName;
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or UnauthorizedAccessException) { return "unreadable"; }
    }

    /// <summary>
    /// Backs the current files up to previous\&lt;label&gt;\ (kept: the last <see cref="KeepBackups"/>), writes each incoming file
    /// next to its target as *.new and renames it over the target; any failure puts the already-swapped files back.
    /// </summary>
    private string? Swap(string incoming, string oldLabel, string? oldSha)
    {
        var names = Directory.GetFiles(incoming).Select(Path.GetFileName).Where(n => n is not null && FileNames.Contains(n)).Cast<string>().ToList();
        if (names.Count == 0) return "The hook update has no files.";
        var label = (oldLabel + "-" + (oldSha is { Length: >= 8 } ? oldSha[..8] : "nodll")).Replace(Path.DirectorySeparatorChar, '_');
        var backup = Path.Combine(_shipped, PreviousDir, label);
        var swapped = new List<string>(); var created = new List<string>();
        try
        {
            Directory.CreateDirectory(backup);
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var n in FileNames)
            {
                var t = Path.Combine(_shipped, n);
                if (File.Exists(t))
                {
                    File.Copy(t, Path.Combine(backup, n), true);
                    hashes[n] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(t))).ToLowerInvariant();
                }
            }
            File.WriteAllText(Path.Combine(backup, "backup.txt"), $"hook {oldLabel}\n");
            File.WriteAllText(Path.Combine(backup, "files.sha256"), System.Text.Json.JsonSerializer.Serialize(hashes));
            foreach (var n in names) File.Copy(Path.Combine(incoming, n), Path.Combine(_shipped, n + ".new"), true);   // same folder: the rename below can't cross a drive
            // the DLL goes in last, so a failure before it leaves the old DLL with its old files
            foreach (var n in names.OrderBy(x => x == ExeFingerprints.HookDllName ? 1 : 0))
            {
                var t = Path.Combine(_shipped, n);
                var existed = File.Exists(t);
                File.Move(t + ".new", t, true);
                swapped.Add(n); if (!existed) created.Add(n);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var restored = true;
            foreach (var n in swapped)
            {
                try
                {
                    var b = Path.Combine(backup, n);
                    if (File.Exists(b)) File.Copy(b, Path.Combine(_shipped, n), true);
                    else if (created.Contains(n)) File.Delete(Path.Combine(_shipped, n));
                }
                catch { restored = false; }
            }
            foreach (var n in names) { try { File.Delete(Path.Combine(_shipped, n + ".new")); } catch { } }
            return restored
                ? "The hook files couldn't be replaced (" + ex.Message + "). Nothing was changed."
                : "The hook files couldn't be replaced (" + ex.Message + "), and putting the old files back did not finish. Check the hook folder before starting a cab.";
        }
        PruneBackups();
        return null;
    }

    private void PruneBackups()
    {
        try
        {
            var root = Path.Combine(_shipped, PreviousDir);
            foreach (var old in new DirectoryInfo(root).GetDirectories().OrderByDescending(d => d.CreationTimeUtc).Skip(KeepBackups))
                try { old.Delete(true); } catch (IOException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Version text of the newest backup, or null.</summary>
    public string? PreviousVersion()
    {
        try
        {
            var root = Path.Combine(_shipped, PreviousDir);
            var d = Directory.Exists(root) ? new DirectoryInfo(root).GetDirectories().OrderByDescending(x => x.CreationTimeUtc).FirstOrDefault() : null;
            if (d is null) return null;
            var v = Path.Combine(d.FullName, "VERSION.txt");
            return File.Exists(v) ? AllowedHooks.Clean(File.ReadAllText(v).Trim().Split('\n')[0].Trim()) is { Length: > 0 } c ? c : d.Name : d.Name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Puts the newest backup's files back (same busy rule). The replaced files are kept as a new backup.</summary>
    public string? Revert()
    {
        if (_busy() is { } busy) return "Not now: " + busy + ".";
        if (!_gate.Wait(0)) return "A hook check or download is still running; try again in a moment.";
        try
        {
            var root = Path.Combine(_shipped, PreviousDir);
            var d = Directory.Exists(root) ? new DirectoryInfo(root).GetDirectories().OrderByDescending(x => x.CreationTimeUtc).FirstOrDefault() : null;
            if (d is null) return "There is no previous hook to go back to.";
            if (PreviousHookChanged(d.FullName) is { } badHook)
                return "The earlier hook's files couldn't be checked (" + badHook + "), so nothing was changed.";
            var hold = Path.Combine(_work, "revert-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(hold);
            foreach (var f in d.GetFiles()) if (FileNames.Contains(f.Name)) f.CopyTo(Path.Combine(hold, f.Name), true);
            if (!File.Exists(Path.Combine(hold, ExeFingerprints.HookDllName))) { try { Directory.Delete(hold, true); } catch { } return "The backup has no hook DLL."; }
            var cur = ShippedHookInfo.Read(_shipped);
            var err = Swap(hold, cur.Version ?? "unknown", cur.Sha256);
            try { Directory.Delete(hold, true); } catch { }
            if (err is not null) { Set(_status with { Message = err }); return err; }
            try { Directory.CreateDirectory(_work); if (cur.Version is { } cv && AppVersion.TryParse(cv, out _)) File.WriteAllText(Path.Combine(_work, "skip.txt"), cv); File.Delete(Path.Combine(_work, "ready.json")); } catch (IOException) { }
            try { d.Delete(true); } catch { }
            _pending = null;
            Set(new(HookUpdateState.None, "The earlier hook was put back.", ShippedHookInfo.Read(_shipped).Version, null, null, false, null));
            _log?.Info("update", "earlier hook put back: " + (ShippedHookInfo.Read(_shipped).Version ?? "the previous build"));
            try { Installed?.Invoke(); } catch (Exception ex) when (ex is not OperationCanceledException) { _log?.Warn("update", "hook push to game folders failed: " + ex.Message); }
            return null;
        }
        finally { _gate.Release(); }
    }

    static string? PreviousHookChanged(string dir)
    {
        try
        {
            var f = Path.Combine(dir, "files.sha256");
            if (!File.Exists(f)) return "files.sha256";
            var want = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(f)) ?? new();
            foreach (var (n, sha) in want)
            {
                var p = Path.Combine(dir, n);
                if (!File.Exists(p) || Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))).ToLowerInvariant() != sha) return n;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return "unreadable"; }
    }
}
