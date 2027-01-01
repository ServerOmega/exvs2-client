using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Security.Secrets;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Logging;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Local.Presence;

namespace Exvs2.CardServer.Web;

/// <summary>The player-side Client: card server + web UI + one built-in LM/relay + a single log feed.</summary>
public sealed class ClientRuntime : IAsyncDisposable, Exvs2.CardServer.Local.Update.IUpdateGuard
{
    public LoadedConfig Config { get; private set; }
    public ClientSettings Settings { get; }
    /// <summary>[2026-11-23] Stable id for this Client install (data folder). The web UI scopes Recent cards with it.
    /// Never derived from secrets.</summary>
    public string InstallId { get; }
    public LogFeed Log { get; } = new();
    public LmModule Lm { get; }
    /// <summary>[2026-12-02 auto network] Keeps the cab, LM and firewall matched to the network this PC is on.</summary>
    public ClientAutoNetwork AutoNetwork { get; }
    /// <summary>[2026-12-09] The cab's own check that it can reach the matchmaker's STUN server (Home health line).</summary>
    public ClientCabLink CabLink { get; }
    /// <summary>[2026-12-05] Opens the router port of each running cab (UPnP, PCP, NAT-PMP) and removes it when the cab stops.</summary>
    public ClientPortMap PortMap { get; }
    public MatchmakerProbe Matchmaker { get; } = new();
    public GameFolderService Games { get; }
    /// <summary>Timestamped hook and config copies under each game folder's exvs2-backups/.</summary>
    public FolderBackups Backups { get; }
    public ExePatchService Patches { get; }
    public WebSecurity Security { get; }
    public ServerBook Servers { get; }
    /// <summary>[2026-11-22 tag keys] This Client's own key per saved server (asks the matchmaker when none is saved).</summary>
    public ClientTagKeys TagKeys { get; set; }
    /// <summary>[2026-11-20 launcher counts] Live online / searching / playing per master-list server (the Client window).</summary>
    public ServerCounts MasterCounts { get; }
    /// <summary>[2026-11-20] The hook DLL (shipped in hook\ next to the Client) per game folder. Settable for tests.</summary>
    HookDllSettings _hooks = new();
    public HookDllSettings Hooks
    {
        get => _hooks;
        set
        {
            _hooks = value ?? new();
            if (Backups is not null) _hooks.Catalog ??= Backups;
            _hooks.LockNetcode = true;   // [2026-12-15] netcode is always locked: no player or operator can change the netcode fingerprint
            if (Settings is not null)
            {
                _hooks.MicroDupSend = Settings.MicroDupSend;
                _hooks.SharedInputDelay = Settings.SharedInputDelay;
            }
        }
    }
    /// <summary>Set at start (and after hook installs) when the Client is already on a matchmaking server but a folder lacks an official hook. The Client is not disconnected automatically.</summary>
    public string? HookOnlineWarning { get; private set; }
    /// <summary>[2026-12-02 item 3] Test seam only (internal; nothing in the Client sets it): older tests use an old-server
    /// import as a fixture and sign in with the fixture's codes. Real imports always put each card on a new card id.</summary>
    internal bool ImportKeepsCardIdsForTests { get; set; }
    /// <summary>[2026-12-06] Which cabs count as running when an import hands an imported card to a cab (tests replace it).</summary>
    internal Exvs2.CardServer.Local.GameFiles.ICabRunningCheck CabRunning { get; set; } = new Exvs2.CardServer.Local.GameFiles.CabRunningCheck();
    /// <summary>[2026-12-02 auto network] Watch for network changes (on by default). Tests turn it off so a test never reacts to this machine's real network.</summary>
    internal bool WatchNetwork { get; set; } = true;
    /// <summary>
    /// When true (the default), adding a matchmaker or master list URL probes HTTPS first. Tests turn this off
    /// so existing fixtures do not wait on the network; tests of this behaviour turn it back on.
    /// </summary>
    public bool PreferHttpsOnAdd { get; set; } = true;

    /// <summary>One-line note from the last Auto HTTPS re-check (upgrade or HTTP fallback). Empty when nothing changed.</summary>
    public string? HttpsNote { get; internal set; }

    /// <summary>The pending "Connect without encryption?" prompt, if Auto HTTPS stayed down and HTTP still answers.</summary>
    public HttpsFallbackPrompt? HttpsFallbackAsk { get; private set; }

