using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Exvs2.CardServer.Local.Logging;

namespace Exvs2.CardServer.Local.Update;

public enum UpdateState { Idle, Checking, UpToDate, Available, Downloading, Ready, Installing, Failed, Off, NoReleases }

public sealed record UpdateStatus(UpdateState State, string Message, string Current, string? Available, string? Notes, bool Prerelease, string? Page, DateTimeOffset? CheckedAt, string? Previous);

public sealed class UpdateSettings
{
    /// <summary>[2026-12-04] Default is Pre-release. While only that channel is shown, saved Stable, Beta, or missing values become Pre-release.</summary>
    public UpdateChannel Channel { get; set; } = DefaultChannel;
    public static UpdateChannel DefaultChannel => UpdateChannels.Default;

    public void NormalizeChannel() => Channel = UpdateChannels.Normalize(Channel);
    /// <summary>[2026-12-04 0.1.0-pre.1] Auto for new installs: a signed update installs by itself once no cab is running.
    /// A saved choice (Ask, Off) is kept.</summary>
    public UpdateMode Mode { get; set; } = UpdateMode.Auto;
    public string FeedUrl { get; set; } = ReleaseFeed.DefaultFeed;
    public int CheckHours { get; set; } = 6;
    /// <summary>[2026-12-02] Look for updates shortly after the Client starts (default). Off = first look after <see cref="CheckHours"/>.</summary>
    public bool CheckOnStart { get; set; } = true;
    /// <summary>[2026-12-02] Show the update banner in the web UI (and the tray notice) when a newer Client or hook exists. Off = silent; Updates page still shows it.</summary>
    public bool Notify { get; set; } = true;
}

/// <summary>What has to be idle before program files are swapped: no cab running, nothing mid-save.</summary>
public interface IUpdateGuard { string? Busy(); }

/// <summary>
/// Check → download → verify (signature over SHA256SUMS with a key built into the app, then the archive's SHA-256)
/// → stage → install on restart. [2026-12-04] Install and "go back" only write a plan; the update helper swaps the files after
/// the Client has closed (<see cref="UpdateApply"/>), because Windows won't move a folder that holds the running program.
/// Only the program's own files are ever moved: never cardserver.json, the data folder, cards or databases.
/// </summary>
public sealed class Updater
{
    public const string PreviousDir = "previous";
    private readonly string _appDir, _work;
    private readonly IUpdateGuard _guard;
    private readonly LogFeed? _log;
    private readonly HttpClient _http;
    private readonly IReadOnlyList<string>? _keys;
    /// <summary>The keys given at construction (tests); null = the compiled-in ones.</summary>
    public IReadOnlyList<string>? CustomKeys => _keys;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public AppVersion Current { get; }
    public string? Rid { get; }
    private UpdateStatus _status;
    private ReleaseInfo? _pending;
    public event Action? Changed;
    /// <summary>[2026-12-02] Raised after a feed manifest's signature verified: (the exact manifest bytes, its signature text, its releases).
    /// The hook updater and the allowed-hooks list read the same manifest, so a check costs one fetch.</summary>
    public event Action<byte[], string, IReadOnlyList<ManifestRelease>>? ManifestRead;
    /// <summary>The HTTP client used for the feed (shared with the hook updater so tests and proxies behave the same).</summary>
    public HttpClient Http => _http;
    public long MaxDownloadBytes { get; init; } = 400L * 1024 * 1024;

    /// <summary>[2026-12-10 update banner] <paramref name="checkOnly"/>: a copy that can't replace its own files (AppImage, Flatpak,
    /// AUR / distro package, a developer build) only looks for a newer release to show the banner. It never repairs, finishes or
    /// clears an update swap, so it doesn't touch the program folder or an update plan.</summary>
    public Updater(string appDir, string dataDir, IUpdateGuard guard, LogFeed? log = null, AppVersion? current = null, string? rid = null,
        HttpMessageHandler? handler = null, IReadOnlyList<string>? trustedKeys = null, bool checkOnly = false)
    {
        _appDir = Path.GetFullPath(appDir); _work = Path.Combine(dataDir, "updates"); _guard = guard; _log = log;
        Current = current ?? AppVersion.Current(); Rid = rid ?? ReleaseFeed.CurrentRid(); _keys = trustedKeys;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("exvs2-client/" + Current);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        // [2026-12-04] finish or undo a swap that was stopped part way, and show what a failed start put back
        if (!checkOnly && UpdateRecovery.RepairInterruptedSwap(_appDir, dataDir, Environment.ProcessPath) is { } repaired) _log?.Warn("update", repaired);
        // [2026-12-04] a plan the helper never carried out (older than a couple of minutes) and helper copies that have finished
        if (!checkOnly && UpdateApply.ReadPlan(dataDir) is { } stale && DateTimeOffset.Now - stale.At > TimeSpan.FromMinutes(2))
        { UpdateApply.ClearPlan(dataDir); _log?.Warn("update", $"Version {stale.Version} was ready to install but wasn't installed. Check for updates to try again."); }
        try
        {
            if (!checkOnly && Directory.Exists(_work))
                foreach (var h in Directory.GetDirectories(_work, UpdateApply.HelperPrefix + "*"))
                    try { Directory.Delete(h, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // still running: next start
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var note = checkOnly ? null : UpdateRecovery.TakeNote(dataDir);
        if (note is not null) _log?.Warn("update", note);
        _status = new(UpdateState.Idle, note ?? "Not checked yet.", Current.ToString(), null, null, false, null, null, PreviousVersion());
        if (ReadyVersion() is { } rv && AppVersion.TryParse(rv, out var v) && v > Current)
            _status = _status with { State = UpdateState.Ready, Available = rv, Message = $"Version {rv} is downloaded and verified." };
    }

    public const string NoReleases = "No releases yet.";
    private string? _manifestSha;
    private byte[]? _manifestBytes;
    private string? _manifestSig;
    public UpdateStatus Status => _status;
    private void Set(UpdateStatus s) { _status = s with { Previous = PreviousVersion() }; try { Changed?.Invoke(); } catch { } }
    private void Set(UpdateState st, string msg) => Set(_status with { State = st, Message = msg });

    /// <summary>Feed URLs must be https, except plain http to this PC (tests, a local mirror).</summary>
    public static bool FeedAllowed(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || (u.Scheme == "http" && (u.IsLoopback || u.Host == "localhost")));

    public async Task<UpdateStatus> CheckAsync(UpdateSettings s, CancellationToken ct = default)
    {
        if (_handedOff) return _status;   // the Client is closing for the update
        if (s.Mode == UpdateMode.Off) { Set(UpdateState.Off, "Updates are off."); return _status; }
        // [2026-12-04] a blank saved feed (every earlier build saved one) follows the build's feed
        if (string.IsNullOrWhiteSpace(s.FeedUrl) && ReleaseFeed.DefaultFeed.Length > 0)
            s = new UpdateSettings { Channel = s.Channel, Mode = s.Mode, FeedUrl = ReleaseFeed.DefaultFeed, CheckHours = s.CheckHours, CheckOnStart = s.CheckOnStart, Notify = s.Notify };
        // [2026-11-19] no release channel yet: don't contact the built-in feed, and say so plainly
        if (string.IsNullOrWhiteSpace(s.FeedUrl) || (!ReleaseManifest.ChannelLive && ReleaseFeed.IsGitHubReleasesApi(s.FeedUrl)))
        { Set(_status with { State = UpdateState.NoReleases, Message = NoReleases, Available = null, Notes = null, CheckedAt = DateTimeOffset.Now }); return _status; }
        if (Rid is null) { Set(UpdateState.Failed, "There are no update builds for this system."); return _status; }
        if (!FeedAllowed(s.FeedUrl)) { Set(UpdateState.Failed, "The update feed must be an https address."); return _status; }
        // [2026-11-24 security audit M4] a build without a release key can't verify anything: say so, don't fetch
        if ((_keys ?? UpdateSignature.TrustedKeys).Count == 0) { Set(UpdateState.Failed, UpdateSignature.NoKeyMessage); return _status; }
        await _gate.WaitAsync(ct);
        try
        {
            if (_status.State is UpdateState.Ready)
            {
                // a downloaded Client update keeps waiting for its install; the feed's hook list and hook release are still refreshed
                if (ReleaseManifest.IsManifestUrl(s.FeedUrl)) await RefreshManifestOnlyAsync(s.FeedUrl, ct);
                return _status;
            }
            Set(UpdateState.Checking, "Checking for updates…");
            string json;
            try
            {
                using var resp = await _http.GetAsync(s.FeedUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) { Set(_status with { State = UpdateState.NoReleases, Message = NoReleases, CheckedAt = DateTimeOffset.Now }); return _status; }
                if (!resp.IsSuccessStatusCode) { Set(_status with { State = UpdateState.Failed, Message = $"The update feed answered {(int)resp.StatusCode}.", CheckedAt = DateTimeOffset.Now }); return _status; }
                json = await ReadLimited(resp, 4 * 1024 * 1024, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            { Set(_status with { State = UpdateState.Failed, Message = "Couldn't reach the update feed.", CheckedAt = DateTimeOffset.Now }); return _status; }
            IReadOnlyList<ReleaseInfo> list;
            _manifestSha = null;
            if (ReleaseManifest.IsManifestUrl(s.FeedUrl))
            {
                // the signed manifest: verify its signature before reading anything in it
                byte[] sig;
                try { sig = await Fetch(s.FeedUrl + ReleaseManifest.SigSuffix, 64 * 1024, ct); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                { Set(_status with { State = UpdateState.Failed, Message = "The release manifest has no signature.", CheckedAt = DateTimeOffset.Now }); return _status; }
                var mbytes = System.Text.Encoding.UTF8.GetBytes(json); var msig = System.Text.Encoding.UTF8.GetString(sig);
                _manifestBytes = mbytes; _manifestSig = msig;
                var m = ReleaseManifest.Read(mbytes, msig, _keys);
                if (m is null) { Set(_status with { State = UpdateState.Failed, Message = "The release manifest's signature is not valid, so it was ignored.", CheckedAt = DateTimeOffset.Now }); return _status; }
                try { ManifestRead?.Invoke(mbytes, msig, m); } catch (Exception ex) when (ex is not OperationCanceledException) { _log?.Warn("update", "hook / allowed-hooks check failed: " + ex.GetType().Name); }
                if (!m.Any(r => r.Component == "client") && m.Any(r => r.Component == "hook"))
                { _pending = null; Set(_status with { State = UpdateState.UpToDate, Message = $"Up to date ({Current}, {s.Channel}).", Available = null, Notes = null, CheckedAt = DateTimeOffset.Now }); return _status; }
                if (!m.Any(r => r.Component == "client")) { Set(_status with { State = UpdateState.NoReleases, Message = NoReleases, CheckedAt = DateTimeOffset.Now }); return _status; }
                var mp = ReleaseManifest.Pick(m, "client", s.Channel, Current, Rid);
                if (mp is not null)
                {
                    var a = mp.Assets.First(x => x.Rid == Rid);
                    _manifestSha = a.Sha256;
                    list = new[] { new ReleaseInfo(mp.Version, "v" + mp.Version, mp.Prerelease, mp.Notes, mp.Published, new[] { new ReleaseAsset(ReleaseFeed.ArchiveName(Rid), a.Url, a.Size) }, null) };
                }
                else list = Array.Empty<ReleaseInfo>();
            }
            else
            {
                try { list = ReleaseFeed.Parse(json); } catch (JsonException) { Set(UpdateState.Failed, "The update feed isn't valid."); return _status; }
                if (list.Count == 0) { Set(_status with { State = UpdateState.NoReleases, Message = NoReleases, Available = null, Notes = null, CheckedAt = DateTimeOffset.Now }); return _status; }
            }
            var pick = _manifestSha is not null ? list[0] : ReleaseFeed.Pick(list, s.Channel, Current, Rid);
            // After a revert, don't offer (or auto-install) the same version again; a newer one is fine.
            if (pick is not null && SkippedVersion() is { } skip && pick.Version <= skip)
            {
                _pending = null;
                Set(_status with { State = UpdateState.UpToDate, Message = $"Version {pick.Version} was taken off this PC, so it is skipped; waiting for a newer one.", Available = null, Notes = null, CheckedAt = DateTimeOffset.Now });
                return _status;
            }
            _pending = pick;
            if (pick is null) { Set(_status with { State = UpdateState.UpToDate, Message = $"Up to date ({Current}, {s.Channel}).", Available = null, Notes = null, CheckedAt = DateTimeOffset.Now }); return _status; }
            Set(_status with { State = UpdateState.Available, Message = $"Version {pick.Version} is available{(pick.Prerelease ? " (pre-release)" : "")}.", Available = pick.Version.ToString(), Notes = Trim(pick.Notes), Prerelease = pick.Prerelease, Page = pick.Page, CheckedAt = DateTimeOffset.Now });
            _log?.Info("update", $"update available: {pick.Version}{(pick.Prerelease ? " (pre-release)" : "")}");
            return _status;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Fetches and verifies the manifest and raises <see cref="ManifestRead"/>; never changes the Client update status.</summary>
    private async Task RefreshManifestOnlyAsync(string url, CancellationToken ct)
    {
        try
        {
            var body = await Fetch(url, 4 * 1024 * 1024, ct);
            var sigBytes = await Fetch(url + ReleaseManifest.SigSuffix, 64 * 1024, ct);
            var sig = System.Text.Encoding.UTF8.GetString(sigBytes);
            if (ReleaseManifest.Read(body, sig, _keys) is { } m) ManifestRead?.Invoke(body, sig, m);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException) { }
    }

    private static string Trim(string notes) => notes.Length > 20_000 ? notes[..20_000] + "…" : notes;

    private static async Task<string> ReadLimited(HttpResponseMessage r, long max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await CopyLimited(await r.Content.ReadAsStreamAsync(ct), ms, max, ct);
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task CopyLimited(Stream from, Stream to, long max, CancellationToken ct)
    {
        var buf = new byte[81920]; long total = 0; int n;
        while ((n = await from.ReadAsync(buf, ct)) > 0)
        {
            total += n;
            if (total > max) throw new IOException("download is larger than allowed");
            await to.WriteAsync(buf.AsMemory(0, n), ct);
        }
    }

    private async Task<byte[]> Fetch(string url, long max, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        using var ms = new MemoryStream();
        await CopyLimited(await resp.Content.ReadAsStreamAsync(ct), ms, max, ct);
        return ms.ToArray();
    }

    /// <summary>Downloads, verifies and stages the available release. Nothing in the program folder changes.</summary>
    public async Task<UpdateStatus> DownloadAsync(CancellationToken ct = default)
    {
        if (_handedOff) return _status;
        await _gate.WaitAsync(ct);
        var rel = _pending;
        try
        {
            if (rel is null || Rid is null) { Set(UpdateState.Failed, "Check for updates first."); return _status; }
            var asset = ReleaseFeed.AssetFor(rel, Rid)!;
            var manifestSha = _manifestSha;
            var sumsA = rel.Assets.FirstOrDefault(a => a.Name == ReleaseFeed.SumsName);
            var sigA = rel.Assets.FirstOrDefault(a => a.Name == ReleaseFeed.SigName);
            if (manifestSha is null && (sumsA is null || sigA is null)) { Set(UpdateState.Failed, "The release has no signature."); return _status; }
            Set(UpdateState.Downloading, $"Downloading {rel.Version}…");
            var dir = Path.Combine(_work, rel.Version.ToString());
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            byte[] sums, sig, archive;
            _ = sums = sig = Array.Empty<byte>();
            try
            {
                string? expected;
                if (manifestSha is not null) expected = manifestSha;   // from the signed manifest
                else
                {
                    sums = await Fetch(sumsA!.Url, 1024 * 1024, ct);
                    sig = await Fetch(sigA!.Url, 64 * 1024, ct);
                    if (!UpdateSignature.Verify(sums, System.Text.Encoding.UTF8.GetString(sig), _keys))
                        return Fail(dir, "The update's signature is not valid, so it was not installed.");
                    expected = UpdateSignature.ParseSums(sums).GetValueOrDefault(asset.Name);
                }
                if (expected is null) return Fail(dir, "The update's checksum list doesn't include this system's build.");
                archive = await Fetch(asset.Url, MaxDownloadBytes, ct);
                if (Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant() != expected)
                    return Fail(dir, "The downloaded update doesn't match its checksum, so it was not installed.");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            { return Fail(dir, "The download failed (" + ex.GetType().Name + "). It will be tried again later."); }

            var staged = Path.Combine(dir, "staged");
            try { Extract(asset.Name, archive, staged); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { return Fail(dir, "The update archive couldn't be unpacked: " + ex.Message); }
            // [2026-12-02] remember what was verified, so Install can tell if the staged files were changed afterwards
            if (!StagedVersionMatches(staged, rel.Version))
                return Fail(dir, "The downloaded update's version doesn't match this release, so it was not installed.");
            var files = StagedHashes(staged);
            File.WriteAllText(Path.Combine(_work, "ready.json"), JsonSerializer.Serialize(new { version = rel.Version.ToString(), dir, files }));
            try
            {
                if (sums.Length > 0) File.WriteAllBytes(Path.Combine(_work, "verified.sums"), sums);
                if (sig.Length > 0) File.WriteAllBytes(Path.Combine(_work, "verified.sig"), sig);
                File.WriteAllLines(Path.Combine(_work, "verified.keys"), _keys ?? UpdateSignature.TrustedKeys);
                if (manifestSha is not null)
                {
                    File.WriteAllText(Path.Combine(_work, "verified.manifest.sha"), manifestSha);
                    File.WriteAllText(Path.Combine(_work, "verified.version"), rel.Version.ToString());
                    if (_manifestBytes is not null) File.WriteAllBytes(Path.Combine(_work, "verified.manifest"), _manifestBytes);
                    if (_manifestSig is not null) File.WriteAllText(Path.Combine(_work, "verified.manifest.sig"), _manifestSig);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Set(_status with { State = UpdateState.Ready, Message = $"Version {rel.Version} is downloaded and verified." });
            _log?.Info("update", $"update {rel.Version} downloaded and verified (signature + SHA-256)");
            return _status;
        }
        finally { _gate.Release(); }
    }

    private UpdateStatus Fail(string dir, string msg)
    {
        try { Directory.Delete(dir, true); } catch { }
        _log?.Warn("update", msg);
        Set(UpdateState.Failed, msg);
        return _status;
    }

    /// <summary>Program files an update may replace. Everything else (settings, data, databases) is left alone.</summary>
    public static bool IsProgramFile(string name) =>
        name is "README-CLIENT.md" or "cardserver.example.json" or "VERSION.txt"
        || ((name.StartsWith("exvs2-client", StringComparison.Ordinal) || name.StartsWith("exvs2-card-server", StringComparison.Ordinal))
            && (name is "exvs2-client" or "exvs2-client.exe" or "exvs2-card-server" or "exvs2-card-server.exe" or "exvs2-card-server.runtimeconfig.json"));

    /// <summary>Unpacks only program files from the archive's top folder; refuses links and anything outside it.</summary>
    public static void Extract(string assetName, byte[] archive, string to)
    {
        Directory.CreateDirectory(to);
        void Take(string entryPath, Func<Stream> open, UnixFileMode? mode, bool dispose = true)
        {
            var parts = entryPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Any(p => p is "." or "..")) return;
            string dest;
            if (parts.Length == 2)
            {
                var name = parts[1];
                if (!IsProgramFile(name)) return;
                dest = Path.Combine(to, name);
            }
            else if (parts.Length == 3 && parts[1] == "native" && parts[2] == "libexvs2reuse.so")
            {
                Directory.CreateDirectory(Path.Combine(to, "native"));
                dest = Path.Combine(to, "native", "libexvs2reuse.so");
            }
            else return; // "exvs2-client-<rid>/<file>" or the Linux reuse shim only
            var src = open();
            try { using var f = File.Create(dest); src.CopyTo(f); } finally { if (dispose) src.Dispose(); }   // a tar entry's stream belongs to the reader
            var leaf = Path.GetFileName(dest);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dest, mode is { } m && (m & UnixFileMode.UserExecute) != 0 || !leaf.Contains('.')
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        if (assetName.EndsWith(".zip", StringComparison.Ordinal))
        {
            using var z = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
            foreach (var e in z.Entries) if (!e.FullName.EndsWith('/')) Take(e.FullName, e.Open, null);
        }
        else
        {
            using var gz = new GZipStream(new MemoryStream(archive), CompressionMode.Decompress);
            using var tar = new TarReader(gz);
            TarEntry? e;
            while ((e = tar.GetNextEntry()) is not null)
                if (e.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile && e.DataStream is { } ds) Take(e.Name, () => ds, e.Mode, dispose: false);
        }
        var exe = OperatingSystem.IsWindows() ? "exvs2-client.exe" : "exvs2-client";
        if (!File.Exists(Path.Combine(to, exe)) && !File.Exists(Path.Combine(to, "exvs2-client.exe")) && !File.Exists(Path.Combine(to, "exvs2-client")))
            throw new InvalidDataException("the archive has no exvs2-client program");
    }

    string? VerifiedMaterialChanged()
    {
        try
        {
            var sumsPath = Path.Combine(_work, "verified.sums");
            var sigPath = Path.Combine(_work, "verified.sig");
            if (!File.Exists(sumsPath) || !File.Exists(sigPath))
            {
                var msha = Path.Combine(_work, "verified.manifest.sha");
                var mbody = Path.Combine(_work, "verified.manifest");
                var msig = Path.Combine(_work, "verified.manifest.sig");
                if (!File.Exists(msha) || !File.Exists(mbody) || !File.Exists(msig)) return "signature";
                var body = File.ReadAllBytes(mbody);
                if (ReleaseManifest.Read(body, File.ReadAllText(msig), _keys) is null) return "signature";
                var want = File.ReadAllText(msha).Trim();
                return want.Length == 64 ? null : "signature";
            }
            var sums = File.ReadAllBytes(sumsPath);
            var sig = File.ReadAllText(sigPath);
            return UpdateSignature.Verify(sums, sig, _keys) ? null : "signature";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "unreadable"; }
    }

    private string? ReadyVersion()
    {
        try { var f = Path.Combine(_work, "ready.json"); return File.Exists(f) ? JsonDocument.Parse(File.ReadAllText(f)).RootElement.GetProperty("version").GetString() : null; }
        catch { return null; }
    }

    private AppVersion? SkippedVersion()
    {
        try { var f = Path.Combine(_work, "skip.txt"); return File.Exists(f) && AppVersion.TryParse(File.ReadAllText(f).Trim(), out var v) ? v : null; }
        catch { return null; }
    }

    public string? PreviousVersion()
    {
        try { var f = Path.Combine(_appDir, PreviousDir, "version.txt"); return File.Exists(f) ? File.ReadAllText(f).Trim() : null; }
        catch { return null; }
    }

    public string AppDir => _appDir;
    public string DataDir => Path.GetDirectoryName(_work)!;
    private volatile bool _handedOff;
    /// <summary>[2026-12-04] True once an install or "go back" was handed to the update helper; the Client is about to close.</summary>
    public bool HandedOff => _handedOff;
    public const string HandOffMessage = "Updating, the Client will restart…";
    public const string AlreadyUpdating = "The update is already being installed; the Client will restart in a moment.";

    /// <summary>
    /// [2026-12-04] Checks the downloaded update again and hands it to the update helper (<see cref="UpdateApply"/>): this only writes
    /// the plan. The caller then closes the Client; the helper replaces the files once it has exited and starts it again.
    /// Returns null when handed off, else a plain one-line reason.
    /// </summary>
    public string? Install()
    {
        if (_handedOff) return AlreadyUpdating;
        var busy = _guard.Busy();
        if (busy is not null) return "Not now: " + busy + ".";
        if (!_gate.Wait(0)) return "An update check or download is still running; try again in a moment.";
        try { return InstallCore(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var m = "The update couldn't be prepared (" + ex.Message + "). Nothing was changed.";
            Set(UpdateState.Failed, m); return m;
        }
        finally { _gate.Release(); }
    }

    private string? InstallCore()
    {
        if (_handedOff) return AlreadyUpdating;
        var rv = ReadyVersion();
        if (rv is null || !AppVersion.TryParse(rv, out _)) return "No verified update is downloaded.";
        var staged = Path.Combine(_work, rv, "staged");
        if (!Directory.Exists(staged)) return "The downloaded update is missing; check again.";
        // [2026-12-02] re-check the staged files against what the signature and checksum verified at download time
        if (!StagedVersionMatches(staged, AppVersion.Parse(rv)))
        {
            try { File.Delete(Path.Combine(_work, "ready.json")); Directory.Delete(Path.Combine(_work, rv), true); } catch { }
            Set(UpdateState.Failed, "The downloaded update's version doesn't match this release, so it was discarded.");
            return _status.Message;
        }
        if (VerifiedMaterialChanged() is { } badSig)
        {
            try { File.Delete(Path.Combine(_work, "ready.json")); Directory.Delete(Path.Combine(_work, rv), true); } catch { }
            _log?.Warn("update", "staged update signature couldn't be checked again (" + badSig + "); the update was discarded");
            Set(UpdateState.Failed, "The downloaded update was changed after it was checked, so it was discarded. Check for updates again.");
            return _status.Message;
        }
        if (UpdateApply.StagedFilesChanged(_work, staged) is { } changed)
        {
            try { File.Delete(Path.Combine(_work, "ready.json")); Directory.Delete(Path.Combine(_work, rv), true); } catch { }
            _log?.Warn("update", "staged update files changed after they were verified (" + changed + "); the update was discarded");
            Set(UpdateState.Failed, "The downloaded update was changed after it was checked, so it was discarded. Check for updates again.");
            return _status.Message;
        }
        UpdateApply.WritePlan(DataDir, new UpdateApply.Plan(UpdateApply.KindInstall, rv, Current.ToString(), DateTimeOffset.Now));
        _handedOff = true;
        _log?.Info("update", $"Installing {rv}: the Client closes, its files are replaced, and it starts again.");
        Set(_status with { State = UpdateState.Installing, Message = HandOffMessage });
        return null;
    }

    /// <summary>Goes back to the previous version (the current one is kept as the new "previous"), through the update helper like <see cref="Install"/>.</summary>
    public string? Revert()
    {
        if (_handedOff) return AlreadyUpdating;
        var busy = _guard.Busy();
        if (busy is not null) return "Not now: " + busy + ".";
        if (!_gate.Wait(0)) return "An update check or download is still running; try again in a moment.";
        try
        {
            var pv = PreviousVersion();
            if (pv is null || !Directory.Exists(Path.Combine(_appDir, PreviousDir))) return "There is no previous version to go back to.";
            UpdateApply.WritePlan(DataDir, new UpdateApply.Plan(UpdateApply.KindGoBack, pv, Current.ToString(), DateTimeOffset.Now));
            _handedOff = true;
            _log?.Info("update", $"Going back to {pv}: the Client closes, its files are replaced, and it starts again.");
            Set(_status with { State = UpdateState.Installing, Message = $"Going back to {pv}, the Client will restart…", Available = null });
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Couldn't go back (" + ex.Message + "). Nothing was changed.";
        }
        finally { _gate.Release(); }
    }

    /// <summary>The Client couldn't hand off after all (the helper didn't start): forget the plan so it can be tried again.</summary>
    public void CancelHandOff(string why)
    {
        UpdateApply.ClearPlan(DataDir);
        _handedOff = false;
        Set(UpdateState.Failed, why);
    }

    internal static Dictionary<string, string> StagedHashes(string staged)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in Directory.GetFiles(staged))
            files[Path.GetFileName(f)] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))).ToLowerInvariant();
        var shim = Path.Combine(staged, "native", "libexvs2reuse.so");
        if (File.Exists(shim))
            files["native/libexvs2reuse.so"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(shim))).ToLowerInvariant();
        return files;
    }

    /// <summary>True when the staged files name the claimed version. A missing stamp fails closed.</summary>
    internal static bool StagedVersionMatches(string staged, AppVersion claimed)
    {
        try
        {
            var vf = Path.Combine(staged, "VERSION.txt");
            if (File.Exists(vf) && AppVersion.TryParse(File.ReadAllText(vf).Trim().Split('\n')[0], out var got))
                return got == claimed;
            foreach (var name in new[] { "exvs2-client", "exvs2-client.exe" })
            {
                var p = Path.Combine(staged, name);
                if (!File.Exists(p)) continue;
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(p).ProductVersion;
                if (AppVersion.TryParse(info, out var pv)) return pv == claimed;
            }
            return false;
        }
        catch (Exception) { return false; }
    }
}