    /// <summary>How long "Not now" hides the prompt. Tests may shorten this.</summary>
    internal TimeSpan HttpsFallbackAskCooldown { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Clock for the prompt cooldown. Tests replace this.</summary>
    internal Func<DateTimeOffset> HttpsClock { get; set; } = () => DateTimeOffset.UtcNow;

    private readonly Dictionary<string, DateTimeOffset> _httpsFallbackLater = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HttpsHealth> _httpsHealth = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Real TLS failures in a row before the prompt, when HTTPS has not answered for this server recently.</summary>
    internal const int TlsFailuresBeforeAsk = 1;
    /// <summary>Real TLS failures in a row before the prompt, when HTTPS answered for this server recently.</summary>
    internal const int TlsFailuresBeforeAskAfterRecentHttps = 3;
    /// <summary>"Recently" for the HTTPS answer that raises the TLS failures needed before the prompt.</summary>
    internal static readonly TimeSpan RecentHttpsWindow = TimeSpan.FromMinutes(30);
    /// <summary>One plain line while a saved HTTPS server is not answering and the Client keeps retrying it.</summary>
    public const string ReconnectingText = "Reconnecting";
    /// <summary>"Reconnecting" while the active saved HTTPS server is not answering and no prompt is shown; null otherwise.</summary>
    public string? HttpsReconnecting { get; private set; }
    private DateTimeOffset _nextHttpsFailCheck = DateTimeOffset.MinValue;
    private TimeSpan _httpsFailBackoff = TimeSpan.Zero;
    private DateTimeOffset _nextHttpsRecheck = DateTimeOffset.UtcNow.AddMinutes(5);
    private int _httpsStartupChecks;
    /// <summary>
    /// Tests replace the HTTPS-first probe. The first argument is the URL to check; the second is true for a
    /// master list base URL and false for a matchmaker URL. Null (production) uses the built-in probe.
    /// </summary>
    public Func<string, bool, CancellationToken, Task<bool>>? HttpsFirstProbe { get; set; }
    /// <summary>
    /// Tests replace the HTTPS-first probe with one that also says why HTTPS did not answer (TLS failure or a passing
    /// problem). Takes precedence over <see cref="HttpsFirstProbe"/>, whose failures count as passing problems.
    /// </summary>
    public Func<string, bool, CancellationToken, Task<HttpsProbeOutcome>>? HttpsFirstOutcomeProbe { get; set; }
    public Exvs2.CardServer.Local.Update.Updater? Updater { get; private set; }
    /// <summary>[2026-12-10 update banner] For a copy that can't update itself (AppImage, Flatpak, AUR / distro package, developer
    /// build): an updater that only checks the signed feed, so the banner can say a newer version is out. Never downloads or installs.</summary>
    public Exvs2.CardServer.Local.Update.Updater? UpdateChecker { get; private set; }
    /// <summary>The updater whose status the banner reads: the self-updater, else the check-only one.</summary>
    public Exvs2.CardServer.Local.Update.Updater? BannerSource => Updater ?? UpdateChecker;
    /// <summary>How this Client was installed (portable, AppImage, Flatpak, AUR / distro package).</summary>
    public AppInstall Install { get; set; } = AppInstall.FromEnvironment();

    /// <summary>[2026-12-13] Online play is off while this Client is out of date (a newer release is out, or a matchmaker said so). See <see cref="Exvs2.CardServer.Local.Update.OutdatedClient"/>.</summary>
    public ClientOutdatedGate Outdated { get; }
    /// <summary>[2026-12-16] Ban and timeout notices from the matchmaker. Null lines mean this PC is not blocked.</summary>
    public ClientModeration Moderation { get; }
    /// <summary>[2026-12-02] Signed allowed-hooks list (update feed and matchmaker); consulted by <see cref="HookTrust.Official"/>.</summary>
    public Exvs2.CardServer.Local.Update.AllowedHooksStore AllowedHooks { get; private set; } = null!;
    /// <summary>[2026-12-02] Hook-only updates from the signed feed (null until the Client has a self-updating feed).</summary>
    public Exvs2.CardServer.Local.Update.HookUpdater? HookUpdate { get; private set; }
    /// <summary>[2026-12-02] What is running that blocks an update (other Clients, cabs, the LM). Tests replace it.</summary>
    public Func<IReadOnlyList<Exvs2.CardServer.Local.Update.Blocker>> ProcessScan { get; set; } = () => Exvs2.CardServer.Local.Update.ProcessGuard.Scan();
    /// <summary>Raised after an update or revert swapped the program files: start the new program and exit.</summary>
    public event Action? RestartRequested;
    private volatile bool _importing;
    public bool Importing { get => _importing; set => _importing = value; }

    /// <summary>
    /// Self-update only for the published single-file programs (exvs2-client / exvs2-card-server with no .dll beside
    /// them), so a developer build folder is never rewritten.
    /// </summary>
    public static bool CanSelfUpdate(out string appDir) => CanSelfUpdate(out appDir, null);

    /// <summary>
    /// True only for a portable single-file release that can replace its own files. AppImage, Flatpak and
    /// distro / AUR packages update through the package manager instead (see <see cref="AppInstall"/>).
    /// </summary>
    public static bool CanSelfUpdate(out string appDir, AppInstall? install)
    {
        install ??= AppInstall.FromEnvironment();
        appDir = string.IsNullOrWhiteSpace(install.BaseDirectory) ? AppContext.BaseDirectory : install.BaseDirectory;
        if (install.IsPackaged) return false;
        var exe = install.ProcessPath ?? Environment.ProcessPath;
        if (exe is null) return false;
        var name = Path.GetFileNameWithoutExtension(exe);
        if (name is not ("exvs2-client" or "exvs2-card-server")) return false;
        appDir = Path.GetDirectoryName(exe)!;
        return !File.Exists(Path.Combine(appDir, name + ".dll"));
    }

    /// <summary>[2026-11-20] One condition for importing cards: ok, what it shows, and (when blocked only by time) seconds to wait.</summary>
    public sealed record ImportCheck(string Id, string Label, bool Ok, string Detail, int? RetryInSeconds = null);

    /// <summary>
    /// [2026-11-20] The import guard, one row per condition (the Import page shows them live; the import itself refuses
    /// with the first blocked one). Same conditions as <see cref="Busy"/>, plus the LM's idle-drop countdown for cabs
    /// that were closed but are still counted.
    /// </summary>
    public IReadOnlyList<ImportCheck> ImportChecks()
    {
        var list = new List<ImportCheck>();
        bool procRunning = false;
        string? procWhy = null;
        try
        {
            if (Parity.Cabs.RunningCab() is { } c) { procRunning = true; procWhy = "A cab is running: " + c.TrimEnd('.') + ". Close it."; }
            else if (Exvs2.CardServer.Local.GameFiles.CabRunningCheck.GameProcessFolders().ToList() is { Count: > 0 } fs)
            {
                procRunning = true;
                procWhy = fs[0] is { } f ? "A game is running from " + Path.GetFileName(f.TrimEnd('\\', '/')) + ". Close it." : "A game is running on this PC. Close it.";
            }
        }
        catch { }
        list.Add(new("cabs", "All cabs closed", !procRunning, procRunning ? procWhy! : "No game is running on this PC."));

        var idle = Lm.IdleSeconds;
        var links = Lm.CabLinks();
        var counted = Lm.Status().Cabs;
        if (counted == 0) list.Add(new("lm", "LM has let the cabs go", true, $"No cab is connected to the LM (it lets a closed cab go {idle} s after its last packet)."));
        else if (links.Count == 0) list.Add(new("lm", "LM has let the cabs go", false, $"{counted} cab(s) are connected to the LM. Close them; the LM lets a closed cab go {idle} s after its last packet."));
        else
        {
            static string Seat(LmCabLink l) => l.Seat is { } n ? "Seat " + n : "a cab";
            // a cab that sent something in the last few seconds is still running (on this PC or another one on the LAN)
            var running = links.Where(l => l.QuietSeconds < 5).ToList();
            var wait = links.Max(l => l.DropsInSeconds);
            var parts = links.OrderBy(l => l.Seat ?? 99).Select(l => l.QuietSeconds < 5 ? $"cab on {Seat(l)} is still sending (running)" : $"cab on {Seat(l)} drops in {l.DropsInSeconds}s");
            list.Add(new("lm", "LM has let the cabs go", false, string.Join("; ", parts) + ".", running.Count == 0 ? Math.Max(1, wait) : null));
        }
        string? busy = Games.Busy ? "A game folder is being saved." : Importing ? "Another import is running." : Patches.Applying ? "An exe is being patched."
            : Parity.Cabs.Starting ? "Cabs are being started." : SeatChange.Busy ? "A cab's seat is being changed." : SeatChange.AnyStopping ? "Cabs are being stopped." : null;
        list.Add(new("busy", "Nothing else in progress", busy is null, busy ?? "No cab start, seat change, exe patch or other import is running."));
        return list;
    }

    /// <summary>[2026-11-20] Why an import can't run now, in words for the page; null when it can.</summary>
    public string? ImportBlocked()
    {
        var bad = ImportChecks().Where(c => !c.Ok).ToList();
        if (bad.Count == 0) return null;
        var lm = bad.FirstOrDefault(c => c.Id == "lm");
        if (bad.Count == 1 && lm?.RetryInSeconds is int s)
            return $"Cabs closed recently; the LM releases them {Lm.IdleSeconds} s after their last packet. Try again in {s}s.";
        return string.Join(" ", bad.Select(c => c.Detail));
    }

    // ---- [2026-12-02] update safeguards ----------------------------------------------------------------------------

    private (DateTimeOffset At, IReadOnlyList<Exvs2.CardServer.Local.Update.Blocker> List)? _scanCache;

    /// <summary>Other Clients, cabs and the LM that are running right now (the process list is cached for 2 s unless <paramref name="fresh"/>).</summary>
    public IReadOnlyList<Exvs2.CardServer.Local.Update.Blocker> ProcessBlockers(bool fresh = false)
    {
        if (!fresh && _scanCache is { } c && DateTimeOffset.UtcNow - c.At < TimeSpan.FromSeconds(2)) return c.List;
        IReadOnlyList<Exvs2.CardServer.Local.Update.Blocker> list;
        try { list = ProcessScan(); } catch (Exception ex) when (ex is not OperationCanceledException) { list = Array.Empty<Exvs2.CardServer.Local.Update.Blocker>(); }
        _scanCache = (DateTimeOffset.UtcNow, list);
        return list;
    }

    /// <summary>The Client's own operations that must finish first: a save, an import, a patch, a cab start or seat change, cabs on the LM.</summary>
    private string? InternalBusy()
    {
        if (Games.Busy) return "a game folder is being saved";
        if (Importing) return "cards are being imported";
        if (Patches.Applying) return "an exe is being patched";
        if (Parity.Cabs.Starting) return "cabs are being started";
        if (SeatChange.Busy) return "a cab's seat is being changed";
        if (SeatChange.AnyStopping) return "cabs are being stopped";
        if (Lm.Status().Cabs > 0) return "cabs are connected to the LM";
        return null;
    }

    /// <summary>Cab checks that don't come from the process list (the launcher's own view, any other vsac29*.exe).</summary>
    private string? CabFallbackBusy()
    {
        try
        {
            if (Parity.Cabs.RunningCab() is not null) return "a cab is running";
            if (Exvs2.CardServer.Local.GameFiles.CabRunningCheck.GameProcessFolders().Any()) return "a game is running";
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Update guard: nothing mid-save, no other Client, cab (vsac29_Release.exe) or LM (vsac29_Release_LM.exe) running, with the
    /// processes named so the web UI can say which. Never looks at the private patches folder or data/.
    /// </summary>
    public string? Busy() => Busy(true);

    public string? Busy(bool freshScan)
    {
        if (InternalBusy() is { } r) return r;
        if (Exvs2.CardServer.Local.Update.ProcessGuard.Describe(ProcessBlockers(freshScan)) is { } d) return d;
        return CabFallbackBusy();
    }

    /// <summary>What blocks an update now, split for the web UI: named processes, and anything else (a save, a cab the launcher knows about).</summary>
    public (IReadOnlyList<Exvs2.CardServer.Local.Update.Blocker> Processes, string? Other) UpdateBlockers(bool freshScan = false)
    {
        var procs = ProcessBlockers(freshScan);
        return (procs, InternalBusy() ?? (procs.Count == 0 ? CabFallbackBusy() : null));
    }

    /// <summary>For tests: use this updater instead of the self-update one.</summary>
    public void UseUpdater(Exvs2.CardServer.Local.Update.Updater u)
    {
        Updater = u; u.Changed += () => Changed?.Invoke();
        if (u.CustomKeys is { } ck) AllowedHooks.UseKeys(ck);
        u.ManifestRead += OnManifestRead;
    }

    /// <summary>A verified feed manifest: take its allowed-hooks list (when it has one) and look for a hook release.</summary>
    private void OnManifestRead(byte[] bytes, string sig, IReadOnlyList<Exvs2.CardServer.Local.Update.ManifestRelease> releases)
    {
        try
        {
            switch (AllowedHooks.Apply(bytes, sig))
            {
                case Exvs2.CardServer.Local.Update.AllowedHooksStore.Outcome.Updated: Log.Info("hook", $"Allowed-hooks list updated from the update feed (serial {AllowedHooks.Serial}, {AllowedHooks.Hooks.Count} builds)."); _netCache = null; break;
                case Exvs2.CardServer.Local.Update.AllowedHooksStore.Outcome.Older: Log.Warn("hook", "The update feed's allowed-hooks list is older than the one already held; ignored."); break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log.Warn("hook", "Allowed-hooks list from the feed couldn't be used: " + ex.GetType().Name); }
        EnsureHookUpdater();
        HookUpdate?.OnManifest(releases, Settings.Update.Channel);
    }

    private void EnsureHookUpdater()
    {
        if (HookUpdate is not null || Updater is null) return;
        var h = new Exvs2.CardServer.Local.Update.HookUpdater(Hooks.ShippedDirectory, Config.DataDir, () => Busy(true), Updater.Http, Updater.Current, Log);
        h.Changed += () => Changed?.Invoke();
        h.Installed += OnHookFilesChanged;
        HookUpdate = h;
    }

    /// <summary>The shipped hook files changed (update or revert): push them into game folders that aren't running.</summary>
    private void OnHookFilesChanged()
    {
        _netCache = null;
        _staleCache = null;
        PrepareShippedHooks();
        Changed?.Invoke();
    }

    public string? InstallHookUpdate()
    {
        if (HookUpdate is null) return "Hook updates aren't available for this copy.";
        return HookUpdate.Install();
    }

    public string? RevertHookUpdate()
    {
        if (HookUpdate is null) return "Hook updates aren't available for this copy.";
        return HookUpdate.Revert();
    }

    public string? InstallUpdate()
    {
        if (Updater is null) return "Updates aren't available for this copy (not an installed release build).";
        string? why;
        try { why = Updater.Install(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { why = "The update couldn't be installed (" + ex.Message + "). Nothing was changed."; Log.Warn("update", why); }
        if (why is null) { NoteUiOpen(); RequestRestart(); }
        return why;
    }

    public string? RevertUpdate()
    {
        if (Updater is null) return "Updates aren't available for this copy.";
        string? why;
        try { why = Updater.Revert(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { why = "Couldn't go back (" + ex.Message + "). Nothing was changed."; Log.Warn("update", why); }
        if (why is null) { NoteUiOpen(); RequestRestart(); }
        return why;
    }

    /// <summary>[2026-12-04] True when the Client's own window or a web UI tab was open as an install / "go back" was accepted:
    /// the restarted Client then opens the UI again (an update the player didn't watch, such as an automatic one, doesn't).</summary>
    public bool UiWasOpen { get; private set; }
    private void NoteUiOpen() => UiWasOpen = Tabs.Count("shell") > 0 || Tabs.Count("ui") > 0;

    private void RequestRestart() => _ = Task.Run(async () => { await Task.Delay(500); RestartRequested?.Invoke(); });

    // "Wait until closed": the operator asked for the ready update to be applied by itself once nothing blocks it.
    private volatile bool _waitArmed;
    private Task? _waitLoop;
    private readonly object _waitGate = new();
    /// <summary>Test seam: how long the wait loop sleeps between looks (default 3 s).</summary>
    public TimeSpan WaitPoll { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>Looks in a row that must be quiet before the wait applies the update (default 2, so a cab that is only restarting doesn't race the swap).</summary>
    public int WaitQuietLooks { get; set; } = 2;
    public bool UpdateWaitArmed => _waitArmed;

    private bool UpdatePending() =>
        Updater?.Status.State is Exvs2.CardServer.Local.Update.UpdateState.Available or Exvs2.CardServer.Local.Update.UpdateState.Downloading or Exvs2.CardServer.Local.Update.UpdateState.Ready
        || HookUpdate?.Status.State is Exvs2.CardServer.Local.Update.HookUpdateState.Available or Exvs2.CardServer.Local.Update.HookUpdateState.Downloading or Exvs2.CardServer.Local.Update.HookUpdateState.Ready;

    private bool UpdateReady() =>
        Updater?.Status.State == Exvs2.CardServer.Local.Update.UpdateState.Ready || HookUpdate?.Status.State == Exvs2.CardServer.Local.Update.HookUpdateState.Ready;

    /// <summary>Arms or disarms "wait until closed". Armed: when no other Client, cab or LM is running (twice in a row) the ready hook update is
    /// installed, then the ready Client update (which restarts the Client). It disarms itself once it applied, or when there is nothing to apply.</summary>
    public void SetUpdateWait(bool on)
    {
        lock (_waitGate)
        {
            if (on && !UpdatePending()) throw new ApiException(409, "no_update", "There is no update waiting to be applied.");
            _waitArmed = on;
            if (on && _waitLoop is null) _waitLoop = Task.Run(UpdateWaitLoopAsync);
        }
        Log.Info("update", on ? "Update will be applied when every cab, the LM and other Clients are closed." : "Waiting for the update was cancelled.");
        Changed?.Invoke();
    }

    private async Task UpdateWaitLoopAsync()
    {
        var quiet = 0;
        try
        {
            while (_waitArmed && !_cts.IsCancellationRequested)
            {
                await Task.Delay(WaitPoll, _cts.Token);
                if (!_waitArmed) break;
                if (!UpdatePending()) { _waitArmed = false; break; }
                if (!UpdateReady() || Busy(true) is not null) { quiet = 0; continue; }
                if (++quiet < WaitQuietLooks) continue;
                _waitArmed = false;
                Log.Info("update", "Everything is closed; applying the waiting update.");
                if (HookUpdate?.Status.State == Exvs2.CardServer.Local.Update.HookUpdateState.Ready && InstallHookUpdate() is { } hw) Log.Warn("update", hw);
                if (Updater?.Status.State == Exvs2.CardServer.Local.Update.UpdateState.Ready && InstallUpdate() is { } cw) Log.Warn("update", cw);
                break;
            }
        }
        catch (OperationCanceledException) { }
        finally { lock (_waitGate) _waitLoop = null; _waitArmed = false; Changed?.Invoke(); }
    }

    private DateTimeOffset _nextUpdateCheck = DateTimeOffset.Now.AddSeconds(20);
    private DateTimeOffset _nextInstallTry = DateTimeOffset.MinValue;
    private DateTimeOffset _nextAllowedFetch = DateTimeOffset.Now.AddSeconds(45);
    private string? _allowedFetchedFor;
    private bool _toldUpdate, _toldHook;

    private void Tell(string text)
    {
        if (Settings.Update.Notify) Notify?.Invoke(ClientI18n.Tr(Settings.Language, "EXVS2 Client update"), text);
    }

    public async Task CheckForUpdateNowAsync(CancellationToken ct = default)
    {
        var u = Updater; if (u is null) return;
        var st = await u.CheckAsync(Settings.Update, ct);
        if (st.State == Exvs2.CardServer.Local.Update.UpdateState.Available && Settings.Update.Mode != Exvs2.CardServer.Local.Update.UpdateMode.Off)
            st = await u.DownloadAsync(ct);
        if (HookUpdate is { Status.State: Exvs2.CardServer.Local.Update.HookUpdateState.Available } && Settings.Update.Mode != Exvs2.CardServer.Local.Update.UpdateMode.Off)
            await HookUpdate.DownloadAsync(ct);
        if (st.State == Exvs2.CardServer.Local.Update.UpdateState.Ready && !_toldUpdate)
        {
            _toldUpdate = true;
            Tell(Settings.Update.Mode == Exvs2.CardServer.Local.Update.UpdateMode.Auto
                ? ClientI18n.Format(Settings.Language, "Version {0} is ready. It installs when no cab is running.", st.Available)
                : ClientI18n.Format(Settings.Language, "Version {0} is ready. Install it from the window or the web UI.", st.Available));
        }
        if (HookUpdate is { Status.State: Exvs2.CardServer.Local.Update.HookUpdateState.Ready } hk && !_toldHook)
        {
            _toldHook = true;
            Tell(Settings.Update.Mode == Exvs2.CardServer.Local.Update.UpdateMode.Auto
                ? ClientI18n.Format(Settings.Language, "Hook {0} is ready. It installs when no cab or LM is running.", hk.Status.Available)
                : ClientI18n.Format(Settings.Language, "Hook {0} is ready. Install it from the web UI.", hk.Status.Available));
        }
    }

    /// <summary>Fetches the matchmaker's signed allowed-hooks list (the same signature rules as the feed's) when this Client is on a server.</summary>
    public async Task<bool> FetchAllowedHooksNowAsync(CancellationToken ct = default)
    {
        var url = Config.Config.Matchmaking.MatchUrl;
        if (string.IsNullOrWhiteSpace(url)) return false;
        _allowedFetchedFor = url;
        if (await Parity.Remote.FetchAllowedHooksAsync(url, ct) is not { } got) return false;
        var outcome = AllowedHooks.Apply(got.Json, got.Sig);
        switch (outcome)
        {
            case Exvs2.CardServer.Local.Update.AllowedHooksStore.Outcome.Updated: Log.Info("hook", $"Allowed-hooks list updated from the matchmaking server (serial {AllowedHooks.Serial}, {AllowedHooks.Hooks.Count} builds)."); _netCache = null; break;
            case Exvs2.CardServer.Local.Update.AllowedHooksStore.Outcome.Invalid: Log.Warn("hook", "The matchmaking server's allowed-hooks list has no valid signature; ignored."); break;
            case Exvs2.CardServer.Local.Update.AllowedHooksStore.Outcome.Older: Log.Warn("hook", "The matchmaking server's allowed-hooks list is older than the one already held; ignored."); break;
        }
        return outcome == Exvs2.CardServer.Local.Update.AllowedHooksStore.Outcome.Updated;
    }

    /// <summary>[2026-12-10 update banner] Look for a newer release in the background as soon as the Client starts (the periodic
    /// check used to be the first one, 20 s after start). Never blocks startup. A slow or offline feed gets
    /// <see cref="StartupCheckTimeout"/>, then one quiet log line; no popup.</summary>
    public static readonly TimeSpan StartupCheckTimeout = TimeSpan.FromSeconds(20);

    private async Task StartupUpdateCheckAsync()
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            cts.CancelAfter(StartupCheckTimeout);
            if (Updater is { } self)
            {
                // only the check is timed; a download that follows keeps the normal download timeout
                var st = await self.CheckAsync(Settings.Update, cts.Token);
                if (st.State == Exvs2.CardServer.Local.Update.UpdateState.Available) await CheckForUpdateNowAsync(_cts.Token);
            }
            else if (UpdateChecker is not null) await UpdateChecker.CheckAsync(Settings.Update, cts.Token);
            // checked: the next look is the usual interval (a failed or slow check keeps the earlier 20 s slot)
            if (BannerSource?.Status.CheckedAt is not null && BannerSource.Status.State != Exvs2.CardServer.Local.Update.UpdateState.Failed)
                _nextUpdateCheck = DateTimeOffset.Now.AddHours(Math.Clamp(Settings.Update.CheckHours, 1, 48));
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
        { Log.Info("update", "The update check at start didn't finish in time (offline or slow). It will be tried again later."); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { Log.Info("update", "The update check at start didn't finish (" + ex.GetType().Name + "). It will be tried again later."); }
    }

    // [2026-12-10 update banner] the version dismissed from the top banner, in memory only: it comes back at the next Client start,
    // and right away for a newer version than the one dismissed.
    private string? _bannerDismissed;

    public void DismissUpdateBanner(string? version)
    {
        if (!string.IsNullOrWhiteSpace(version)) _bannerDismissed = version.Trim();
    }

    /// <param name="includeDismissed">True for viewers who aren't the operator: the operator's Dismiss doesn't hide it for them.</param>
    public Exvs2.CardServer.Local.Update.UpdateBannerState UpdateBanner(bool includeDismissed = false)
    {
        var src = BannerSource;
        // [2026-12-13] an out-of-date Client (online play is off) always shows the banner: the "Show a banner" setting and Dismiss don't hide it
        var outdated = Outdated.State();
        var b = Exvs2.CardServer.Local.Update.UpdateBanner.Compute(src?.Status, src?.Current ?? Exvs2.CardServer.Local.Update.AppVersion.Current(),
            Settings.Update.Notify || outdated.Active, Settings.Update.Mode == Exvs2.CardServer.Local.Update.UpdateMode.Off, Updater is not null, Install);
        if (outdated.Active) return Exvs2.CardServer.Local.Update.UpdateBanner.ForOutdated(b, outdated, Install.KindName);
        return !includeDismissed && b.Show && b.Version == _bannerDismissed ? b with { Show = false } : b;
    }

    private async Task UpdateTickAsync()
    {
        if (Settings.Update.Mode == Exvs2.CardServer.Local.Update.UpdateMode.Off) return;
        var url = Config.Config.Matchmaking.MatchUrl;
        if (!string.IsNullOrWhiteSpace(url) && (DateTimeOffset.Now >= _nextAllowedFetch || _allowedFetchedFor != url))
        {
            _nextAllowedFetch = DateTimeOffset.Now.AddHours(Math.Clamp(Settings.Update.CheckHours, 1, 24));
            try { await FetchAllowedHooksNowAsync(_cts.Token); } catch (Exception ex) when (ex is not OperationCanceledException) { Log.Warn("hook", "allowed-hooks check failed: " + ex.GetType().Name); }
        }
        // [2026-12-10 update banner] a copy that can't update itself still re-checks the feed every CheckHours (check only)
        if (Updater is null && UpdateChecker is { } checker && DateTimeOffset.Now >= _nextUpdateCheck)
        {
            _nextUpdateCheck = DateTimeOffset.Now.AddHours(Math.Clamp(Settings.Update.CheckHours, 1, 48));
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                cts.CancelAfter(StartupCheckTimeout);
                await checker.CheckAsync(Settings.Update, cts.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !_cts.IsCancellationRequested) { Log.Info("update", "The update check didn't finish (" + ex.GetType().Name + "). It will be tried again later."); }
        }
        var u = Updater; if (u is null) return;
        if (DateTimeOffset.Now >= _nextUpdateCheck)
        {
            _nextUpdateCheck = DateTimeOffset.Now.AddHours(Math.Clamp(Settings.Update.CheckHours, 1, 48));
            try { await CheckForUpdateNowAsync(_cts.Token); } catch (Exception ex) when (ex is not OperationCanceledException) { Log.Warn("update", "update check failed: " + ex.GetType().Name); }
        }
        if (Settings.Update.Mode == Exvs2.CardServer.Local.Update.UpdateMode.Auto && DateTimeOffset.Now >= _nextInstallTry
            && (u.Status.State == Exvs2.CardServer.Local.Update.UpdateState.Ready || HookUpdate?.Status.State == Exvs2.CardServer.Local.Update.HookUpdateState.Ready))
        {
            _nextInstallTry = DateTimeOffset.Now.AddMinutes(5);
            if (Busy() is null)
            {
                if (HookUpdate?.Status.State == Exvs2.CardServer.Local.Update.HookUpdateState.Ready && InstallHookUpdate() is { } hw) Log.Warn("update", hw);
                if (u.Status.State == Exvs2.CardServer.Local.Update.UpdateState.Ready) InstallUpdate();
            }
        }
    }

    // ---- [2026-12-02 version compatibility] ----

    private (DateTimeOffset At, Exvs2.CardServer.Local.Update.HookNetReport R)? _netCache;

    /// <summary>The hook version and netcode protocol window this Client reports to matchmakers (cached for 20 s).</summary>
    public Exvs2.CardServer.Local.Update.HookNetReport HookNet()
    {
        if (_netCache is { } c && DateTimeOffset.UtcNow - c.At < TimeSpan.FromSeconds(20)) return c.R;
        Exvs2.CardServer.Local.Update.HookNetReport r;
        try { r = HookPolicy.NetReport(Parity.Cabs.Hooks, Games.List().Select(g => g.Path), Hooks.ShippedDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { r = Exvs2.CardServer.Local.Update.HookNetReport.None; }
        _netCache = (DateTimeOffset.UtcNow, r);
        return r;
    }

    // ---- [2026-12-05 hook lock] out-of-date Client / hook notice ----

    private (DateTimeOffset At, IReadOnlyList<string> Folders)? _staleCache;

    /// <summary>Official hook builds that count as "older than the bundled one" when a game folder has them (tests swap it).</summary>
    public Func<IEnumerable<string>> OlderOfficialHooks { get; set; } = () => ExeFingerprints.KnownHookDllSha256.Concat(ExeFingerprints.RetiredHookDllSha256);

    /// <summary>Game folders still on an older official hook than this Client ships (cached for 20 s; local files only).</summary>
    public IReadOnlyList<string> StaleHookFolders()
    {
        if (_staleCache is { } c && DateTimeOffset.UtcNow - c.At < TimeSpan.FromSeconds(20)) return c.Folders;
        IReadOnlyList<string> r;
        try
        {
            var shipped = HookTrust.HashOf(Hooks.ShippedDll);
            r = HookFreshness.StaleFolders(Games.List().Select(g => g.Path), shipped, OlderOfficialHooks(), sha => Parity.Cabs.Hooks.DevOverride(sha));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { r = Array.Empty<string>(); }
        _staleCache = (DateTimeOffset.UtcNow, r);
        return r;
    }

    /// <summary>Is the Client or its hook behind? Uses only the cached update status and local files, so it never delays Play.
    /// <paramref name="forPlay"/>: the check before Play (game folders on an older hook are left out: Play updates them itself).</summary>
    public OutOfDateNotice? OutOfDate(bool forPlay) =>
        HookFreshness.FromStatus(Updater?.Status, HookUpdate?.Status, forPlay ? 0 : StaleHookFolders().Count, forPlay);

    /// <summary>The persistent notice: only game folders on an older hook (a newer Client or hook release already shows in the update panel).</summary>
    public OutOfDateNotice? HookFolderNotice() => HookFreshness.Decide(false, false, false, StaleHookFolders().Count, forPlay: false);

    /// <summary>The one-click hook fix: installs a downloaded hook update, then puts this Client's hook in every closed game folder that
    /// still has an older one. Running cabs are left alone. Null when done; otherwise one plain line saying why not.</summary>
    public string? FixOutOfDateHook()
    {
        if (HookUpdate?.Status is { State: Exvs2.CardServer.Local.Update.HookUpdateState.Ready } && InstallHookUpdate() is { } why) return why;
        _staleCache = null;
        string? skipped = null;
        foreach (var f in StaleHookFolders())
        {
            if (Hooks.FolderIsRunning(f)) { skipped ??= "Close the running cab first, then press Update again."; continue; }
            var r = Hooks.AutoInstall(f, trust: Parity.Cabs.Hooks);
            Log.Info("hook", Path.GetFileName(f.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) + ": " + r.Message);
            if (r.State is "skipped" or "error") skipped ??= r.Message;
        }
        _staleCache = null;
        _netCache = null;
        _profileCache = null;
        try { Changed?.Invoke(); } catch { }
        return skipped;
    }

    private (DateTimeOffset At, NetcodeProfileReport R)? _profileCache;
    private string? _profileLogged;

    /// <summary>The netcode settings fingerprints this Client reports to matchmakers (cached for 20 s, like <see cref="HookNet"/>).</summary>
    public NetcodeProfileReport NetcodeProfile()
    {
        if (_profileCache is { } c && DateTimeOffset.UtcNow - c.At < TimeSpan.FromSeconds(20)) return c.R;
        NetcodeProfileReport r;
        try { r = HookPolicy.NetcodeReport(Parity.Cabs.Hooks, Games.List().Select(g => g.Path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { r = NetcodeProfileReport.None; }
        // debug only, and only when the value changes: what this Client reports to matchmakers (values only, no paths)
        var wire = r.Conflict ? "conflict:" + r.Wire : r.Wire ?? "none";
        if (!string.Equals(wire, _profileLogged, StringComparison.Ordinal))
        {
            _profileLogged = wire;
            Log.Debug("netcode", "Netcode settings fingerprint for matchmakers: " + wire);
        }
        _profileCache = (DateTimeOffset.UtcNow, r);
        return r;
    }

    /// <summary>
    /// The matchmaker's newest verdict that blocks matching ("update required" or "server not ready"), only while it still describes the
    /// hook this Client has now (the protocol the server saw equals the current one), so updating the hook clears it at once.
    /// </summary>
    public Exvs2.CardServer.Local.Parity.HookCompatReply? HookCompatVerdict()
    {
        var now = HookNet().Net.Proto;
        foreach (var r in Parity.ConnStatus.Values)
            if (r.HookCompat is { Blocks: true } v && v.Proto == now) return v;
        return null;
    }

    /// <summary>[2026-12-09 auto team sync] Brings these cards' online tag teams up to date from the matchmaker (set by
    /// Web/ClientTeams.cs). Used when the cab reads a card, after a card session ends and after a friend is accepted.
    /// Never throws; a card that is in a cab is skipped.</summary>
    public Func<IReadOnlyCollection<long>, CancellationToken, Task>? TeamSync { get; set; }

    /// <summary>Launcher parity: cabs, player list, replays (Web/ClientParity.cs).</summary>
    public ClientParity Parity { get; }
    /// <summary>"Change seat and restart cab" (Cabs page and the Client window).</summary>
    public SeatRestart SeatChange { get; }
    /// <summary>[2026-12-16] Play together across homes (Route Battle with a friend on another LM).</summary>
    public PartnerPlay Partner { get; }
    /// <summary>Pads plugged into this PC, for the Controls page (Windows: XInput + WinMM; Linux: evdev; elsewhere none). Tests swap it.</summary>
    public Exvs2.CardServer.Local.Input.IPadSource Pads { get; set; } = OperatingSystem.IsWindows() ? new Exvs2.CardServer.Local.Input.WindowsPadSource() : OperatingSystem.IsLinux() ? new Exvs2.CardServer.Local.Input.LinuxPadSource() : new Exvs2.CardServer.Local.Input.NullPadSource();
    private Dictionary<string, string>? _globalEnv; private long _globalEnvAt;
    /// <summary>[2026-12-13 fight sticks] A variable from Cabs › Linux launch (global settings), read at most every few seconds: Controls asks
    /// for it on every live pad read. Only the Proton pad variables are looked up; null when not set there.</summary>
    private string? GlobalLinuxVar(string name)
    {
        try
        {
            if (_globalEnv is null || System.Diagnostics.Stopwatch.GetElapsedTime(_globalEnvAt) > TimeSpan.FromSeconds(3))
            {
                _globalEnv = Parity.Cabs.Global().Env ?? new();
                _globalEnvAt = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            return _globalEnv.TryGetValue(name, out var v) ? v : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Exvs2.CardServer.Local.GameFiles.GameFolderException or NullReferenceException) { return null; }
    }
    private Exvs2.CardServer.Local.Input.PadWatch? _padWatch;
    /// <summary>[2026-12-03 hotplug] Plug / unplug watch for <see cref="Pads"/> (follows a replaced source in tests).</summary>
    public Exvs2.CardServer.Local.Input.PadWatch PadWatch
    {
        get { var w = _padWatch; if (w is null || !ReferenceEquals(w.Source, Pads)) _padWatch = w = new Exvs2.CardServer.Local.Input.PadWatch(Pads); return w; }
        set => _padWatch = value;
    }
    /// <summary>
    /// Native folder picker for this PC's window (Avalonia). Null when headless or there is no display:
    /// the web UI then keeps the typed path box.
    /// </summary>
    public Func<CancellationToken, Task<string?>>? FolderPicker { get; set; }

    /// <summary>
    /// Native pickers for the old card server import (Settings and setup step 2): its database file or its folder.
    /// Null when headless or there is no display; the web UI then keeps the typed path box.
    /// </summary>
    public Func<OldServerPick, CancellationToken, Task<string?>>? OldServerPicker { get; set; }

    /// <summary>
    /// Native folder or file picker for any Browse… box (pictures, LM exe, patches, server.json, …).
    /// Null when headless or there is no display; the web UI then uses the in-page path browser.
    /// </summary>
    public Func<PathPick, CancellationToken, Task<string?>>? PathPicker { get; set; }

    public ServerHandle? Server { get; private set; }

    /// <summary>[2026-12-14] When a cab last registered with this Client's card server (UTC), and whether the card server can say at all
    /// (it can't before it starts). Feeds the "game never reached the Client" and "LM never heard the cab" messages.</summary>
    public (bool Known, DateTimeOffset? At) CabRegistration()
    {
        try { return Server is { } h ? (true, h.Context.Game.LastCabinetRegisteredAt) : (false, null); }
        catch { return (false, null); }
    }
    public bool Started { get; private set; }
    public bool Headless { get; }
    private readonly CancellationTokenSource _cts = new();
    private Task? _monitor;
    public string WebUrl => Server?.Context.GameListen?.IPEndPoint is { } ep ? $"http://127.0.0.1:{ep.Port}" : "http://127.0.0.1:28080";
    public event Action? Changed;
    public void NotifyChanged() { try { Changed?.Invoke(); } catch { } }
    /// <summary>Desktop notifications for the window (title, body). Never player names, IPs or codes.</summary>
    public event Action<string, string>? Notify;
    public DiscordPresence Discord { get; } = new();
    public string PresenceMessage { get; private set; } = "";
    internal PresenceSession Presence { get; } = new();
    private DateTimeOffset _since = DateTimeOffset.Now, _lastCard = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastResult;
    private int? _lastSearching, _lastInMatch;

    /// <summary>[2026-11-25 server package] This card server runs inside the EXVS2 Server package (a VPS or a host PC), not
    /// on a cab PC: no LM, no self-update, no browser, no cab-port healing, and the game / web port is never narrowed to
    /// 127.0.0.1 (remote players' cabs use it). Every player feature (cards, owner sign-in, boards, friends, result
    /// claims, presence) is the same code as the Client's.</summary>
    public bool ServerProfile { get; }

    public ClientRuntime(LoadedConfig lc, bool headless = false, bool serverProfile = false)
    {
        Config = lc; Headless = headless || serverProfile; ServerProfile = serverProfile;
        Directory.CreateDirectory(lc.DataDir);
        Settings = ClientSettings.Load(lc.DataDir);
        Outdated = new ClientOutdatedGate(() => BannerSource?.Status, () => BannerSource?.Current ?? Exvs2.CardServer.Local.Update.AppVersion.Current(),
            () => Settings.Update.Mode == Exvs2.CardServer.Local.Update.UpdateMode.Off,
            Exvs2.CardServer.Local.Update.OutdatedClient.IsDeveloperBuild(Exvs2.CardServer.Core.BuildInfo.Version), m => Log.Info("update", m));
        InstallId = ClientInstallId.LoadOrCreate(lc.DataDir);
        AllowedHooks = new Exvs2.CardServer.Local.Update.AllowedHooksStore(lc.DataDir);
        _nextUpdateCheck = Settings.Update.CheckOnStart ? DateTimeOffset.Now.AddSeconds(20) : DateTimeOffset.Now.AddHours(Math.Clamp(Settings.Update.CheckHours, 1, 48));
        // Any prior restart-needed changes are loaded by this fresh process now.
        Settings.RestartNeeded = false;
        if (serverProfile) { Settings.SetupComplete = true; Settings.StartLmOnStart = false; }
        AutoNetwork = new ClientAutoNetwork(this);
        Lm = new LmModule(lc.DataDir, Log) { Adapters = AutoNetwork.LmAdapters };
        CabLink = new ClientCabLink(this);
        PortMap = new ClientPortMap(this);
        Games = new GameFolderService(lc.DataDir, log: Log);
        Backups = new FolderBackups();
        Backups.Options = () => new FolderBackupOptions
        {
            BackupOtherHooks = Settings.BackupOtherHooks,
            BackupConfigs = Settings.BackupConfigs,
            Keep = Settings.BackupKeep,
        };
        Backups.OfficialSha = sha =>
        {
            if (AllowedHooks.IsRevoked(sha)) return false;
            if (AllowedHooks.IsAllowed(sha)) return true;
            if (ExeFingerprints.KnownHookDllSha256.Contains(sha, StringComparer.OrdinalIgnoreCase)) return true;
            try { if (Hooks.HasShipped && HookTrust.HashOf(Hooks.ShippedDll) is { } h && h.Equals(sha, StringComparison.OrdinalIgnoreCase)) return true; }
            catch (IOException) { }
            return false;
        };
        Backups.ShippedVersion = () =>
        {
            try
            {
                var v = Path.Combine(Path.GetDirectoryName(Hooks.ShippedDll) ?? "", "VERSION.txt");
                return File.Exists(v) ? Exvs2.CardServer.Local.GameFiles.HookDllSettings.ReadShippedVersion(File.ReadAllText(v)) : null;
            }
            catch (IOException) { return null; }
        };
        Games.Catalog = Backups;
        Hooks.Catalog = Backups;
        // [2026-12-15] netcode is always locked (the old "Unlock netcode settings" switch is ignored), so every cab keeps the standard netcode
        Settings.NetcodeUnlocked = false;
        Hooks.LockNetcode = true;
        Hooks.MicroDupSend = Settings.MicroDupSend;
        Hooks.SharedInputDelay = Settings.SharedInputDelay;
        Lm.Folders = FolderLanHints;
        // [2026-11-20 card sign-in] the relay signs in with the chosen card's key (from this Client's card store only)
        Lm.CardKeyFor = uid => Server?.Context.Cards.FindByUid(uid)?.Key;
        Lm.OfficialFolders = OfficialFolderPaths;
        Patches = new ExePatchService(lc.DataDir, Games, log: Log, patchesDir: () =>
            string.IsNullOrWhiteSpace(Settings.PatchesDir) ? ExePatchService.DefaultPatchesDir(lc.DataDir) : Settings.PatchesDir);
        Security = new WebSecurity(lc.DataDir);
        Servers = new ServerBook(lc.DataDir);
        TagKeys = new ClientTagKeys(this);
        MasterCounts = new ServerCounts(new ClientMasterList(lc.DataDir), () => Config.Config.Matchmaking.MatchUrl);
        Parity = new ClientParity(this);
        if (OperatingSystem.IsLinux()) Pads = new Exvs2.CardServer.Local.Input.LinuxPadSource(new Exvs2.CardServer.Local.Input.SysfsEvdevSystem(), GlobalLinuxVar);   // [2026-12-13] sees the Proton pad variables set in Cabs › Linux launch
        Backups.SupportedCardSha = sha => Parity.Cabs.CardReaders.Supported(sha);
        SeatChange = new SeatRestart(this);
        Partner = new PartnerPlay(this);
        // The configured server is always in the browser's list (Ensure: never a second row, never overwrite a custom name).
        if (!string.IsNullOrWhiteSpace(lc.Config.Matchmaking.MatchUrl))
            try
            {
                var e = Servers.Ensure(lc.Config.Matchmaking.MatchUrl, GivenLabel(lc.Config.Matchmaking.Label), null, out _);
                // Adopt the existing active server's secret once, without ever exposing it.
                var live = lc.InData(lc.Config.Matchmaking.TagSecretFile);
                if (!Servers.HasSecret(e.Id) && SecretFiles.ReadText(live) is { } liveSecret) Servers.SetSecret(e.Id, liveSecret);
            }
            catch (ApiException) { }
        DedupSavedServers();
        SyncLiveSecret(lc);
        Moderation = new ClientModeration(this);
    }

    /// <summary>[2026-11-22] data/tag.secret must be the active main server's own saved secret: a copy left from another
    /// server (e.g. server B's while cardserver.json points at server A) makes every /tag call fail with 401. When a secret is
    /// saved for the active server and the live file differs, the saved one is copied in. The value is never logged.</summary>
    /// <summary>[2026-11-27 plan §7] Result of the one-time move of plain-text secrets (null until <see cref="MigrateSecrets"/> runs).</summary>
    public SecretFiles.MigrationResult? SecretMigration { get; private set; }

    /// <summary>The Client's secret files: relay token, LM join code, live tag secret, every saved server secret.</summary>
    public IEnumerable<string> SecretFilePaths() =>
        new[] { Lm.TokenFile, Lm.CodeFile, Config.InData(Config.Config.Matchmaking.TagSecretFile) }.Concat(Servers.SecretFilePaths());

    /// <summary>[2026-11-27 plan §7] Log the secret backend and move plain-text secret files into it (names only in the log).</summary>
    public void MigrateSecrets()
    {
        SecretFiles.Log = line => Log.Info("secrets", line);
        Exvs2.CardServer.Core.Security.Secrets.OwnerOnlyFile.Log = line => Log.Warn("secrets", line);
        if (!SecretFiles.Configured) return;
        var probes = string.Join(", ", SecretFiles.Probes.Select(p => p.Id + ": " + (p.Ok ? "ok" : p.Why)));
        Log.Info("secrets", $"Secrets are kept with {SecretFiles.Active.Label} ({probes}).");
        if (SecretFiles.KeyFile is { Locked: true }) { Log.Warn("secrets", "The secrets key has a passphrase: unlock it in Settings → Security to use saved tokens and secrets."); return; }
        try { SecretMigration = SecretFiles.Migrate(SecretFilePaths()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        { Log.Warn("secrets", "Couldn't move secrets into the store, they stay as they were: " + ex.GetType().Name); }
    }

    public bool SyncLiveSecret(LoadedConfig? cfg = null)
    {
        cfg ??= Config;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EXVS2_TAG_SECRET"))) return false;
        var url = cfg.Config.Matchmaking.MatchUrl;
        if (string.IsNullOrWhiteSpace(url) || Servers.FindByUrl(url) is not { } e || Servers.ReadSecret(e.Id) is not { } saved) return false;
        try
        {
            var live = cfg.InData(cfg.Config.Matchmaking.TagSecretFile);
            var cur = SecretFiles.ReadText(live);
            if (cur == saved.Trim()) return false;
            SecretFiles.WriteText(live, saved.Trim());
            Log.Info("settings", $"Tag secret for {e.Label} put back in place: the live one didn't match the secret saved for that server (never shown).");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn("settings", "Couldn't put the saved tag secret in place: " + ex.GetType().Name); return false; }
    }

    public async Task StartAsync(bool openBrowser = true)
    {
        // One Client per data directory, plus TCP port check (the standalone LM has its own per-IP lock).
        var clashes = PortCheck.FindInUse(Config.Config);
        if (clashes.Count > 0) throw new IOException(string.Join("\n", clashes.Select(PortCheck.Message)));
        Lm.WatchLanChanges();
        await StartServerAsync();
        Started = true;
        if (WatchNetwork) { AutoNetwork.Start(); PortMap.Start(); }
        if (Server?.Context.Rooms is Exvs2.CardServer.Core.Matchmaking.LiveMatchmaking live)
            live.OnPilotClaimed = NotePilotClaim;
        WireClientCards();
        EnsureCabCards();
        Log.Info("client", "EXVS2 Client started. Web UI: " + WebUrl);
        if (Config.TimeZoneWarning is { } tz) Log.Warn("config", tz);
        Settings.Save(Config.DataDir);
        if (!ServerProfile && Updater is null && CanSelfUpdate(out var appDir)) UseUpdater(new Exvs2.CardServer.Local.Update.Updater(appDir, Config.DataDir, this, Log));
        // [2026-12-10 update banner] copies that can't update themselves still look for a newer release (check only)
        if (!ServerProfile && Updater is null && UpdateChecker is null)
        {
            UpdateChecker = new Exvs2.CardServer.Local.Update.Updater(Config.DataDir, Config.DataDir, this, Log, checkOnly: true);
            UpdateChecker.Changed += () => Changed?.Invoke();
            UpdateChecker.ManifestRead += OnManifestRead;
        }
        if (!ServerProfile && Settings.Update.CheckOnStart && Settings.Update.Mode != Exvs2.CardServer.Local.Update.UpdateMode.Off)
            _ = Task.Run(StartupUpdateCheckAsync);
        // [2026-12-04] after an update, tell the waiting old process this version started (a few seconds in, so an early crash still counts)
        if (Exvs2.CardServer.Local.Update.UpdateRecovery.ReadStartCheck(Config.DataDir) is not null)
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token); } catch (OperationCanceledException) { return; }
                if (Exvs2.CardServer.Local.Update.UpdateRecovery.ConfirmStarted(Config.DataDir) is { } v) Log.Info("update", $"Version {v} started normally after the update.");
            });
        _monitor = MonitorAsync();
        if (!Headless) _ = Task.Run(() => MasterCounts.RunAsync(_cts.Token));
        Parity.Start();
        // [2026-12-16] ask the matchmaker if this PC or a card here is banned or timed out, and show the reason. A server
        // without that check (HTTP 404) is left alone.
        try { await Moderation.OnceAsync(_cts.Token); } catch (OperationCanceledException) { } catch (Exception) { }
        _ = Task.Run(() => Moderation.RunAsync(_cts.Token));
        // [2026-12-05] an in-app update keeps the old hook folder; bring it up to this build's hook before pushing it to cabs
        if (Exvs2.CardServer.Local.GameFiles.ShippedHookRefresh.Run(Hooks.ShippedDirectory, Config.DataDir) is { } hookNote) Log.Info("hook", hookNote);
        PrepareShippedHooks();
        ResetNetcodeOnLaunch();
        // [2026-12-06] Put back display settings an earlier Client overwrote, when a backup of the old values is still there.
        try { Games.RestoreForcedDisplayAll(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Log.Warn("gamefolders", "Couldn't put display settings back: " + ex.GetType().Name); }
        RemoveOldSidecarBackups();
        // [2026-11-24] Start LM when the Client starts is on by default. Off leaves the LM stopped until Start LM is used.
        if (ServerProfile)
            Log.Info("lm", "Card server inside the EXVS2 Server package: no LM here (the Server's LM / relay hub module is separate).");
        else if (Settings.StartLmOnStart)
            _ = Task.Run(async () => { try { await Lm.ApplyAsync(Settings.Lm, _cts.Token); } catch (OperationCanceledException) { } });
        else
            Log.Info("lm", "LM not started automatically (Start LM when the Client starts is off). Use Start LM on the Home page.");
        if (openBrowser) OpenStartupBrowser();
        Changed?.Invoke();
    }

    /// <summary>
    /// Open Setup or the web UI in the default browser, once the Client window has registered its native pickers.
    /// The GUI Client starts the server first, then builds the window, then calls this: opening the browser from
    /// <see cref="StartAsync"/> left Setup's first /api/status with folderPicker=false, so every Browse… used the
    /// in-page dialog for the rest of the page (status is not polled again on Setup).
    /// </summary>
    public void OpenStartupBrowser(bool reopen = false)
    {
        if (Headless) return;
        // [2026-12-04] After an update restart the player had the UI open: open it again whatever "open on start" says.
        if (reopen) { ReopenUi(); return; }
        if (!Settings.SetupComplete && Settings.OpenSetupInBrowser) OpenWeb("/setup");
        // [2026-11-19] Item 32: once the server is listening. Not on a second launch (that process exits before here, after
        // bringing this window forward), not on a card-server-only restart (doesn't come through here), and not after a
        // whole-Client restart (relaunched with --no-browser).
        // [2026-12-01] The Client has no window of its own any more: the web UI's Home page is where it starts.
        else if (Settings.SetupComplete && Settings.OpenWebOnStart) OpenWeb(ClientShell.HomePath);
    }

    /// <summary>How long a browser tab that was open before a restart gets to reconnect before a new page is opened.</summary>
    public TimeSpan ReopenWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// [2026-12-04] The Client was restarted for an update and the UI was open: open it again, once. The built-in window is a new
    /// window of this process. In browser mode the open tab reconnects by itself, so wait a moment for it and bring it forward;
    /// open a new page only when none comes back.
    /// </summary>
    public void ReopenUi()
    {
        var path = ClientShell.HomePath;
        if (UseWebWindow) { OpenWeb(path); return; }
        _ = Task.Run(async () =>
        {
            var until = DateTime.UtcNow + ReopenWait;
            while (DateTime.UtcNow < until && Tabs.Count("ui") == 0) { try { await Task.Delay(250, _cts.Token); } catch (OperationCanceledException) { return; } }
            if (Tabs.Count("ui") > 0)
            {
                try { if (await Tabs.FocusExisting("")) { Log.Info("client", "The web UI tab that was open reconnected and was brought forward."); return; } } catch (Exception) { }
            }
            OpenWebNewTab(path);
        });
    }

    private readonly SemaphoreSlim _restartGate = new(1, 1);

    /// <summary>[2026-11-24 security audit M8] The running game/web port answers on 127.0.0.1 only.</summary>
    public bool WebLoopbackOnly { get; private set; }

    /// <summary>The stand-in LM is identified by a known LM address, or on this PC by a PCB that is not a managed cab.
    /// A PCB that belongs to a managed cab is always a cab. Request PcbType is never the test.</summary>
    public bool IsLmPeer(string pcb, System.Net.IPAddress? ip)
    {
        var foldersHaveSerials = true;
        try
        {
            foreach (var g in Games.List())
            {
                if (GameFolderService.IsPcbOf(g.Path, pcb)) return false;
                if (GameFolderService.PcbTags(g.Path).Count == 0) foldersHaveSerials = false;
                try
                {
                    var cabIp = Games.State(g.Id).PcbIp;
                    if (ip is not null && System.Net.IPAddress.TryParse(cabIp, out var cab))
                    {
                        if (cab.IsIPv4MappedToIPv6) cab = cab.MapToIPv4();
                        var peer = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
                        if (cab.Equals(peer)) return false;
                    }
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { return false; }
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        foreach (var known in KnownLmAddresses())
            if (known.Equals(ip)) return true;
        // Same-PC LM often reaches the card server on loopback. Only treat that as the LM when every
        // managed cab has a serial, so a cab whose serial is not written yet stays a cab.
        if (foldersHaveSerials && (System.Net.IPAddress.IsLoopback(ip) || IsThisPc(ip)))
        {
            try { return Games.List().Count > 0; } catch (Exception) { return false; }
        }
        return false;
    }

    static bool IsThisPc(System.Net.IPAddress ip)
    {
        try
        {
            foreach (var a in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (a.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var u in a.GetIPProperties().UnicastAddresses)
                {
                    var addr = u.Address;
                    if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
                    if (addr.Equals(ip)) return true;
                }
            }
        }
        catch (Exception) { }
        return false;
    }

    /// <summary>Game-protocol peers: loopback always; when the port is LAN-open, this PC, managed cabs, and LM addresses.
    /// The .245 / .246 / .250 multi-cab layout stays allowed because those addresses are this PC or cab IpAddress values.</summary>
    public bool GamePeerAllowed(System.Net.IPAddress? ip, bool loopbackOnly)
    {
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        if (loopbackOnly) return false;
        foreach (var known in KnownGamePeers())
            if (known.Equals(ip)) return true;
        return false;
    }

    IEnumerable<System.Net.IPAddress> KnownLmAddresses()
    {
        var set = new HashSet<System.Net.IPAddress>();
        void Add(string? raw)
        {
            if (System.Net.IPAddress.TryParse((raw ?? "").Trim(), out var a))
            {
                if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
                set.Add(a);
            }
        }
        try { Add(Lm.Status().LanIp); } catch (Exception) { }
        try { Add(Settings.Lm.HubBindIp); Add(Settings.Lm.LanIp == "auto" ? null : Settings.Lm.LanIp); } catch (Exception) { }
        try
        {
            foreach (var g in Games.List())
            {
                try { Add(Games.State(g.Id).LmIp); } catch (Exception) { }
            }
        }
        catch (Exception) { }
        return set;
    }

    IEnumerable<System.Net.IPAddress> KnownGamePeers()
    {
        var set = new HashSet<System.Net.IPAddress>(KnownLmAddresses());
        try
        {
            foreach (var a in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (a.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var u in a.GetIPProperties().UnicastAddresses)
                {
                    var ip = u.Address;
                    if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                    set.Add(ip);
                }
            }
        }
        catch (Exception) { }
        try
        {
            foreach (var g in Games.List())
            {
                try
                {
                    var st = Games.State(g.Id);
                    if (System.Net.IPAddress.TryParse(st.PcbIp, out var cab))
                    {
                        if (cab.IsIPv4MappedToIPv6) cab = cab.MapToIPv4();
                        set.Add(cab);
                    }
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
        return set;
    }

    private async Task StartServerAsync()
    {
        // [2026-11-22] heal closed cabs before the listen ports are read: a stale this-PC Server= port (from an older
        // Client build) gets its listen.extraGame entry back, so it opens with this start and needs no second restart
        if (!ServerProfile)
        try { Parity.Match.MigrateClosed(beforeBind: true); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log.Warn("cabs", "Couldn't check the cabs' matchmaking ports: " + ex.Message); }
        // [2026-11-24 security audit M8] this PC only while every cab is local and LAN access is off
        bool loopbackOnly;
        if (ServerProfile) loopbackOnly = false;
        else try { loopbackOnly = ListenScope.LoopbackOnly(Settings.LanWebAccess && Security.PasswordSet, Games.List().Select(g => Games.State(g.Id).Server)); }
        catch (Exception ex) when (ex is not OperationCanceledException) { loopbackOnly = true; Log.Warn("web", "Couldn't read the cabs' Server= addresses, so the game port stays on this PC only: " + ex.Message); }
        WebLoopbackOnly = loopbackOnly;
        Log.Info("web", loopbackOnly
            ? "The game and web port answers on this PC only (every cab uses 127.0.0.1). Settings › This PC › Allow other devices on the LAN opens it to your network."
            : Settings.LanWebAccess ? "The game and web port is open to your network (Settings › This PC › Allow other devices on the LAN)."
            : "The game and web port is open to your network because a cab's Server= isn't 127.0.0.1.");
        Server = ServerHost.Build(Config, consoleLog: false, ext: new HostExtensions
        {
            GameLoopbackOnly = () => loopbackOnly,
            GamePeerAllowed = ip => GamePeerAllowed(ip, loopbackOnly),
            Logging = b => b.AddProvider(new LogFeedProvider(Log)),
            Map = (app, ctx, _) => ClientWeb.Map(app, this, ctx),
        });
        Server.Context.Game.Uploads = new Exvs2.CardServer.Core.Game.CabUploads(Path.Combine(Config.DataDir, "uploads"), () => Settings.CabUploads);
        // [2026-12-17] Class promotion and demotion is always on; a saved ClassProgression=false in client.json is ignored.
        Server.Context.Game.Activity += kind =>
        {
            var at = DateTimeOffset.Now;
            Presence.NoteActivity(kind, at);
            if (kind is "online_result" or "local_result") { _lastResult = at; _ = Task.Run(TryApplyPendingSwitch); }
            if (kind == "card_in") { if (at - _lastCard > TimeSpan.FromMinutes(10)) _since = at; _lastCard = at; }
            else if (kind == "online_result" && Settings.Notifications) Notify?.Invoke("EXVS2", ClientI18n.Tr(Settings.Language, "Online match result saved."));
            if (kind is "card_in" || kind.EndsWith("_result", StringComparison.Ordinal) || kind.StartsWith("mode:", StringComparison.Ordinal))
                _ = Task.Run(() => PresenceTickAsync());
        };
        Parity.Attach(Server.Context);
        WireClientCards();
        await Server.App.StartAsync(_cts.Token);
    }

    private async Task PresenceTickAsync()
    {
        // [2026-11-22] always the built-in Application ID (the override box is gone; an old saved value is ignored)
        var appId = DiscordPresence.DefaultAppId;
        try
        {
            if (!Settings.DiscordPresence)
            {
                if (Discord.Connected) await Discord.SetAsync(appId, null, _cts.Token);
                PresenceMessage = "Discord status is off.";
                return;
            }
            var snap = CurrentPresence();
            var ok = await Discord.SetAsync(appId, PresenceText.Activity(snap), _cts.Token);
            PresenceMessage = ok ? "Showing your status in Discord." : Discord.LastError ?? "Discord isn't running.";
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            PresenceMessage = "Discord isn't available.";
        }
    }

    /// <summary>Public-only snapshot for Discord: cab counts, queue/match, mode, server region. No IPs or card values.</summary>
    internal PresenceSnapshot CurrentPresence(DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.Now;
        var cabs = 0;
        try { cabs = Parity.Cabs.RunningCount(); } catch { }
        var cards = 0;
        var searching = 0;
        try
        {
            var ids = Parity.Here.Active();
            cards = ids.Count;
            foreach (var id in ids)
                if (Parity.ConnStatus.TryGetValue(id, out var c) && c.Search is not null) searching++;
        }
        catch { }
        var snap = Presence.Build(cabs, cards, searching, PresenceRegion(), Matchmaker.Last.State == MatchState.Online, at);
        return PresenceText.ApplyLive(snap, InCustomRoom(), HookPhase(at));
    }

    /// <summary>True when one of this Client's cards is in a live room whose mode is a custom room.</summary>
    bool InCustomRoom()
    {
        try
        {
            foreach (var (_, room) in Parity.Room.Cards())
            {
                if (!room.Live || room.Room is null) continue;
                if (PresenceText.IsCustomRoomMode(room.Room.Mode)) return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return false;
    }

    /// <summary>A fresh hook phase: 2–4 is the battle, 5–7 is the results screen. Null when no cab is reporting one.</summary>
    int? HookPhase(DateTimeOffset at)
    {
        int? battle = null;
        try
        {
            foreach (var g in Games.List())
            {
                var snap = HookLiveStats.Read(g.Path, at);
                if (snap is null) continue;
                if (snap.Phase is >= 5 and <= 7) return snap.Phase;
                if (snap.Phase is >= 2 and <= 4) battle = snap.Phase;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return battle;
    }

    /// <summary>The active server's region name or a public label (never a URL, IP, or secret).</summary>
    internal string? PresenceRegion()
    {
        try
        {
            var url = Config.Config.Matchmaking.MatchUrl;
            if (Servers.FindByUrl(url) is { Region: { Length: > 0 } r } && RegionCodes.Find(r) is { } known)
                return known.Name;
        }
        catch { }
        var label = Config.Config.Matchmaking.Label?.Trim();
        return PresenceText.CleanPublic(label);
    }

    private void QueueNotifications()
    {
        var mm = Matchmaker.Last;
        if (mm.State != Exvs2.CardServer.Local.Net.MatchState.Online) { _lastSearching = _lastInMatch = null; return; }
        if (Settings.Notifications && _lastSearching is int ps && (mm.Searching ?? 0) > ps) Notify?.Invoke("EXVS2", ClientI18n.Tr(Settings.Language, "Someone is searching on your matchmaking server."));
        if (Settings.Notifications && _lastInMatch is int pm && (mm.InMatch ?? 0) > pm) Notify?.Invoke("EXVS2", ClientI18n.Tr(Settings.Language, "A match was found on your matchmaking server."));
        _lastSearching = mm.Searching ?? 0; _lastInMatch = mm.InMatch ?? 0;
    }

    /// <summary>
    /// Restarts only the card server part (same process; the LM keeps running) so a new matchmaking server or
    /// tag secret is used. The web UI is served by it, so callers answer first and run this shortly after.
    /// </summary>
    public async Task RestartCardServerAsync(string reason = "to use the new matchmaking settings")
    {
        await _restartGate.WaitAsync();
        try
        {
            Log.Info("client", $"Restarting the card server {reason}... (the LM, relay and cabs are left alone)");
            if (Server is not null)
            {
                try
                {
                    var n = Server.Context.Game.ApplyPendingResults();
                    if (n > 0) Log.Info("client", $"Applied {n} pending match result(s) before the restart.");
                }
                catch (Exception ex) { Log.Warn("client", "Couldn't apply pending results before the restart: " + ex.Message); }
                using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                {
                    try { await Server.App.StopAsync(stop.Token); }
                    catch (OperationCanceledException) { Log.Warn("client", "The card server took too long to finish in-flight requests; continuing the restart."); }
                }
                await Server.App.DisposeAsync();
                Server = null;
            }
            Config = ConfigLoader.Load(Config.Path ?? Path.Combine(Config.BaseDir, ConfigLoader.FileName));
            await StartServerAsync();
            Settings.RestartNeeded = false;
            PendingMatchSwitch = null;
            Settings.Save(Config.DataDir);
            Log.Info("client", $"Card server restarted. Matchmaking: {(Config.Config.Matchmaking.MatchUrl.Length > 0 ? Config.Config.Matchmaking.Label : "none (offline)")}.");
            _ = Matchmaker.CheckAsync(Config.Config.Matchmaking.MatchUrl, _cts.Token);
        }
        catch (Exception ex)
        {
            Log.Error("client", "The card server didn't restart: " + ex.Message + " Close and start the Client again.");
            Settings.RestartNeeded = true;
        }
        finally { _restartGate.Release(); Changed?.Invoke(); }
    }

    public void RestartSoon() => _ = Task.Run(async () => { await Task.Delay(400); await RestartCardServerAsync(); });

    /// <summary>What a manual restart could disturb right now (cabs running or connected, a game or match likely in progress).</summary>
    public RestartRisk RestartCheck()
    {
        string? cab = null; var game = false; var open = 0;
        try { cab = Parity.Cabs.RunningCab(); open = Parity.Cabs.RunningCount(); } catch { }
        try { game = Exvs2.CardServer.Local.GameFiles.CabRunningCheck.GameProcessFolders().Any(); } catch { }
        return RestartRisk.From(cab, game, Lm.Status().Cabs, _lastCard == DateTimeOffset.MinValue ? null : _lastCard, _lastResult, DateTimeOffset.Now, open);
    }

    /// <summary>
    /// "Restart card server" (Client window and the web status page): restarts only the card server inside this process.
    /// The stand-in LM / relay and the cabs are not touched. Logged with who asked and what was running.
    /// </summary>
    public void RestartCardServerManually(string from)
    {
        var risk = RestartCheck();
        Log.Warn("client", $"Card server restart requested from {from}." + (risk.Warnings.Count > 0 ? " Running at the time: " + string.Join(" ", risk.Warnings) : " Nothing was running."));
        _ = Task.Run(async () => { await Task.Delay(400); await RestartCardServerAsync("(asked from " + from + ")"); });
    }

    // ---------------- live matchmaking switch (no card server restart) ----------------

    public sealed record PendingSwitch(string Label, bool Offline, DateTimeOffset Since);
    /// <summary>A switch waiting for the game or match on this PC to end. Null when none.</summary>
    public PendingSwitch? PendingMatchSwitch { get; private set; }
    private readonly object _switchGate = new();
    /// <summary>For tests: replaces the "a game or match is in progress here" check.</summary>
    public Func<bool>? MatchBusyCheck { get; set; }

    private readonly Exvs2.CardServer.Local.GameFiles.NoCardWatch _noCard = new();

    /// <summary>
    /// A cab on this PC is probably queued or in a match: a card was inserted in the last 15 minutes and no result has been
    /// saved since (the card server sees no other queue signal).
    /// </summary>
    /// <summary>[2026-11-22] A cab's shown name for log lines ("Cab 3 (Server B)", with the user's own saved server name),
    /// the same helper as the Client window rows and the web UI, so log and rows always agree. Takes a folder id or name;
    /// anything that isn't a game folder comes back unchanged.</summary>
    /// <summary>
    /// [2026-11-24] Running cabs playing a match with no card loaded (hook 1.3.0-dev16 live file). Empty when unknown.
    /// Shared by the Client window and the web UI's Status and Cabs pages.
    /// </summary>
    /// <summary>[2026-11-30] Last 403 pilot-claimed from the matchmaker (holder kind + help text; no card values or key ids).</summary>
    public sealed record PilotClaimNotice(DateTimeOffset At, string Holder, string Message);
    public PilotClaimNotice? LastPilotClaim { get; private set; }

    /// <summary>Holder is <c>legacy</c>, <c>other-key</c>, or <c>unknown</c>.</summary>
    public void NotePilotClaim(string? holder)
    {
        var h = (holder ?? "").Trim().ToLowerInvariant();
        if (h is not ("legacy" or "other-key")) h = "unknown";
        var msg = h == "legacy"
            ? "This card is still claimed on the matchmaker by an older shared server key. Ask the operator to release that claim, or (if they have turned it on) sign in again so this Client can take it over. Do not make a new card if this is already yours — a new card would start a new leaderboard row."
            : "This card is already claimed by another Client's key. If this cab came from a shared copy of the game, it may be using the same card as someone else. This Client gives each cab its own card (the folder's card.ini is not changed). You can copy local stats onto that Client card; the public leaderboard row stays with the existing claim.";
        LastPilotClaim = new(DateTimeOffset.UtcNow, h, msg);
        Log.Warn("matchmaking", msg);
    }

    /// <summary>[2026-11-30] Hook this Client's cab cards up to the game protocol, and mint any that are missing. Never writes card.ini.</summary>
    void WireClientCards()
    {
        Games.HasLocalStats = CardTakenOnServer;
        if (Server?.Context.Game is { } g)
        {
            g.ClientCardForPcb = pcb =>
            {
                var o = Games.CabCards.OverrideForPcb(pcb, Games.List());
                if (o is null) return null;
                try
                {
                    var folder = Games.List().FirstOrDefault(f => GameFolderService.IsPcbOf(f.Path, pcb));
                    if (folder is not null && !Games.HookCard.On(folder.Id)) return null;
                }
                catch (Exception) { return null; }
                return o;
            };
            g.ClientCardMissingForPcb = pcb => Games.CabCards.ClientCardMissingForPcb(pcb, Games.List());
            // [2026-12-05] "Last used" in Your cards = when the card last signed in on a cab (not when it was handed over)
            // [2026-12-07] a card the player named in the Client but that the card server doesn't have yet gets that name when the game registers it
            g.NewCardNameFor = uid => Games.Vault.PendingName(uid);
            // [2026-12-07 sticker trackers] the image folder's tracker list gives the sticker tracker frames their rarity
            g.CatalogJson = rel =>
            {
                var f = CardImages.ResolveServed(this, "data", rel, new[] { ".json" });
                return f is not null && new FileInfo(f).Length <= CardImages.MaxJsonBytes ? File.ReadAllText(f) : null;
            };
            g.CardSignedIn = (pcb, uid) => System.Threading.Tasks.Task.Run(() =>
            {
                try { var cab = Games.List().FirstOrDefault(f => GameFolderService.IsPcbOf(f.Path, pcb))?.Name; Games.Vault.MarkUsedUid(uid, cab); }
                catch (Exception) { }
            });
        }
        if (Server?.Context.Cards is { } cards)
        {
            cards.NameSaved = (uid, name) =>
            {
                try { if (Games.Vault.TryAdoptPilotName(uid, name)) Log.Info("cards", "A card's list name was updated to match its in-game name."); }
                catch (Exception) { }
            };
        }
    }

    DateTimeOffset _namesAt = DateTimeOffset.MinValue;
    readonly object _namesGate = new();

    /// <summary>
    /// [2026-12-08] Keeps card names and registrations settled, quietly and safely to repeat:
    /// (1) every Client card on a cab that uses this card server is registered here (with the name the player gave it, else the default
    /// "PILOT"), so the game never asks to set it up; (2) each older card in this Client's card list is checked once: its in-game name becomes
    /// the in-game name, or the list name when the in-game name is missing, made to fit the characters the game's font can draw. A card in a
    /// cab session is skipped and tried again later. A backup of the card database is saved before the first change. Never changes stats or keys.
    /// Runs at start, after cards are made, and (at most every 20 seconds) when "Your cards" is read.
    /// </summary>
    public void SettleCardNames(bool force = false)
    {
        if (Server?.Context is not { } ctx) return;
        lock (_namesGate)
        {
            var now = DateTimeOffset.UtcNow;
            if (!force && now - _namesAt < TimeSpan.FromSeconds(20)) return;
            _namesAt = now;
            try
            {
                foreach (var g in Games.List())
                {
                    try
                    {
                        if (Games.CabCards.Get(g.Id) is not { UseClientCard: true }) continue;
                        if (Games.CabCards.Identity(g.Id) is not { } card || CardTakenOnServer(card)) continue;
                        var server = Games.State(g.Id).Server;
                        if (!(CabGamePorts.IsThisPc(server) && CabGamePorts.IsOurs(this, server))) continue;
                        var name = Games.Vault.PendingName(CardVault.UidOf(card)) ?? PlayerNames.Default;
                        if (ClientCardNames.Register(ctx, card, name))
                            Log.Info("cards", $"{g.Name}: its Client card ({card.Masked}) was registered as '{name}', so the game won't ask to set it up.");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
                }
                string? backupFile = null;
                var backupTried = false;
                bool BackupOnce()
                {
                    if (backupTried) return backupFile is not null;
                    backupTried = true;
                    try
                    {
                        var dir = ctx.BackupDir;
                        Directory.CreateDirectory(dir);
                        var path = Path.Combine(dir, $"before-card-names-{DateTime.Now:yyyyMMdd-HHmmss}.db");
                        ctx.Db.BackupTo(path);
                        backupFile = path;
                        Log.Info("cards", "Saved a backup of the card database before updating older card names.");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                    {
                        Log.Warn("cards", "Couldn't save a backup of the card database, so older card names were left as they are for now.");
                    }
                    return backupFile is not null;
                }
                foreach (var (entry, card) in Games.Vault.UnsettledNames())
                {
                    try
                    {
                        var outcome = ClientCardNames.AdoptName(ctx, card, entry.Label, BackupOnce);
                        switch (outcome.Result)
                        {
                            case ClientCardNames.AdoptResult.Changed:
                                Log.Info("cards", $"Card {card.Masked}: in-game name changed from '{outcome.OldName}' to '{outcome.NewName}'.");
                                Games.Vault.MarkNameChecked(entry.Id);
                                break;
                            case ClientCardNames.AdoptResult.NoChange:
                            case ClientCardNames.AdoptResult.NotOwned:
                                Games.Vault.MarkNameChecked(entry.Id);
                                break;
                            // NotOnServer, InUse, BackupFailed: try again later
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException or InvalidOperationException) { Log.Warn("cards", "Couldn't settle card names: " + ex.GetType().Name); }
        }
    }

    /// <summary>[2026-11-30] Mint a Client-owned card for listed folders that have none, while those cabs are closed. Never writes card.ini.</summary>
    public IReadOnlyList<string> EnsureCabCards()
    {
        try { var notes = Games.EnsureClientCards(CardTakenOnServer); SettleCardNames(force: true); return notes; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException)
        {
            Log.Warn("gamefolders", "Couldn't make a Client card: " + ex.GetType().Name);
            return Array.Empty<string>();
        }
    }

    internal bool CardTakenOnServer(CardIdentity c)
    {
        try
        {
            var uid = CardKeys.Derive(c.AccessCode, c.ChipId).Uid;
            return Server?.Context.Cards.FindByUid(uid) is not null;
        }
        catch (Exception) { return false; }
    }

    public IReadOnlyList<Exvs2.CardServer.Local.GameFiles.NoCardCab> NoCardCabs()
    {
        var cabs = new List<(string Id, string Name, string Folder, bool Running)>();
        try
        {
            foreach (var g in Games.List())
            {
                var running = false;
                try { running = !string.IsNullOrWhiteSpace(Games.State(g.Id).Running); }
                catch (Exception ex) when (ex is Exvs2.CardServer.Local.GameFiles.GameFolderException or IOException or UnauthorizedAccessException) { }
                cabs.Add((g.Id, CabName(g.Id), g.Path, running));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<Exvs2.CardServer.Local.GameFiles.NoCardCab>(); }
        return Exvs2.CardServer.Local.GameFiles.NoCardWarning.Collect(cabs, DateTimeOffset.UtcNow, watch: _noCard);
    }

    public string CabName(string idOrName)
    {
        try { var g = Games.Find(idOrName); return ClientCardSwitch.CabDisplayName(this, g.Id, g.Name); }
        catch (Exception) { return idOrName; }
    }

    public bool MatchBusy() => MatchBusyCheck?.Invoke()
        ?? RestartRisk.From(null, false, 0, _lastCard == DateTimeOffset.MinValue ? null : _lastCard, _lastResult, DateTimeOffset.Now).MatchLikely;

    private LoadedConfig SelectedConfig() => Config.Path is { } p && File.Exists(p) ? ConfigLoader.Load(p) : Config;

    /// <summary>
    /// Switches the running card server to the matchmaking server saved on disk (URL, label, STUN and that server's own tag
    /// secret) without restarting it, unless a game or match is in progress here: then the switch is pending and happens
    /// when it ends (a result is saved, or the 15-minute window passes). Cabs pick up the new matchmaking address when they
    /// next start (the game reads it at boot).
    /// </summary>
    public void RequestLiveSwitch()
    {
        lock (_switchGate)
        {
            LoadedConfig target;
            try { target = SelectedConfig(); }
            catch (Exception ex) { Log.Error("client", "Matchmaking switch not applied: the config file can't be read (" + ex.Message + ")."); return; }
            var mm = target.Config.Matchmaking;
            if (Server is not null && MatchBusy())
            {
                PendingMatchSwitch = new PendingSwitch(mm.Label, mm.MatchUrl.Length == 0, DateTimeOffset.Now);
                Log.Info("client", $"Matchmaking switch to {(mm.MatchUrl.Length == 0 ? "offline" : mm.Label)} is pending: a game or match is in progress on this PC. It switches when that ends.");
            }
            else ApplyLiveSwitch(target);
        }
        try { Changed?.Invoke(); } catch { }
    }

    /// <summary>Applies a pending switch once nothing is in progress (or now, when forced by the operator).</summary>
    public bool TryApplyPendingSwitch() => ApplyPending(force: false);
    public bool ApplyPendingSwitchNow() => ApplyPending(force: true);

    /// <summary>
    /// Drops a pending switch and puts the on-disk matchmaking settings back to the server still in use,
    /// so the switch will not fire when the match ends. The live card server is already on that server; stats are not touched.
    /// </summary>
    public bool CancelPendingSwitch()
    {
        lock (_switchGate)
        {
            if (PendingMatchSwitch is null) return false;
            var was = PendingMatchSwitch.Offline ? "offline" : PendingMatchSwitch.Label;
            var live = Config.Config.Matchmaking;
            var stay = live.MatchUrl.Length == 0 ? "offline" : live.Label;
            WriteMatchConfig(live.MatchUrl, live.Label);
            var secretPath = Config.InData(live.TagSecretFile);
            var curId = live.MatchUrl.Length > 0 ? Servers.FindByUrl(live.MatchUrl)?.Id : null;
            if (curId is not null && Servers.ReadSecret(curId) is { } secret) SecretFiles.WriteText(secretPath, secret);
            else SecretFiles.Delete(secretPath);
            PendingMatchSwitch = null;
            Log.Info("client", $"Pending matchmaking switch to {was} cancelled; staying on {stay}.");
        }
        try { Changed?.Invoke(); } catch { }
        return true;
    }

    /// <summary>Label of the matchmaking server the running card server is on right now (not a pending switch).</summary>
    public string LiveMatchLabel() => Config.Config.Matchmaking.MatchUrl.Length == 0 ? "offline"
        : (string.IsNullOrWhiteSpace(Config.Config.Matchmaking.Label) ? "the current server" : Config.Config.Matchmaking.Label);

    private bool ApplyPending(bool force)
    {
        lock (_switchGate)
        {
            if (PendingMatchSwitch is null || (!force && MatchBusy())) return false;
            try { ApplyLiveSwitch(SelectedConfig()); }
            catch (ApiException ex) when (ex.Code == "hook_required") { Log.Warn("client", "Pending matchmaking switch not applied: " + ex.Message); PendingMatchSwitch = null; return false; }
            catch (Exception ex) { Log.Error("client", "Pending matchmaking switch not applied: " + ex.Message); return false; }
        }
        try { Changed?.Invoke(); } catch { }
        return true;
    }

    private void ApplyLiveSwitch(LoadedConfig target)
    {
        var mm = target.Config.Matchmaking;
        if (!string.IsNullOrWhiteSpace(mm.MatchUrl) && HookBlocksOnline() is { } why)
            throw new ApiException(409, "hook_required", why);
        var from = Config.Config.Matchmaking.Label;
        var oldUrl = Config.Config.Matchmaking.MatchUrl;
        var oldSecret = ConfigLoader.TagSecret(Config);
        Parity.PinRunningCabs(oldUrl, oldSecret);   // [2026-12-08 presence] before anything changes
        SyncLiveSecret(target);
        if (Server?.Context.Rooms is Exvs2.CardServer.Core.Matchmaking.LiveMatchmaking live)
            live.Swap(mm, ConfigLoader.TagSecret(target));
        Config = target;
        PendingMatchSwitch = null;
        Settings.RestartNeeded = false;
        Settings.Save(Config.DataDir);
        Log.Info("client", $"Matchmaking switched live from {from} to {(mm.MatchUrl.Length == 0 ? "offline (none)" : mm.Label)}, no card server restart. Cabs use it from their next start.");
        _ = Matchmaker.CheckAsync(mm.MatchUrl, _cts.Token);
        // [2026-11-21] leave the previous matchmaker's player list now, so stale rows don't linger until the 90 s TTL
        _ = Parity.AfterLiveSwitchAsync(oldUrl, oldSecret, _cts.Token);
    }

    /// <summary>
    /// [2026-12-17] Deletes timestamped sidecar backups this Client used to leave in each game folder (and in this
    /// Client's data folder). The newest copy of a file is kept as <c>file.bak</c> when that backup is not already
    /// there. Original exe copies (<c>.bak-original-</c>) are left alone.
    /// </summary>
    void RemoveOldSidecarBackups()
    {
        try
        {
            var n = 0;
            try
            {
                foreach (var g in Games.List())
                    if (!string.IsNullOrWhiteSpace(g.Path)) n += SidecarBackup.CollapseCab(g.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { }
            if (!string.IsNullOrWhiteSpace(Config.DataDir)) n += SidecarBackup.CollapseDirectory(Config.DataDir);
            foreach (var exe in new[] { Lm.Settings.OfficialExePath, Lm.Settings.LiteExePath })
            {
                if (string.IsNullOrWhiteSpace(exe)) continue;
                var dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrEmpty(dir)) n += SidecarBackup.CollapseDirectory(dir);
            }
            if (n > 0) Log.Info("gamefolders", "Removed " + n + " old backup file(s). One .bak per file is kept.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { Log.Warn("gamefolders", "Couldn't remove old backup files: " + ex.GetType().Name); }
    }

    /// <summary>Null when every game folder with a cab exe has an official hook (after an install attempt). Otherwise the message that blocks going online.</summary>
    public string? HookBlocksOnline()
    {
        IEnumerable<(string Name, string Path)> folders;
        try { folders = Games.List().Select(g => (g.Name, g.Path)); }
        catch (Exception) { folders = Array.Empty<(string, string)>(); }
        var trust = Parity.Cabs.Hooks;
        var folderList = folders.ToList();
        // the hook comes first (the Client can install it); then the card reader (the Client never ships one; a swap is only when the player asks)
        // the game exe is last: the Client never ships or replaces one, so it only says what to restore
        // [2026-12-06 integrity gate] the card server cuts each failing cab off by itself (CabIntegrityGate), so one bad cab no longer stops
        // the good ones from going online: this blocks only when every game folder fails (or the official LM exe is modified). The hook install
        // attempt inside HookPolicy.BlocksOnline still runs, so a missing hook is repaired first.
        var hookWhy = HookPolicy.BlocksOnline(Hooks, trust, folderList);
        string? why;
        if (!folderList.Any(f => CabIntegrity.Judged(f.Path))) why = hookWhy ?? GameExePolicy.LmBlocksOnline(Parity.Cabs.GameExes, OfficialLmExeToCheck());
        else if (Parity.Integrity.AllBlocked())
            why = hookWhy ?? CardReaderPolicy.BlocksOnline(Parity.Cabs.CardReaders, folderList)
                ?? GameExePolicy.BlocksOnline(Parity.Cabs.GameExes, folderList, OfficialLmExeToCheck())
                ?? Parity.Integrity.BannerLines().FirstOrDefault();
        else why = GameExePolicy.LmBlocksOnline(Parity.Cabs.GameExes, OfficialLmExeToCheck());
        HookOnlineWarning = string.IsNullOrWhiteSpace(Config.Config.Matchmaking.MatchUrl) ? why : why;
        // Keep the banner when already online and still blocked; clear it when not going online and nothing is blocked.
        if (string.IsNullOrWhiteSpace(Config.Config.Matchmaking.MatchUrl) && why is null) HookOnlineWarning = null;
        else if (!string.IsNullOrWhiteSpace(Config.Config.Matchmaking.MatchUrl)) HookOnlineWarning = why;
        return why;
    }

    /// <summary>Installs the bundled hook into folders that are not running, reports official hashes to the matchmaker, and warns if already online without an official hook.</summary>
    /// <summary>
    /// [2026-12-15] Every Client start: each Game folder / Cab that isn't running gets every netcode key of its xinput-hook.ini put back to
    /// exactly the shipped template value (a missing key is written, never skipped) and its dev menu input latency (keyDelay) put back to
    /// <see cref="Exvs2.CardServer.Local.GameFiles.DevMenuSupport.KeyDelayDefault"/>. Each file is backed up first. A cab that is running,
    /// or whose file is locked, is left alone and plays offline until its settings match (<see cref="NetcodeCabGate"/>). Never throws.
    /// </summary>
    public void ResetNetcodeOnLaunch()
    {
        IReadOnlyList<Exvs2.CardServer.Local.GameFiles.GameFolderEntry> folders;
        try { folders = Games.List(); } catch (Exception ex) when (ex is not OperationCanceledException) { return; }
        foreach (var g in folders)
        {
            if (!Directory.Exists(g.Path)) continue;
            var name = CabNameSafe(g);
            try
            {
                var hasHook = File.Exists(Path.Combine(g.Path, Exvs2.CardServer.Local.GameFiles.HookDllSettings.IniName))
                    || File.Exists(Path.Combine(g.Path, Exvs2.CardServer.Local.GameFiles.ExeFingerprints.HookDllName));
                if (hasHook)
                {
                    if (Hooks.FolderIsRunning(g.Path))
                    {
                        if (Hooks.FolderNetcodeMismatches(g.Path).Count > 0)
                            Log.Warn("hook", name + ": netcode settings aren't the standard settings and weren't put back because the cab is running. It plays offline until it is closed and started again.");
                    }
                    else
                    {
                        Hooks.EnsureIniKeys(g.Path, dropRetired: false);
                        if (Hooks.LastNetcodeReset.Count > 0)
                            Log.Info("hook", name + ": netcode settings put back to the standard settings (" + string.Join(", ", Hooks.LastNetcodeReset.Take(8)) + (Hooks.LastNetcodeReset.Count > 8 ? $", and {Hooks.LastNetcodeReset.Count - 8} more" : "") + ").");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Exvs2.CardServer.Local.GameFiles.GameFolderException)
            { Log.Warn("hook", name + ": netcode settings couldn't be put back (" + ex.GetType().Name + "). It plays offline until they match."); }
            try
            {
                var (lockOk, lockLine) = Games.InputDelayLockOff(g.Id);
                if (lockLine is not null) (lockOk ? (Action<string, string>)Log.Info : Log.Warn)("gamefolders", name + ": " + lockLine);
                var (ok, line) = Games.KeyDelayToDefault(g.Id);
                if (line is not null) (ok ? (Action<string, string>)Log.Info : Log.Warn)("gamefolders", name + ": " + line + (ok ? "" : " It plays offline until it matches."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Exvs2.CardServer.Local.GameFiles.GameFolderException)
            { Log.Warn("gamefolders", name + ": input latency couldn't be put back (" + ex.GetType().Name + "). It plays offline until it matches."); }
        }
    }

    string CabNameSafe(Exvs2.CardServer.Local.GameFiles.GameFolderEntry g) { try { return CabName(g.Id); } catch (Exception) { return g.Name; } }

    public void PrepareShippedHooks()
    {
        Hooks.Catalog ??= Backups;
        Games.Catalog ??= Backups;
        Exvs2.CardServer.Core.Matchmaking.HookReport.Current = () =>
        {
            try { return HookPolicy.OfficialFingerprints(Parity.Cabs.Hooks, Games.List().Select(g => g.Path)); }
            catch (Exception) { return null; }
        };
        Exvs2.CardServer.Core.Matchmaking.HookReport.CurrentNet = () =>
        {
            try { var n = HookNet(); return (n.Version.Length > 0 ? n.Version : null, n.Net.Known ? $"{n.Net.Proto};{n.Net.Min};{n.Net.Max}" : null); }
            catch (Exception) { return (null, null); }
        };
        Exvs2.CardServer.Core.Matchmaking.HookReport.CurrentProfile = () =>
        {
            // one value: with cabs that disagree the header says nothing (the Home notice covers it) instead of a list
            try { var p = NetcodeProfile(); return p.Conflict ? null : p.Wire; }
            catch (Exception) { return null; }
        };
        try
        {
            foreach (var r in Hooks.AutoInstallAll(Games.List().Select(g => g.Path), Parity.Cabs.Hooks))
            {
                var name = Path.GetFileName(r.Folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (r.Skip is { } skip) Log.Warn("hook", name + ": " + skip);
                else if (r.Result is { } res && res.State is not "already")
                    (res.State is "skipped" or "error" or "kept-test" ? (Action<string, string>)Log.Warn : Log.Info)("hook", name + ": " + res.Message);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn("hook", "Couldn't install or check the bundled hook: " + ex.Message);
        }
        foreach (var note in Hooks.DefaultsMigrationNotes) Log.Info("hook", note);   // [2026-12-08] one plain line per cab moved once to the new hook defaults
        if (Parity.Cabs.Hooks.OverrideActiveNow())
            Log.Warn("hook", HookTrust.OverrideActive);
        LogCardReaders();
        LogGameExes();
        if (!string.IsNullOrWhiteSpace(Config.Config.Matchmaking.MatchUrl) && HookBlocksOnline() is { } why)
            Log.Warn("hook", why + " The Client stays on this server; a cab with a file that fails the check gets no online matchmaker until it is fixed. Local play still works.");
        else
            HookOnlineWarning = null;
    }

    /// <summary>[2026-12-06 game exe allowlist] The official LM exe the Client would start, or null when the LM isn't in Official mode
    /// (the stand-in, Lite and Custom start no game exe, so none is judged).</summary>
    public string? OfficialLmExeToCheck()
    {
        try { return Lm.Settings.Mode == Exvs2.CardServer.Local.Lm.LmMode.Official ? Lm.ResolveOfficialExe() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>[2026-12-06 game exe allowlist] Logs each game folder whose game exe isn't the original (hash prefix only). Read only; never throws.</summary>
    void LogGameExes()
    {
        try
        {
            foreach (var g in Games.List())
            {
                if (!Directory.Exists(g.Path) || !File.Exists(GameExeTrust.CabPath(g.Path))) continue;
                var ev = Parity.Cabs.GameExes.Evaluate(g.Path, requireOfficial: true, forLaunch: false);
                if (ev.Kind != GameExeTrust.Kind.Ok) Log.Warn("cabs", GameExePolicy.LogLine(g.Name, GameExeTrust.CabFileName, ev));
            }
            if (OfficialLmExeToCheck() is { } lm && File.Exists(lm))
            {
                var ev = Parity.Cabs.GameExes.EvaluateLm(lm, requireOfficial: true, forLaunch: false);
                if (ev.Kind != GameExeTrust.Kind.Ok) Log.Warn("cabs", GameExePolicy.LogLine("LM", GameExeTrust.LmFileName, ev));
            }
            if (Parity.Cabs.GameExes.OverrideActiveNow()) Log.Warn("cabs", "A test game exe override is active (data/" + GameExeTrust.OverrideFileName + ").");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { }
    }

    /// <summary>[2026-12-06] Logs each game folder whose bngrw.dll isn't a supported one (hash prefix only). Read only; never throws.</summary>
    void LogCardReaders()
    {
        try
        {
            foreach (var g in Games.List())
            {
                if (!Directory.Exists(g.Path) || !File.Exists(Path.Combine(g.Path, Exvs2.CardServer.Local.Parity.ExactExeRunningCheck.CabExe))) continue;
                var ev = Parity.Cabs.CardReaders.Evaluate(g.Path, requireSupported: true, forLaunch: false);
                if (ev.Kind != CardReaderTrust.Kind.Ok) Log.Warn("cabs", CardReaderPolicy.LogLine(g.Name, ev));
            }
            if (Parity.Cabs.CardReaders.OverrideActiveNow()) Log.Warn("cabs", "A test bngrw.dll override is active (data/" + CardReaderTrust.OverrideFileName + ").");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { }
    }

    /// <summary>A test-hook override file is present and lists at least one SHA-256. Null when the override is off.</summary>
    public string? HookTestWarning => Parity.Cabs.Hooks.OverrideActiveNow() ? HookTrust.OverrideActive : null;

    /// <summary>Server browser "Use this server": makes that row the active matchmaking server with its own saved secret.
    /// An invite-only server with no key yet is refused; the caller should show <see cref="ClientTagKeys.InviteNeededMessage"/>.</summary>
    public void UseServer(string id) => UseServerAsync(id).GetAwaiter().GetResult();

    /// <summary>Async form of <see cref="UseServer"/>: asks the server for a key first when none is saved, then refuses if it is still locked.</summary>
    public async Task UseServerAsync(string id, CancellationToken ct = default, bool requireOfficialHook = true)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EXVS2_TAG_SECRET")))
            throw new ApiException(409, "env_secret", "EXVS2_TAG_SECRET is set for this program, so per-server secrets can't be used. Remove it and start again.");
        var e = Servers.Get(id);
        Servers.MarkKept(id);   // [2026-12-08] picking a server makes it the player's own: a master dropping it later never hides it
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EXVS2_TAG_SECRET")) && !Servers.HasSecret(id))
        {
            try { await TagKeys.EnsureAsync(id, ct: ct); }
            catch (ApiException) { throw; }
            catch (Exception ex) { Log.Warn("settings", "Couldn't get a key: " + ex.GetType().Name); }
        }
        TagKeys.ThrowIfBlocked(id);
        if (requireOfficialHook && !string.IsNullOrWhiteSpace(e.MatchUrl) && HookBlocksOnline() is { } why)
            throw new ApiException(409, "hook_required", why);
        WriteMatchConfig(e.MatchUrl, e.Label);
        var live = Config.InData(Config.Config.Matchmaking.TagSecretFile);
        if (Servers.ReadSecret(id) is { } secret) SecretFiles.WriteText(live, secret);
        else SecretFiles.Delete(live);   // never send another server's secret
        Settings.Save(Config.DataDir);
        Log.Info("settings", $"Matchmaking server chosen: {e.Label} (tag secret {(Servers.HasSecret(id) ? "saved for it" : "not saved for it: asking it for this Client's own key")}).");
        RequestLiveSwitch();
        try { await Moderation.OnceAsync(ct); } catch (OperationCanceledException) { throw; } catch (Exception) { }
        // [2026-11-22 tag keys] no secret saved: get this Client's own key in the background (the page shows the status)
        if (!Servers.HasSecret(id)) _ = Task.Run(async () => { try { await TagKeys.EnsureAsync(id); } catch (Exception ex) { Log.Warn("settings", "Couldn't get a key: " + ex.GetType().Name); } });
    }

    /// <summary>[2026-11-27 plan §9.8] Switch a saved server from its plain-HTTP port 28090 address to the usual
    /// HTTPS port 28443 address. Updates the active matchmaking URL too when this row is the one in use, so the
    /// server book and cardserver.json stay in agreement.</summary>
    public string SwitchServerToHttps(string id)
    {
        var e = Servers.Get(id);
        var https = HttpsUpgradeUrl(e.MatchUrl) ?? throw new ApiException(400, "no_https_offer", "This server has no usual HTTPS address to switch to. HTTPS is offered for public plain HTTP on port 28090.");
        if (Servers.FindByUrl(https) is { } other && other.Id != id)
            throw new ApiException(409, "duplicate", "Another server in the list already uses the HTTPS address.");
        var active = ServerBook.Key(e.MatchUrl) == ServerBook.Key(SelectedMatchUrl());
        Servers.Update(id, null, null, https, HttpsFirst.ModeHttps);
        if (active)
        {
            WriteMatchConfig(https, e.Label);
            Settings.Save(Config.DataDir);
            // Same host, HTTPS port only: save even if a live switch is blocked (no bundled hook). The new address is
            // already on disk; cabs pick it up at their next start, like any other saved matchmaking change.
            try { RequestLiveSwitch(); }
            catch (ApiException ex) when (ex.Code == "hook_required")
            { Log.Warn("settings", "HTTPS address saved. The live switch needs the official hook: " + ex.Message); }
        }
        Log.Info("settings", active
            ? "Matchmaking server switched to the HTTPS address (used after the current game or match ends, or immediately if none is running)."
            : "A saved matchmaking server was switched to its HTTPS address.");
        return https;
    }

    /// <summary>Server browser: save a server's tag secret. If it is the active server, it is live after the restart.</summary>
    /// <summary>The configured URL on disk, including setup changes not loaded by the running game host yet.</summary>
    public string SelectedMatchUrl()
    {
        try { return Config.Path is { } p && File.Exists(p) ? ConfigLoader.Load(p).Config.Matchmaking.MatchUrl : Config.Config.Matchmaking.MatchUrl; }
        catch { return Config.Config.Matchmaking.MatchUrl; }
    }

    public bool ClearServerSecret(string id)
    {
        Servers.Get(id); Servers.ClearSecret(id); TagKeys.Forget(id);
        var active = Servers.FindByUrl(SelectedMatchUrl())?.Id == id;
        if (active)
        {
            SecretFiles.Delete(Config.InData(Config.Config.Matchmaking.TagSecretFile));
            RequestLiveSwitch();
        }
        return active;
    }

    public bool SetServerSecret(string id, string secret, bool ownKey = false)
    {
        Servers.SetSecret(id, secret);
        if (!ownKey) TagKeys.Forget(id);
        var active = Servers.FindByUrl(SelectedMatchUrl())?.Id == id;
        if (active) { SecretFiles.WriteText(Config.InData(Config.Config.Matchmaking.TagSecretFile), secret.Trim()); RequestLiveSwitch(); }
        if (!ownKey) Log.Info("settings", "A tag secret was saved for a matchmaking server (never shown).");
        return active;
    }

    private void WriteMatchConfig(string match, string? label)
    {
        var path = Config.Path ?? Path.Combine(Config.BaseDir, ConfigLoader.FileName);
        var root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject()
            : JsonSerializer.SerializeToNode(Config.Config, ServerConfig.JsonOptions)!.AsObject();
        root["matchmaking"] ??= new JsonObject();
        root["matchmaking"]!["matchUrl"] = match;
        if (label is not null) root["matchmaking"]!["label"] = label.Trim()[..Math.Min(label.Trim().Length, 40)];
        AtomicSettings.Write(path, root.ToJsonString(ServerConfig.JsonOptions));
        if (Config.Path is null) Config = Config with { Path = path };
    }

    private async Task MonitorAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            await Matchmaker.CheckAsync(Config.Config.Matchmaking.MatchUrl, _cts.Token);
            await TickAutoHttpsAsync(_cts.Token).ConfigureAwait(false);
            QueueNotifications();
            TryApplyPendingSwitch();
            try { await UpdateTickAsync(); } catch (OperationCanceledException) { break; }
            try { await PresenceTickAsync(); } catch (OperationCanceledException) { break; }
            // [2026-11-22 tag keys] get / renew this Client's own key for the servers in use
            try { await TagKeys.TickAsync(_cts.Token); } catch (OperationCanceledException) { break; } catch (Exception ex) { Log.Warn("settings", "Tag key check failed: " + ex.GetType().Name); }
            if (Lm.ShouldStopForOtherLm && Lm.Status().State == LmState.Running)
            {
                await Lm.StopAsync();
                Log.Warn("lm", "Another LM appeared on the LAN; the built-in LM switched off to avoid 21-11. Use Settings to start it again after the other LM is closed.");
            }
            try { Changed?.Invoke(); } catch { }
            try { await Task.Delay(10_000, _cts.Token); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Tests: pretend the LM is running so stop-then-save and refusal can be checked without binding ports.</summary>
    public bool TreatLmAsRunning { get; set; }

    /// <summary>Tests: pretend a cab is running so a confirmed LM save stays refused.</summary>
    public bool TreatCabsAsRunning { get; set; }

    /// <summary>The built-in, Official or Lite LM is starting or already up.</summary>
    public bool LmIsBusy => TreatLmAsRunning || Lm.Status().State is Exvs2.CardServer.Local.Lm.LmState.Running or Exvs2.CardServer.Local.Lm.LmState.Checking;

    /// <summary>A game cab on this PC is running.</summary>
    public bool CabsAreRunning
    {
        get
        {
            if (TreatCabsAsRunning) return true;
            try { return Parity.Cabs.RunningCab() is not null; } catch { return false; }
        }
    }

    public async Task ApplySettingsAsync(SettingsEdit edit, HttpContext? h = null)
    {
        // [2026-12-13 Home facelift] Customize on Home saves on every change: just the layout, no log line.
        if (edit.OnlyHomeLayout())
        {
            Settings.HomeLayout = HomeLayout.FromEdit(edit.HomeLayout!);
            Settings.Save(Config.DataDir);
            return;
        }
        if (edit.HomeLayout is { } hl) Settings.HomeLayout = HomeLayout.FromEdit(hl);
        // Validate the whole request before writing any setting.
        var name = edit.Name?.Trim();
        if (name is not null && (name.Length is < 1 or > 40 || name.Any(char.IsControl))) throw new ApiException(400, "name", "Server name must be 1-40 printable characters.");
        string? match = null;
        if (edit.MatchUrl is not null)
            match = edit.PlainHttp == true && !HttpsFirst.TypedHttps(edit.MatchUrl)
                ? NormalizeMatchUrl(edit.MatchUrl) ?? throw new ApiException(400, "match_url", HttpsFirst.BadMatch)
                : await PreferMatchUrlOnAddAsync(edit.MatchUrl, h?.RequestAborted ?? default);
        if (edit.Lm is { } lm && lm.Validate() is { } lmErr) throw new ApiException(400, "lm", lmErr);
        if (edit.ConfirmLm == true)
        {
            var preview = LmSettingsPreview.Build(this, edit);
            if (LmSettingsPreview.RefuseConfirmed(preview, true) is { } refuse)
                throw new ApiException(409, "lm_running", refuse);
            // No cab is running: stop the in-process stand-in (or Official/Lite) so the mode can change, then ApplyAsync starts the new mode.
            if (preview.HasLmChanges && preview.LmRunning)
            {
                await Lm.StopAsync();
                TreatLmAsRunning = false;
            }
        }
        if (edit.TagSecret is { Length: > 0 } ts && ts.Trim().Any(char.IsControl)) throw new ApiException(400, "secret", "The tag secret must be one line.");
        if (edit.TagSecret?.Length > 4096 || edit.RelayToken?.Length > 4096 || edit.LmCode?.Length > 4096) throw new ApiException(400, "secret", "Secret is too long.");
        // [2026-11-19] Relay mode is useless without a hub address and token: refuse instead of saving and failing quietly.
        if (edit.Lm is { Mode: Exvs2.CardServer.Local.Lm.LmMode.Relay } rl)
        {
            if (string.IsNullOrWhiteSpace(rl.HubHost)) throw new ApiException(400, "relay_hub", "Relay mode needs the hub's address. Ask your hub operator for it.");
            if (Exvs2.CardServer.Local.Lm.LmSettings.HubHostProblem(rl.HubHost, string.IsNullOrWhiteSpace(edit.RelayToken) ? Lm.ReadRelayTokenForCheck() : edit.RelayToken) is { } hb)
                throw new ApiException(400, "relay_hub", hb);
            if (rl.CardSignin)
            {
                // [2026-11-20 card sign-in] no token: the card signs in. Which card is decided here, never by the request.
                rl.HubPassUrl = Exvs2.CardServer.Local.Lm.LmSettings.NormalizePassUrl(rl.HubPassUrl) ?? throw new ApiException(400, "hub_pass", Exvs2.CardServer.Local.Lm.LmSettings.PassUrlProblem(rl.HubPassUrl)!);
                rl.HubCardUid = ResolveHubCard(h, Settings.Lm.HubCardUid);
            }
            else if (string.IsNullOrWhiteSpace(edit.RelayToken) && !Lm.RelayTokenSet) throw new ApiException(400, "relay_token", "Relay mode needs the hub's relay token. Ask your hub operator for this token, or pick the hub from the master list to sign in with your card, or pick Local LM.");
        }
        if (edit.Lm is { HubHost.Length: > 0 } anyLm && (string.IsNullOrWhiteSpace(edit.RelayToken) ? Lm.ReadRelayTokenForCheck() : edit.RelayToken.Trim()) is { Length: > 0 } tok && anyLm.HubHost.Trim() == tok)
            throw new ApiException(400, "relay_hub", Exvs2.CardServer.Local.Lm.LmSettings.HubHostProblem(anyLm.HubHost, tok)!);
        if (edit.RelayToken is { Length: > 0 } rtk && rtk.Trim().Any(char.IsControl)) throw new ApiException(400, "relay_token", "The relay token must be one line.");
        if (edit.LmCode is { Length: > 0 } lc && (lc.Trim().Any(char.IsControl) || lc.Trim().Length > 128)) throw new ApiException(400, "lm_code", "The private LM join code must be one line of at most 128 characters.");
        if (edit.OperatorPassword is not null && (h is null || edit.OperatorPassword.Length is < 8 or > 256)) throw new ApiException(400, "password", "Use 8-256 characters for the operator password.");
        if (edit.DiscordAppId is { Length: > 0 } da && !DiscordPresence.IsValidAppId(da.Trim())) throw new ApiException(400, "discord", "Use a 15-22 digit Discord Application ID.");
        if (edit.OperatorPassword is not null) Security.ChangePassword(h!, edit.CurrentPassword, edit.OperatorPassword);
        if (name is not null) Settings.Name = name;
        if (match is not null)
        {
            if (match.Length == 0) { WriteMatchConfig("", edit.MatchLabel); SecretFiles.Delete(Config.InData(Config.Config.Matchmaking.TagSecretFile)); RequestLiveSwitch(); }
            else
            {
                // the same server saved on its other scheme is this row, not a second one: it keeps its key and registration
                var e = Servers.Add(match, GivenLabel(edit.MatchLabel), httpsMode: edit.PlainHttp is bool ph ? (ph ? HttpsFirst.ModeHttp : HttpsFirst.ModeAuto) : null);
                e = AdoptPreferredUrl(e, match);
                if (edit.TagSecret is { Length: > 0 }) { Servers.SetSecret(e.Id, edit.TagSecret); TagKeys.Forget(e.Id); }
                await UseServerAsync(e.Id, h?.RequestAborted ?? default, requireOfficialHook: Settings.SetupComplete);
            }
        }
        else if (edit.TagSecret is { Length: > 0 } tag)
        {
            // A secret for the current server: saved for that server too, so switching back keeps it.
            var cur = SelectedMatchUrl();
            if (cur.Length > 0) SetServerSecret((Servers.FindByUrl(cur) ?? Servers.Add(cur, GivenLabel(Config.Config.Matchmaking.Label))).Id, tag);
            else { SecretFiles.WriteText(Config.InData(Config.Config.Matchmaking.TagSecretFile), tag.Trim()); RequestLiveSwitch(); }
        }
        if (!string.IsNullOrWhiteSpace(edit.RelayToken)) Lm.SetRelayToken(edit.RelayToken);
        if (edit.ClearLmCode == true) Lm.SetLmCode(null);
        else if (!string.IsNullOrWhiteSpace(edit.LmCode)) Lm.SetLmCode(edit.LmCode);
        if (edit.Lm is { } next)
        {
            if (!next.CardSignin) next.HubCardUid = Settings.Lm.HubCardUid ?? "";   // the request can't pick a card
            next.LmCode = null; // join code lives in data/lm.code, never in client.json
            Settings.Lm = next;
            await Lm.ApplyAsync(next, _cts.Token);
        }
        if (edit.Update is { } up)
        {
            if (up.FeedUrl is { } feed && feed.Trim().Length > 0 && !Exvs2.CardServer.Local.Update.Updater.FeedAllowed(feed.Trim())) throw new ApiException(400, "feed", "The update feed must be an https address.");
            if (up.Channel is { } ch) Settings.Update.Channel = ch;
            Settings.Update.NormalizeChannel();
            if (up.Mode is { } md) Settings.Update.Mode = md;
            if (up.CheckOnStart is { } cos) Settings.Update.CheckOnStart = cos;
            if (up.CheckHours is { } ch2) Settings.Update.CheckHours = Math.Clamp(ch2, 1, 48);
            if (up.Notify is { } notifyOn) Settings.Update.Notify = notifyOn;
            if (up.FeedUrl is { } f2) Settings.Update.FeedUrl = f2.Trim().Length == 0 ? Exvs2.CardServer.Local.Update.ReleaseFeed.DefaultFeed : f2.Trim();
            _nextUpdateCheck = DateTimeOffset.Now; _toldUpdate = false; _toldHook = false;
        }
        if (edit.CompleteSetup is bool complete)
        {
            Settings.SetupComplete = complete;
            if (complete) Settings.SetupProgress = new SetupProgress();   // re-running Setup starts at step 1, prefilled from the saved settings
        }
        if (edit.DiscordPresence is bool dp) Settings.DiscordPresence = dp;
        if (edit.DiscordAppId is { } appId)
        {
            appId = appId.Trim();
            if (appId.Length > 0 && !DiscordPresence.IsValidAppId(appId)) throw new ApiException(400, "discord", "The Discord Application ID is the 15-22 digit number from the Discord developer portal.");
            // Blank or the built-in id means "use the built-in id".
            Settings.DiscordAppId = appId.Length == 0 || appId == DiscordPresence.DefaultAppId ? "" : appId;
        }
        if (edit.Notifications is bool nt) Settings.Notifications = nt;
        if (edit.OpenWebOnStart is bool ow) Settings.OpenWebOnStart = ow;
        if (edit.WebUiMode is { } wm)
        {
            wm = wm.Trim().ToLowerInvariant();
            if (wm != ClientSettings.WebUiWindow && wm != ClientSettings.WebUiBrowser) throw new ApiException(400, "web_ui_mode", "Pick window or browser.");
            Settings.WebUiMode = wm;
        }
        if (edit.StartLmOnStart is bool sl) Settings.StartLmOnStart = sl;
        if (edit.CloseToTray is bool ct) Settings.CloseToTray = ct;
        if (edit.HookPatches is { } hp) Settings.HookPatches = new HookPatchChoice { Install = hp.Install, PairKeepSearching = hp.PairKeepSearching, FreePlayNoEnd = hp.FreePlayNoEnd, DynamicInputDelay = hp.DynamicInputDelay };
        if (edit.BackupOtherHooks is bool boh) Settings.BackupOtherHooks = boh;
        if (edit.NetcodeUnlocked is bool) { Settings.NetcodeUnlocked = false; Hooks.LockNetcode = true; }   // [2026-12-15] netcode can't be unlocked any more
        if (edit.BackupConfigs is bool bc) Settings.BackupConfigs = bc;
        if (edit.BackupKeep is int keep)
        {
            if (keep < 0 || keep > 9999) throw new ApiException(400, "backup_keep", "How many backups to keep is 0 (keep all) or a number up to 9999.");
            Settings.BackupKeep = keep;
        }
        if (edit.CustomRooms is bool cr) Settings.CustomRooms = cr;
        if (edit.Friends is bool fr) Settings.Friends = fr;
        if (edit.Teams is bool tm) Settings.Teams = tm;
        if (edit.ReplayDownloadsForOwners is bool rd) Settings.ReplayDownloadsForOwners = rd;
        if (edit.CabUploads is bool cu) Settings.CabUploads = cu;
        if (edit.ContinueHookDiagnostics is bool cd) Settings.ContinueHookDiagnostics = cd;
        // [2026-12-17] edit.ClassProgression is ignored: class promotion and demotion is always on.
        if (edit.LanWebAccess is bool lan && lan != Settings.LanWebAccess)
        {
            if (lan && !Security.PasswordSet) throw new ApiException(400, "lan_password", "Set an operator password before allowing other devices on the LAN.");
            Settings.LanWebAccess = lan; Settings.RestartNeeded = true;
        }
        if (edit.RouterPortMap is bool rpm && rpm != Settings.RouterPortMap)
        {
            Settings.RouterPortMap = rpm;
            Log.Info("settings", rpm ? "Automatic router port opening turned on." : "Automatic router port opening turned off.");
            PortMap.Poke();
        }
        Settings.Save(Config.DataDir);
        Log.Info("settings", "Client settings saved (secrets are never shown).");
        Changed?.Invoke();
    }

    /// <summary>[2026-11-20 card sign-in] The card that signs in to the hub: the card signed in on this web page (its
    /// owner), else the one already chosen, else this Client's only card. Several cards and nobody signed in: refused.</summary>
    internal string ResolveHubCard(HttpContext? h, string? saved)
    {
        var cards = Server?.Context.Cards ?? throw new ApiException(503, "card_server", "The card server isn't running yet; try again in a few seconds.");
        if (h is not null && Security.Owner(h) is long id && cards.FindById(id) is { } mine) return mine.Uid;
        if (saved is { Length: > 0 } && cards.FindByUid(saved) is not null) return saved;
        var n = cards.CardCount();
        if (n == 1 && cards.List(null, 1, 1).Items is [var only] && cards.FindById(only.CardId) is { } c) return c.Uid;
        throw new ApiException(400, "hub_card", n == 0
            ? "Card sign-in needs a card on this Client. Insert your card on a cab once (or import your old card server), then save again."
            : "This Client has several cards. Sign in with yours on My card first, so the hub knows which card to use, then save again.");
    }

    /// <summary>[2026-11-20 card sign-in] Name of the card chosen for hub sign-in (for the Settings page), or null.</summary>
    internal string? HubCardName()
    {
        var uid = Settings.Lm.HubCardUid;
        if (string.IsNullOrWhiteSpace(uid)) return null;
        try { return Server?.Context.Cards.FindByUid(uid) is { } c ? (string.IsNullOrWhiteSpace(c.Name) ? $"card {c.CardId}" : c.Name) : null; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// [2026-11-23] Collapse saved-server rows that share an address+port, then repoint cab folders and
    /// listen.extraGame at the survivor. Safe to run at startup and after a master-list import.
    /// </summary>
    public IReadOnlyList<ServerBook.Merge> DedupSavedServers()
    {
        List<string> refs;
        try { refs = Games.List().Select(e => e.MatchServerId).Where(id => !string.IsNullOrWhiteSpace(id)).Cast<string>().ToList(); }
        catch { refs = new(); }
        var prefer = Servers.FindByUrl(Config.Config.Matchmaking.MatchUrl)?.Id;
        var changes = Servers.MergeDuplicates(prefer, refs, Config.Config.Matchmaking.MatchUrl);
        if (changes.Count == 0) return changes;
        foreach (var m in changes)
        {
            try
            {
                foreach (var e in Games.List())
                    if (string.Equals(e.MatchServerId, m.FromId, StringComparison.OrdinalIgnoreCase))
                        Games.SetMatchServer(e.Id, m.ToId);
            }
            catch (Exception ex) when (ex is GameFolderException or IOException or InvalidOperationException)
            { Log.Warn("client", "Couldn't repoint a cab after merging duplicate servers: " + ex.Message); }
            try { TagKeys.Forget(m.FromId); } catch { }
        }
        try { CabGamePorts.RemapListenServers(this, changes); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { Log.Warn("client", "Couldn't update listen ports after merging duplicate servers: " + ex.Message); }
        Log.Info("client", $"Merged {changes.Count} duplicate matchmaking server(s) in the server browser.");
        return changes;
    }

    public static string? NormalizeMatchUrl(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return "";
        var bare = !s.Contains("://", StringComparison.Ordinal);
        if (bare) s = "http://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(u.UserInfo)) return null;
        var b = new UriBuilder(u);
        // A bare host means the matchmaker's usual port; a full URL is kept as written.
        if (bare && u.IsDefaultPort && !u.Authority.Contains(':')) b.Port = 28090;
        if (u.AbsolutePath is "" or "/") b.Path = "/match";
        b.Query = ""; b.Fragment = "";
        return b.Uri.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>Operator-chosen private folder for patch files. Empty restores the default under the data directory.</summary>
    public void SetPatchesDir(string? path)
    {
        path = (path ?? "").Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path))
        {
            Settings.PatchesDir = "";
            Settings.Save(Config.DataDir);
            Directory.CreateDirectory(Patches.PatchesDir);
            Log.Info("exepatches", "Patch files folder reset to the default under the data directory.");
            return;
        }
        if (!Path.IsPathFullyQualified(path)) throw new ApiException(400, "path", "Use the full path of the folder that holds your private patch files.");
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw new ApiException(400, "path", "Network folders can't be used; use a folder on this PC.");
        Directory.CreateDirectory(path);
        Settings.PatchesDir = Path.GetFullPath(path);
        Settings.Save(Config.DataDir);
        Log.Info("exepatches", "Patch files folder updated.");
    }

    // [2026-11-19] Native pickers: one at a time; a picker that "returns cancelled" in under a second almost certainly never
    // showed (behind the browser, owner minimized/hidden) and is logged so it can be diagnosed from the Log tab.
    public const string PickerDidntOpen = "The folder picker didn't open. Check behind your browser, or type the path.";
    internal static TimeSpan QuickCancel { get; set; } = TimeSpan.FromSeconds(1);
    private readonly SemaphoreSlim _pickerGate = new(1, 1);
    private static readonly object PickerBusy = new { available = true, cancelled = true, busy = true, message = "A picker is already open on this PC. Check behind your browser (look for it on the taskbar), or type the path." };

    private async Task<(string? Path, bool Quick, bool Busy)> RunPickerAsync(string what, Func<Task<string?>> open)
    {
        if (!await _pickerGate.WaitAsync(0)) { Log.Warn("client", $"A {what} was asked for while another picker is still open."); return (null, false, true); }
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string? raw;
            try { raw = await open(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error("client", $"The {what} failed to open ({ex.GetType().Name}: {ex.Message}). Type the path instead.");
                throw new ApiException(500, "picker", "The picker couldn't open on this PC. Type the path instead.");
            }
            sw.Stop();
            var quick = string.IsNullOrWhiteSpace(raw) && sw.Elapsed < QuickCancel;
            if (quick) Log.Warn("client", $"The {what} returned without a choice after {sw.ElapsedMilliseconds} ms, so it probably never showed (behind another window, or the Client window minimized).");
            else if (string.IsNullOrWhiteSpace(raw)) Log.Info("client", $"The {what} closed without a choice after {sw.ElapsedMilliseconds} ms.");
            return (raw, quick, false);
        }
        finally { _pickerGate.Release(); }
    }

    /// <summary>
    /// Open the Client window's native folder picker. Only for a request already checked as operator + this PC.
    /// Returns <c>available=false</c> when there is no window (headless / no display).
    /// </summary>
    public async Task<object> BrowseGameFolderAsync(CancellationToken ct = default)
    {
        var pick = FolderPicker;
        if (pick is null) return new { available = false, message = "There's no window on this PC to show a folder picker. Type the full path instead." };
        var (raw, quick, busy) = await RunPickerAsync("folder picker", () => pick(ct));
        if (busy) return PickerBusy;
        if (string.IsNullOrWhiteSpace(raw)) return new { available = true, cancelled = true, quick, message = quick ? PickerDidntOpen : null };
        var path = Path.GetFullPath(raw.Trim().Trim('"'));
        var exe = Path.Combine(path, Exvs2.CardServer.Local.Parity.ExactExeRunningCheck.CabExe);
        var found = File.Exists(exe);
        return new
        {
            available = true, cancelled = false, path, exeFound = found,
            warning = found ? null : "This folder doesn't contain vsac29_Release.exe. You can still add it, or pick a different folder.",
        };
    }

    /// <summary>Old card server import: open the window's file picker (a .db) or folder picker. Operator + this PC only.</summary>
    public async Task<object> BrowseOldServerAsync(OldServerPick kind, CancellationToken ct = default)
    {
        var pick = OldServerPicker;
        if (pick is null) return new { available = false, message = "There's no window on this PC to show a picker. Type the full path instead." };
        var (raw, quick, busy) = await RunPickerAsync(kind == OldServerPick.Folder ? "folder picker" : "file picker", () => pick(kind, ct));
        if (busy) return PickerBusy;
        if (string.IsNullOrWhiteSpace(raw)) return new { available = true, cancelled = true, quick, message = quick ? PickerDidntOpen : null };
        var path = Path.GetFullPath(raw.Trim().Trim('"'));
        // A folder is searched by Preview (it reports what it finds); a picked file should simply exist.
        string? warning = kind == OldServerPick.Database && !File.Exists(path) ? "That file doesn't exist." : null;
        return new { available = true, cancelled = false, path, warning };
    }

    /// <summary>
    /// Open the window's native folder or file picker for a <c>data-browse</c> path box.
    /// Kind is dir, json, patch, db, or any (a file dialog with *.exe and all files; a folder can still be typed).
    /// Operator + this PC only. Does not use the game-folder picker (that one warns about vsac29_Release.exe).
    /// </summary>
    public async Task<object> BrowsePathAsync(string? kind, CancellationToken ct = default)
    {
        var req = PathPick.ForKind(kind);
        var pick = PathPicker;
        if (pick is null)
        {
            // A folder-only box can still use the game-folder window picker when the general one isn't wired.
            if (req.Folder && FolderPicker is { } folders)
            {
                var (fbRaw, fbQuick, fbBusy) = await RunPickerAsync("folder picker", () => folders(ct));
                if (fbBusy) return PickerBusy;
                if (string.IsNullOrWhiteSpace(fbRaw)) return new { available = true, cancelled = true, quick = fbQuick, message = fbQuick ? PickerDidntOpen : null };
                return new { available = true, cancelled = false, path = Path.GetFullPath(fbRaw.Trim().Trim('"')), warning = (string?)null };
            }
            return new { available = false, message = "There's no window on this PC to show a picker. Type the full path instead." };
        }
        var (raw, quick, busy) = await RunPickerAsync(req.Folder ? "folder picker" : "file picker", () => pick(req, ct));
        if (busy) return PickerBusy;
        if (string.IsNullOrWhiteSpace(raw)) return new { available = true, cancelled = true, quick, message = quick ? PickerDidntOpen : null };
        var path = Path.GetFullPath(raw.Trim().Trim('"'));
        string? warning = !req.Folder && !File.Exists(path) ? "That file doesn't exist." : null;
        return new { available = true, cancelled = false, path, warning };
    }

    /// <summary>[2026-11-22] The open web UI tabs on this PC (see <see cref="TabHub"/>).</summary>
    public TabHub Tabs { get; } = new();
    private readonly SemaphoreSlim _webTabGate = new(1, 1);

    /// <summary>
    /// [2026-11-22] Bring an open web UI tab forward (navigating it to <paramref name="path"/>) instead of opening a
    /// duplicate; a new browser page only when no live tab answers. Never blocks the caller (the Client window).
    /// Current room ("/room") always opens a new tab.
    /// </summary>
    public void OpenWeb(string path = "")
    {
        // [2026-12-01 EXV-114] The desktop Client's own window, unless the operator picked the browser or the web view failed.
        // [2026-12-01] Current room loads in that window too, like every other page; only the browser opens it in a new tab.
        if (UseWebWindow && WebWindow!(path)) return;
        if (IsRoomPath(path)) { OpenWebNewTab(path); return; }
        OpenWebInBrowser(path);
    }

    /// <summary>[2026-12-01 EXV-114] Set by the desktop Client when this PC has a usable system web view. Shows (or raises and
    /// navigates) the built-in web UI window for a path; returns false when the window can't be used, so the browser opens.
    /// Called from any thread.</summary>
    public Func<string, bool>? WebWindow { get; set; }

    /// <summary>[2026-12-01 EXV-114] The built-in window exists on this PC (desktop Client, web view found).</summary>
    public bool WebWindowAvailable => !Headless && WebWindow is not null;
    private bool UseWebWindow => WebWindowAvailable && Settings.WebUiMode != ClientSettings.WebUiBrowser;

    /// <summary>[2026-11-22] Bring an open browser tab of the web UI forward, else a new browser page. Always the browser
    /// (the built-in window's "Open in browser", the tray item, and browser mode).</summary>
    public void OpenWebInBrowser(string path = "")
    {
        if (IsRoomPath(path)) { OpenWebNewTab(path); return; }
        _ = Task.Run(async () =>
        {
            await _webTabGate.WaitAsync();
            try
            {
                try { if (await Tabs.FocusExisting(path)) { Log.Info("client", "Brought the open web UI tab forward."); return; } }
                catch (Exception) { }
                OpenWebNewTab(path);
                // Give the page time to establish its channel before a rapid second click checks again.
                await Task.Delay(1500);
            }
            finally { _webTabGate.Release(); }
        });
    }

    internal static bool IsRoomPath(string path) => path == "/room" || path.StartsWith("/room?", StringComparison.Ordinal) || path.StartsWith("/room#", StringComparison.Ordinal);

    /// <summary>Tests: receives the address instead of starting the browser.</summary>
    internal Action<string>? PageOpener { get; set; }

    /// <summary>Always a new browser page (Current room, or no live tab).</summary>
    public void OpenWebNewTab(string path = "")
    {
        if (PageOpener is { } open) { open(WebUrl + path); return; }
        try { Process.Start(new ProcessStartInfo(WebUrl + path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn("client", "Couldn't open the browser (" + ex.GetType().Name + "). Open " + WebUrl + path + " yourself."); }
    }

    private IReadOnlyList<string> OfficialFolderPaths()
    {
        var list = new List<string>();
        foreach (var e in Games.List())
        {
            try { var s = Games.State(e.Name); if (!string.IsNullOrWhiteSpace(s.Path)) list.Add(s.Path); }
            catch (GameFolderException) { }
        }
        return list;
    }

    /// <summary>[2026-12-05] True when the folder's hook is installed and on with a never-ending free play patch (see <see cref="LmFolderLan.KeepsPlaying"/>).</summary>
    bool HookKeepsPlaying(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return false;
        try { return Exvs2.CardServer.Local.GameFiles.HookDllSettings.KeepsPlaying(Hooks.Read(folder)); }
        catch (Exception) { return false; }
    }

    /// <summary>Cab (config.ini) and LM (lmnfig.ini) IPs from every configured game folder, for stand-in LM auto-pick.</summary>
    internal IReadOnlyList<LmFolderLan> FolderLanHints()
    {
        var list = new List<LmFolderLan>();
        foreach (var e in Games.List())
        {
            try
            {
                var s = Games.State(e.Name);
                list.Add(new LmFolderLan(s.PcbIp, s.LmIp, e.Name, e.LaunchWithPlay, KeepsPlaying: HookKeepsPlaying(s.Path)));
            }
            catch (GameFolderException) { }
        }
        return list;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await Discord.DisposeAsync(); } catch { }
        try { await Parity.DisposeAsync(); } catch { }
        try { await PortMap.DisposeAsync(); } catch { }   // removes the router port mappings
        AutoNetwork.Dispose();
        await Lm.DisposeAsync();
        await _restartGate.WaitAsync();
        if (_monitor is not null) try { await _monitor; } catch (OperationCanceledException) { }
        if (Server is not null) { await Server.App.StopAsync(); await Server.App.DisposeAsync(); }
        Started = false;
        _cts.Dispose();
    }

    /// <summary>Usual plain-HTTP port for a matchmaking server. A port convention, not a server address.</summary>
    public const int DefaultMatchmakerPort = 28090;
    /// <summary>Usual HTTPS port for a matchmaking server (TLS in front of the matchmaker). A port convention, not a server address.</summary>
    public const int DefaultMatchmakerHttpsPort = 28443;

    /// <summary>Join a typed host (and optional port field) the same way Setup does, then normalize. Empty address is
    /// offline (""). Null means the text is not an http(s) matchmaking address.</summary>
    public static string? CombinedMatchUrl(string? addr, string? portText)
    {
        addr = (addr ?? "").Trim();
        if (addr.Length == 0) return "";
        if (!addr.Contains("://", StringComparison.Ordinal))
        {
            var slash = addr.IndexOf('/');
            var hostPart = slash < 0 ? addr : addr[..slash];
            var hasPort = hostPart.StartsWith('[')
                ? hostPart.Contains("]:", StringComparison.Ordinal)
                : hostPart.LastIndexOf(':') > 0;
            if (!hasPort && int.TryParse((portText ?? "").Trim(), out var p) && p is >= 1 and <= 65535)
                addr = $"{hostPart}:{p}{(slash < 0 ? "" : addr[slash..])}";
        }
        return NormalizeMatchUrl(addr);
    }

    /// <summary>[2026-11-27 plan §9.8] Why saving a private key for this server needs the user's OK: it's plain HTTP to an
    /// internet address, so the key would travel unencrypted. Null for https://, loopback and LAN addresses.</summary>
    /// <summary>One plain line, no host or address in it (the page already names the server).</summary>
    public const string PlainHttpRiskText = "This server uses plain HTTP, so your private key would cross the internet unencrypted. Use its HTTPS address if it has one.";

    public static string? PlainHttpRisk(string? matchUrl) =>
        Uri.TryCreate(matchUrl?.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttp && Core.Matchmaking.PublicAddress.IsPublicHost(u.Host)
            ? PlainHttpRiskText
            : null;

    /// <summary>[2026-11-27 plan §9.8] The usual HTTPS address for a public matchmaker still on plain HTTP port
    /// <see cref="DefaultMatchmakerPort"/>: same host and path, port <see cref="DefaultMatchmakerHttpsPort"/>.
    /// Null when the URL is already https, not public, or not on that plain-HTTP port (we do not guess other ports).
    /// Does not contact the server.</summary>
    public static string? HttpsUpgradeUrl(string? matchUrl)
    {
        var url = NormalizeMatchUrl(matchUrl ?? "");
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttp) return null;
        if (!Core.Matchmaking.PublicAddress.IsPublicHost(u.Host)) return null;
        if (u.Port != DefaultMatchmakerPort) return null;
        var b = new UriBuilder(u) { Scheme = Uri.UriSchemeHttps, Port = DefaultMatchmakerHttpsPort, Query = "", Fragment = "" };
        if (u.AbsolutePath is "" or "/") b.Path = "/match";
        return b.Uri.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>[2026-11-27 plan §9.8] For a master list address: switch public http:// to https:// (port 80 becomes the
    /// default HTTPS port). Null when already https or not a public HTTP URL. Does not contact the server.</summary>
    public static string? MasterHttpsUpgradeUrl(string? masterUrl)
    {
        var s = (masterUrl ?? "").Trim();
        if (s.Length == 0) return null;
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttp || !string.IsNullOrEmpty(u.UserInfo)) return null;
        if (!Core.Matchmaking.PublicAddress.IsPublicHost(u.Host)) return null;
        var b = new UriBuilder(u) { Scheme = Uri.UriSchemeHttps, Query = "", Fragment = "" };
        if (u.IsDefaultPort || u.Port == 80) b.Port = -1;
        return b.Uri.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>Probe a saved address (master list or matchmaker) with the hook or the built-in HTTPS-first probe.</summary>
    public Task<bool> ProbeHttpsFirstAsync(string url, bool master, CancellationToken ct = default, TimeSpan? timeout = null) =>
        HttpsFirstProbe is { } f ? f(url, master, ct)
        : master ? HttpsFirst.ProbeMasterAsync(url, handler: null, ct)
        : HttpsFirst.ProbeMatchAsync(url, handler: null, ct, timeout);

    /// <summary>Probe a saved address and say why it did not answer (TLS or certificate failure, or a passing problem).</summary>
    private async Task<HttpsProbeOutcome> ProbeOutcomeAsync(string url, bool master, CancellationToken ct, TimeSpan? timeout = null)
    {
        if (HttpsFirstOutcomeProbe is { } d) return await d(url, master, ct).ConfigureAwait(false);
        if (HttpsFirstProbe is { } f) return await f(url, master, ct).ConfigureAwait(false) ? HttpsProbeOutcome.Ok : HttpsProbeOutcome.Transient;
        return master
            ? await HttpsFirst.ProbeMasterOutcomeAsync(url, handler: null, ct).ConfigureAwait(false)
            : await HttpsFirst.ProbeMatchOutcomeAsync(url, handler: null, ct, timeout).ConfigureAwait(false);
    }

    /// <summary>
    /// Probe used while reconciling Auto servers. A saved HTTPS address gets a second, longer try so one slow
    /// 3-second miss is not enough to count. The check is a TLS failure only if both tries were.
    /// </summary>
    private async Task<HttpsProbeOutcome> ProbeAutoHttpsOutcomeAsync(string url, CancellationToken ct)
    {
        var first = await ProbeOutcomeAsync(url, false, ct).ConfigureAwait(false);
        if (first == HttpsProbeOutcome.Ok) return first;
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return first;
        HttpsProbeOutcome second;
        if (HttpsFirstOutcomeProbe is not null || HttpsFirstProbe is not null) second = await ProbeOutcomeAsync(url, false, ct).ConfigureAwait(false);
        else second = await HttpsFirst.ProbeMatchOutcomeAsync(url, handler: null, ct, timeout: HttpsFirst.RetryTimeout).ConfigureAwait(false);
        return HttpsFailure.Combine(first, second);
    }

    /// <summary>
    /// Re-check saved Auto-mode servers: prefer HTTPS when it answers with a valid certificate. Once a row is
    /// already on HTTPS, Auto never drops to HTTP by itself; the player is asked first if HTTP still answers.
    /// Manual HTTPS/HTTP overrides are left alone. <paramref name="onlyId"/> limits the check to one row
    /// (the failing active server, or a mode change to Auto).
    /// </summary>
    public async Task<string?> RefreshAutoHttpsAsync(CancellationToken ct = default, string? onlyId = null, bool onlyPlainHttp = false)
    {
        if (!PreferHttpsOnAdd) return null;
        string? note = null;
        var switched = 0;
        // the same server saved twice (plain HTTP and HTTPS) would block the upgrade: merge it into one row first
        if (onlyId is null) { try { DedupSavedServers(); } catch (Exception ex) when (ex is ApiException or IOException) { Log.Warn("client", "Couldn't merge duplicate servers: " + ex.Message); } }
        var rows = (onlyId is { Length: > 0 } ? new[] { Servers.Get(onlyId) } : Servers.List().ToArray())
            .Where(e => HttpsFirst.NormalizeMode(e.HttpsMode) == HttpsFirst.ModeAuto)
            .Where(e => !onlyPlainHttp || HttpsFirst.MatchCandidate(ClientRuntime.NormalizeMatchUrl(e.MatchUrl)) is not null)
            .ToArray();
        // probe every server at once (3 s each at most, 3+5 s for a saved HTTPS row), then apply the answers one by one
        var httpsOutcomes = new HttpsProbeOutcome?[rows.Length];
        var answers = await Task.WhenAll(rows.Select((e, i) => HttpsFirst.ReconcileMatchAsync(e.MatchUrl, e.HttpsMode, async (u, c) =>
        {
            var o = await ProbeAutoHttpsOutcomeAsync(u, c).ConfigureAwait(false);
            if (HttpsFirst.IsHttps(u)) httpsOutcomes[i] = httpsOutcomes[i] is { } had ? HttpsFailure.Combine(had, o) : o;
            return o == HttpsProbeOutcome.Ok;
        }, ct))).ConfigureAwait(false);
        var activeId = Servers.FindByUrl(SelectedMatchUrl())?.Id;
        string? askId = null;
        var reconnecting = false;
        for (var i = 0; i < rows.Length; i++)
        {
            var e = rows[i];
            var (url, n) = answers[i];
            if (n != HttpsFirst.NeedsFallbackAsk && HttpsFirst.SameUrl(url, e.MatchUrl)
                && e.MatchUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                ClearHttpsFallback(e.Id);
                NoteHttpsAnswered(e.Id);
            }
            // an upgrade from plain HTTP to HTTPS also means HTTPS answered for this server
            else if (httpsOutcomes[i] == HttpsProbeOutcome.Ok)
                NoteHttpsAnswered(e.Id);
            if (n == HttpsFirst.NeedsFallbackAsk)
            {
                var offer = await NoteHttpsFailedAsync(e, httpsOutcomes[i] ?? HttpsProbeOutcome.Transient, ct).ConfigureAwait(false);
                if (offer && (askId is null || e.Id == activeId)) askId = e.Id;
                if (!offer) reconnecting = true;
                continue;
            }
            if (string.IsNullOrEmpty(url) || HttpsFirst.SameUrl(url, e.MatchUrl)) continue;
            if (Servers.FindByUrl(url) is { } other && other.Id != e.Id) continue;
            ApplySavedMatchUrl(e.Id, url, httpsMode: null);
            switched++;
            if (n is not null) note = n;
        }
        if (askId is not null) SetHttpsFallbackAsk(Servers.Get(askId));
        else if (HttpsFallbackAsk is { } have && rows.Any(e => e.Id == have.Id))
            ClearHttpsFallbackAskOnly();
        // the periodic check of plain-HTTP rows only never says anything about the saved HTTPS servers
        if (!onlyPlainHttp || reconnecting) SetHttpsReconnecting(reconnecting && askId is null);
        if (switched > 1) note = HttpsFirst.SomeSwitchedHttps;
        if (note is not null) HttpsNote = note;
        return note;
    }

    /// <summary>
    /// A saved Auto HTTPS server did not answer on HTTPS. The "Connect without encryption?" prompt is offered only
    /// after real TLS or certificate failures: <see cref="TlsFailuresBeforeAsk"/> checks in a row, or
    /// <see cref="TlsFailuresBeforeAskAfterRecentHttps"/> when HTTPS answered for this server in the last
    /// <see cref="RecentHttpsWindow"/>. A passing problem (refused, reset, timeout, DNS, 502/503/504) never offers it.
    /// </summary>
    private async Task<bool> NoteHttpsFailedAsync(ServerBook.Entry e, HttpsProbeOutcome outcome, CancellationToken ct)
    {
        var h = _httpsHealth.TryGetValue(e.Id, out var have) ? have : new HttpsHealth();
        _httpsHealth[e.Id] = h;
        if (outcome != HttpsProbeOutcome.TlsFailure)
        {
            h.TlsFailures = 0;
            return false;
        }
        h.TlsFailures++;
        var recent = h.LastOk is { } ok && HttpsClock() - ok <= RecentHttpsWindow;
        var need = recent ? TlsFailuresBeforeAskAfterRecentHttps : TlsFailuresBeforeAsk;
        if (h.TlsFailures < need) return false;
        if (_httpsFallbackLater.TryGetValue(e.Id, out var until) && until > HttpsClock()) return false;
        var http = HttpsFirst.HttpCandidate(e.MatchUrl);
        if (http is null) return false;
        // offering plain HTTP only makes sense if it answers at all; a TLS failure cannot happen on http://
        return await ProbeOutcomeAsync(http, false, ct).ConfigureAwait(false) == HttpsProbeOutcome.Ok;
    }

    private void NoteHttpsAnswered(string id)
    {
        var h = _httpsHealth.TryGetValue(id, out var have) ? have : new HttpsHealth();
        _httpsHealth[id] = h;
        h.LastOk = HttpsClock();
        h.TlsFailures = 0;
    }

    private void SetHttpsReconnecting(bool on)
    {
        var next = on ? ReconnectingText : null;
        if (HttpsReconnecting == next) return;
        HttpsReconnecting = next;
        NotifyChanged();
    }

    private sealed class HttpsHealth
    {
        public DateTimeOffset? LastOk;
        public int TlsFailures;
    }

    private void SetHttpsFallbackAsk(ServerBook.Entry e)
    {
        var next = new HttpsFallbackPrompt(e.Id, HttpsFirst.LooksLikeAddress(e.Label) ? null : ClientRuntime.GivenLabel(e.Label), HttpsFirst.FallbackAskText(e.Label));
        if (HttpsFallbackAsk is { } have && have.Id == next.Id && have.Message == next.Message && have.Label == next.Label) return;
        HttpsFallbackAsk = next;
        Log.Warn("settings", "HTTPS didn't answer; waiting for you to choose whether to use HTTP.");
        NotifyChanged();
    }

    private void ClearHttpsFallback(string id)
    {
        _httpsFallbackLater.Remove(id);
        if (HttpsFallbackAsk?.Id != id) return;
        HttpsFallbackAsk = null;
        NotifyChanged();
    }

    private void ClearHttpsFallbackAskOnly()
    {
        if (HttpsFallbackAsk is null) return;
        HttpsFallbackAsk = null;
        NotifyChanged();
    }

    /// <summary>
    /// The player's answer to the fallback prompt. <paramref name="anyway"/> true ("Connect anyway") switches that
    /// Auto server to HTTP until HTTPS answers again. False ("Not now") keeps HTTPS and retries, and hides the
    /// prompt for a short time.
    /// </summary>
    public void AnswerHttpsFallback(string id, bool anyway)
    {
        var e = Servers.Get(id);
        if (!anyway)
        {
            _httpsFallbackLater[id] = HttpsClock() + HttpsFallbackAskCooldown;
            if (HttpsFallbackAsk?.Id == id) { HttpsFallbackAsk = null; NotifyChanged(); }
            Log.Info("settings", "Kept the HTTPS address. The Client will try it again.");
            return;
        }
        if (HttpsFirst.NormalizeMode(e.HttpsMode) != HttpsFirst.ModeAuto)
            throw new ApiException(400, "https_mode", "Only an automatic server can switch to HTTP from this prompt.");
        var http = HttpsFirst.HttpCandidate(e.MatchUrl);
        if (http is null)
        {
            if (HttpsFallbackAsk?.Id == id) { HttpsFallbackAsk = null; NotifyChanged(); }
            return;
        }
        if (Servers.FindByUrl(http) is { } other && other.Id != e.Id)
            throw new ApiException(409, "duplicate", "Another server in the list already uses that address.");
        if (HttpsFallbackAsk?.Id == id) HttpsFallbackAsk = null;
        _httpsFallbackLater.Remove(id);
        if (!HttpsFirst.SameUrl(http, e.MatchUrl))
            ApplySavedMatchUrl(id, http, httpsMode: null);
        HttpsNote = HttpsFirst.UsingHttpUntilHttps;
        NotifyChanged();
    }

    /// <summary>
    /// A row just added or saved (Setup, the add dialog): if the same server was already saved on its other scheme, the
    /// row keeps its key and moves to the preferred address instead of a second row being made. HTTPS wins unless the
    /// row is set to plain HTTP. Call after <see cref="ServerBook.Add"/>.
    /// </summary>
    internal ServerBook.Entry AdoptPreferredUrl(ServerBook.Entry e, string incoming)
    {
        if (string.IsNullOrWhiteSpace(incoming) || HttpsFirst.SameUrl(incoming, e.MatchUrl)) return e;
        var inHttps = incoming.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var haveHttps = e.MatchUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var plain = HttpsFirst.NormalizeMode(e.HttpsMode) == HttpsFirst.ModeHttp;
        if (plain ? (!inHttps && haveHttps) : (inHttps && !haveHttps))
            ApplySavedMatchUrl(e.Id, incoming, null);
        return Servers.Get(e.Id);
    }

    /// <summary>Set Auto, Always HTTPS, or Always HTTP on a saved server and apply the matching address when needed.</summary>
    public async Task SetHttpsModeAsync(string id, string? rawMode, CancellationToken ct = default)
    {
        if (!HttpsFirst.TryParseMode(rawMode, out var mode)) throw new ApiException(400, "https_mode", HttpsFirst.BadMode);
        var e = Servers.Get(id);
        if (mode == HttpsFirst.ModeAuto)
        {
            Servers.Update(id, null, null, httpsMode: mode);
            var note = await RefreshAutoHttpsAsync(ct, id).ConfigureAwait(false);
            if (note is not null) HttpsNote = note;
            return;
        }
        var (url, _) = await HttpsFirst.ReconcileMatchAsync(e.MatchUrl, mode, (u, c) => ProbeHttpsFirstAsync(u, false, c), ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(url)) url = e.MatchUrl;
        if (!HttpsFirst.SameUrl(url, e.MatchUrl) && Servers.FindByUrl(url) is { } other && other.Id != id)
            throw new ApiException(409, "duplicate", "Another server in the list already uses that address.");
        ApplySavedMatchUrl(id, HttpsFirst.SameUrl(url, e.MatchUrl) ? null : url, mode);
        HttpsNote = null;
    }

    /// <summary>Write a new match URL and/or HTTPS mode, and update the live config when this is the active server.</summary>
    private void ApplySavedMatchUrl(string id, string? matchUrl, string? httpsMode)
    {
        var e = Servers.Get(id);
        var active = ServerBook.Key(e.MatchUrl) == ServerBook.Key(SelectedMatchUrl());
        var next = matchUrl ?? e.MatchUrl;
        Servers.Update(id, null, null, matchUrl, httpsMode);
        if (active && matchUrl is not null && !HttpsFirst.SameUrl(next, e.MatchUrl))
        {
            WriteMatchConfig(next, e.Label);
            Settings.Save(Config.DataDir);
            try { RequestLiveSwitch(); }
            catch (ApiException ex) when (ex.Code == "hook_required")
            { Log.Warn("settings", "HTTPS address saved. The live switch needs the official hook: " + ex.Message); }
        }
        if (matchUrl is not null && !HttpsFirst.SameUrl(next, e.MatchUrl))
        {
            var toHttps = next.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            Log.Info("settings", active
                ? (toHttps
                    ? "Matchmaking server switched to the HTTPS address (used after the current game or match ends, or immediately if none is running)."
                    : "Matchmaking server fell back to HTTP because HTTPS didn't answer (used after the current game or match ends, or immediately if none is running).")
                : (toHttps
                    ? "A saved matchmaking server was switched to its HTTPS address."
                    : "A saved matchmaking server fell back to HTTP because HTTPS didn't answer."));
        }
    }

    /// <summary>Once at startup, and again when the active Auto server becomes unreachable (throttled).</summary>
    private async Task TickAutoHttpsAsync(CancellationToken ct)
    {
        if (!PreferHttpsOnAdd) return;
        if (_httpsStartupChecks == 0)
        {
            _httpsStartupChecks = 1;
            var before = SelectedMatchUrl();
            await RefreshAutoHttpsAsync(ct).ConfigureAwait(false);
            if (!HttpsFirst.SameUrl(before, SelectedMatchUrl()))
                await Matchmaker.CheckAsync(Config.Config.Matchmaking.MatchUrl, ct).ConfigureAwait(false);
            return;
        }
        // A server that offered no HTTPS when it was added may start offering it later: look again every few minutes.
        if (DateTimeOffset.UtcNow >= _nextHttpsRecheck)
        {
            _nextHttpsRecheck = DateTimeOffset.UtcNow.AddMinutes(5);
            var was = SelectedMatchUrl();
            await RefreshAutoHttpsAsync(ct, onlyPlainHttp: true).ConfigureAwait(false);
            if (!HttpsFirst.SameUrl(was, SelectedMatchUrl()))
                await Matchmaker.CheckAsync(Config.Config.Matchmaking.MatchUrl, ct).ConfigureAwait(false);
        }
        if (Matchmaker.Last.State != MatchState.Unreachable) { _httpsFailBackoff = TimeSpan.Zero; return; }
        if (DateTimeOffset.UtcNow < _nextHttpsFailCheck) return;
        var active = Servers.FindByUrl(SelectedMatchUrl());
        if (active is null || HttpsFirst.NormalizeMode(active.HttpsMode) != HttpsFirst.ModeAuto) return;
        // retry with backoff while it keeps not answering: 10 s, 20 s, 40 s, then every 60 s
        _httpsFailBackoff = _httpsFailBackoff == TimeSpan.Zero ? TimeSpan.FromSeconds(10) : TimeSpan.FromTicks(Math.Min(_httpsFailBackoff.Ticks * 2, TimeSpan.FromSeconds(60).Ticks));
        _nextHttpsFailCheck = DateTimeOffset.UtcNow + _httpsFailBackoff;
        var url = SelectedMatchUrl();
        await RefreshAutoHttpsAsync(ct, active.Id).ConfigureAwait(false);
        if (!HttpsFirst.SameUrl(url, SelectedMatchUrl()))
            await Matchmaker.CheckAsync(Config.Config.Matchmaking.MatchUrl, ct).ConfigureAwait(false);
    }

    /// <summary>The match URL to save when the user adds one: HTTPS if it answers, otherwise the original http, never a downgrade of typed https://.</summary>
    public async Task<string> PreferMatchUrlOnAddAsync(string? raw, CancellationToken ct = default)
    {
        if (!PreferHttpsOnAdd)
            return NormalizeMatchUrl(raw ?? "") ?? throw new ApiException(400, "match_url", HttpsFirst.BadMatch);
        return await HttpsFirst.PreferMatchAsync(raw, (u, c) => ProbeHttpsFirstAsync(u, false, c), ct).ConfigureAwait(false);
    }

    /// <summary>The master list URL to save when the user adds one: HTTPS if it answers, otherwise http, never a downgrade of typed https://.</summary>
    public async Task<string> PreferMasterUrlOnAddAsync(string? raw, CancellationToken ct = default)
    {
        if (!PreferHttpsOnAdd)
            return ClientMasterList.Normalize(raw) ?? throw new ApiException(400, "master_url", HttpsFirst.BadMaster);
        return await HttpsFirst.PreferMasterAsync(raw, (u, c) => ProbeHttpsFirstAsync(u, true, c), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> PreferMasterUrlsOnAddAsync(IEnumerable<string?> raw, CancellationToken ct = default)
    {
        var list = new List<string>();
        foreach (var r in raw)
        {
            if (string.IsNullOrWhiteSpace(r)) continue;
            list.Add(await PreferMasterUrlOnAddAsync(r, ct).ConfigureAwait(false));
        }
        return list;
    }

    /// <summary>[2026-11-27 plan §9.8] Use an advertised public https:// match URL when a matchmaker or master list
    /// offers one; otherwise keep <paramref name="matchUrl"/>.</summary>
    public static string? PreferAdvertisedHttps(string? matchUrl, string? advertisedHttpsUrl)
    {
        var advertised = NormalizeMatchUrl(advertisedHttpsUrl ?? "");
        if (advertised is { Length: > 0 } && advertised.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(advertised, UriKind.Absolute, out var u) && Core.Matchmaking.PublicAddress.IsPublicHost(u.Host))
            return advertised;
        return string.IsNullOrWhiteSpace(matchUrl) ? matchUrl : NormalizeMatchUrl(matchUrl);
    }

    /// <summary>[2026-11-19] A label the operator actually typed. Empty, or the config default "local", means none, so
    /// the server book names the server after its host name.</summary>
    public static string? GivenLabel(string? label) =>
        string.IsNullOrWhiteSpace(label) || string.Equals(label.Trim(), "local", StringComparison.OrdinalIgnoreCase) ? null : label.Trim();
}

public sealed class SettingsEdit
{
    public string? Name { get; set; }
    public string? MatchUrl { get; set; }
    public string? MatchLabel { get; set; }
    /// <summary>True: the user ticked "Use the plain HTTP address anyway", so the address is kept on HTTP. False: back to Auto. Null: leave as is.</summary>
    public bool? PlainHttp { get; set; }
    public string? TagSecret { get; set; }
    public string? RelayToken { get; set; }
    /// <summary>Write-only private LM join code. Empty leaves the saved code; use ClearLmCode to remove it.</summary>
    public string? LmCode { get; set; }
    public bool? ClearLmCode { get; set; }
    public LmSettings? Lm { get; set; }
    public string? OperatorPassword { get; set; }
    public string? CurrentPassword { get; set; }
    public bool? CompleteSetup { get; set; }
    public bool? DiscordPresence { get; set; }
    public string? DiscordAppId { get; set; }
    public UpdateEdit? Update { get; set; }
    public bool? Notifications { get; set; }
    public bool? OpenWebOnStart { get; set; }
    /// <summary>[2026-12-01 EXV-114] "window" or "browser".</summary>
    public string? WebUiMode { get; set; }
    public bool? StartLmOnStart { get; set; }
    /// <summary>[2026-12-13 Home facelift] The Home page layout from Customize. Null: leave as is.</summary>
    public HomeLayout? HomeLayout { get; set; }
    /// <summary>True when the edit carries only <see cref="HomeLayout"/> (saved quietly: no log line).</summary>
    public bool OnlyHomeLayout() => HomeLayout is not null && typeof(SettingsEdit).GetProperties().All(p => p.Name == nameof(HomeLayout) || p.GetIndexParameters().Length > 0 || p.GetValue(this) is null);
    /// <summary>[2026-12-01] Closing the Client's window keeps it in the tray (true) or quits (false).</summary>
    public bool? CloseToTray { get; set; }
    public HookPatchChoice? HookPatches { get; set; }
    public bool? BackupOtherHooks { get; set; }
    public bool? NetcodeUnlocked { get; set; }
    public bool? BackupConfigs { get; set; }
    public int? BackupKeep { get; set; }
    public bool? CustomRooms { get; set; }
    public bool? Friends { get; set; }
    public bool? Teams { get; set; }
    public bool? ReplayDownloadsForOwners { get; set; }
    public bool? LanWebAccess { get; set; }
    public bool? RouterPortMap { get; set; }
    public bool? CabUploads { get; set; }
    public bool? ContinueHookDiagnostics { get; set; }
    public bool? ClassProgression { get; set; }
    /// <summary>Settings page: the operator confirmed the LM settings preview. A confirmed LM change is refused only while a cab is running; otherwise a running LM is stopped first.</summary>
    public bool? ConfirmLm { get; set; }
}

public sealed class UpdateEdit
{
    public Exvs2.CardServer.Local.Update.UpdateChannel? Channel { get; set; }
    public Exvs2.CardServer.Local.Update.UpdateMode? Mode { get; set; }
    public string? FeedUrl { get; set; }
    public bool? CheckOnStart { get; set; }
    public int? CheckHours { get; set; }
    public bool? Notify { get; set; }
}

/// <summary>What the old card server picker should choose.</summary>
public enum OldServerPick { Database, Folder }

/// <summary>A native folder or file picker request from a web UI Browse… button.</summary>
public sealed class PathPick
{
    public bool Folder { get; init; }
    public string Title { get; init; } = "Choose a path";
    public IReadOnlyList<PathPickFilter>? Filters { get; init; }

    /// <summary>Map a data-browse kind (dir, json, patch, db, any) to a picker request.</summary>
    public static PathPick ForKind(string? kind) => (kind ?? "dir").Trim().ToLowerInvariant() switch
    {
        "json" => new PathPick { Title = "Choose server.json", Filters = new[] { new PathPickFilter("server.json", new[] { "server.json", "*.json" }) } },
        "patch" => new PathPick { Title = "Choose a patch file" },
        "db" => new PathPick { Title = "Choose the old card server's database (ServerInfinite.db)", Filters = new[] { new PathPickFilter("Card server database", new[] { "*.db" }) } },
        "any" or "exe" => new PathPick { Title = "Choose a file", Filters = new[] { new PathPickFilter("Program", new[] { "*.exe" }) } },
        "zip" => new PathPick { Title = "Choose a server or pictures .zip", Filters = new[] { new PathPickFilter("Zip file", new[] { "*.zip" }) } },
        "bngrw" or "dll" => new PathPick { Title = "Choose a supported bngrw.dll", Filters = new[] { new PathPickFilter("Card reader (bngrw.dll)", new[] { "bngrw.dll", "*.dll" }) } },
        "dir" or "folder" => new PathPick { Folder = true, Title = "Choose a folder" },
        _ => new PathPick { Title = "Choose a file" },
    };
}

/// <summary>A named filter in a native file dialog (e.g. *.json).</summary>
public sealed class PathPickFilter
{
    public PathPickFilter(string name, string[] patterns) { Name = name; Patterns = patterns; }
    public string Name { get; }
    public string[] Patterns { get; }
}

