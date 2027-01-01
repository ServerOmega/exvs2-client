using System.Net;
using System.Net.NetworkInformation;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;

namespace Exvs2.CardServer.Web;

public sealed record AutoNetworkResult(string State, string? Message)
{
    /// <summary>Everything is already right for this network (or the setup isn't one that follows the network).</summary>
    public const string Unchanged = "unchanged";
    /// <summary>Addresses, files, firewall or LM were changed to match the network.</summary>
    public const string Updated = "updated";
    /// <summary>Waiting for the player to close cabs; nothing was changed.</summary>
    public const string Waiting = "waiting";
    /// <summary>Needs the player's OK (administrator / password prompt, or Quick start on Windows).</summary>
    public const string NeedsFix = "needs_fix";
    public const string Error = "error";
    public const string Skipped = "skipped";
    public bool Ok => State is Unchanged or Updated or Skipped;
}

/// <summary>How <see cref="ClientLmQuickStart.ApplyAsync"/> follows the network: the main adapter's snapshot, whether a prompt is allowed, and
/// whether the LM address stays "auto" (so a stale saved address can't be reused on the next network).</summary>
public sealed record AutoNetworkOptions(NetSnapshot Snap, bool AllowPrompt, bool KeepAuto);

/// <summary>
/// [2026-12-02 auto network] Keeps the cab, the LM and the firewall matched to whatever network this PC is on (home Wi-Fi,
/// a phone hotspot, a venue), so the player never types an address. A watcher notices a network change; the same
/// <see cref="RunAsync"/> runs from Play (no prompts) and from the Fix button (prompts allowed). The decisions are pure, in
/// <see cref="AutoNetwork"/>; this class only gathers facts and applies the plan.
/// </summary>
public sealed class ClientAutoNetwork : IDisposable
{
    readonly ClientRuntime _rt;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly object _mu = new();
    Timer? _poll;
    CancellationTokenSource? _cts;
    string? _lastTried;
    bool _retryWaiting;
    string? _foreignLmLogged;
    bool _disposed;

    public ClientAutoNetwork(ClientRuntime rt) { _rt = rt; }

    // ---- seams (tests replace these; production uses the real PC) ----
    public Func<IReadOnlyList<LmLanCandidate>> Adapters { get; set; } = SafeAdapters;
    public Func<IReadOnlyDictionary<string, IPAddress>> Gateways { get; set; } = DefaultGateways;
    ProcRunner? _run; Func<string, IPAddress, bool>? _has;
    /// <summary>Process runner (nmcli, netsh, pkexec). Defaults to <see cref="ClientLanHint.Run"/> at the moment of use.</summary>
    public ProcRunner Run { get => _run ?? ClientLanHint.Run; set => _run = value; }
    public Func<string, IPAddress, bool> HasAddress { get => _has ?? ClientLanHint.HasAddress; set => _has = value; }
    public Func<string?, LinuxFirewallHint> LinuxFirewallProbe { get; set; } = cidr => LinuxFirewall.Inspect(LinuxFirewall.ReadHost(), cidr);
    public Func<WindowsFirewallHint> WindowsFirewallProbe { get; set; } = () => WindowsFirewall.Inspect(null);
    public bool Windows { get; set; } = OperatingSystem.IsWindows();
    public bool Linux { get; set; } = OperatingSystem.IsLinux();
    public TimeSpan Debounce { get; set; } = TimeSpan.FromSeconds(3);
    public TimeSpan PollEvery { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The newest plain line about the network setup (for the health list). Null when all is well.</summary>
    public string? Line { get; private set; }

    /// <summary>How many cabs are running now. A seam so a test can pretend the game is open.</summary>
    internal Func<int>? CabsRunningOverride;
    internal int CabsRunningNow() => CabsRunning();
    int CabsRunning() => CabsRunningOverride is { } f ? f() : _rt.Parity.Cabs.RunningCount();

    /// <summary>Addresses the Client itself added to a network connection (a second LAN address for the LM). They never win the pick of this PC's address.</summary>
    IReadOnlySet<string> ClientAddedIps() => AutoNetwork.LoadState(_rt.Config.DataDir).Added.Select(a => a.Ip).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// [2026-12-03] The adapter list the Quick start planner should see for a one-click setup: this PC's current address first (the
    /// router's own subnet, never an address the Client added), stale addresses from another network left out. The same pick the
    /// watcher makes, so the cab, the LM and a later network change always agree. Raw list when no network is up.
    /// </summary>
    public IReadOnlyList<LmLanCandidate> PlanningAdapters()
    {
        var adapters = Adapters();
        var snap = AutoNetwork.Take(adapters, Gateways(), _ => null, ClientAddedIps());
        return snap is null ? adapters : AutoNetwork.Clean(adapters, snap);
    }

    internal static IReadOnlyList<LmLanCandidate> SafeAdapters()
    {
        try
        {
            return AutoNetwork.RoutedAdapters(LmLanPick.EnumerateCached(), GameLink.LocalAddressFor(GameLink.DefaultRouteProbe), DefaultGateways());
        }
        catch { return Array.Empty<LmLanCandidate>(); }
    }

    /// <summary>True when auto setup owns the cab and stand-in LM addresses (local LM, not one LM per cab).</summary>
    internal bool FollowsNetwork()
    {
        var lm = _rt.Settings.Lm;
        return lm.Mode == LmMode.Local && !lm.OneLmPerCab;
    }

    /// <summary>
    /// Adapters the stand-in LM may bind. Auto setup's routed list is used only in the modes auto setup manages.
    /// Relay, one LM per cab, and a manual LM address keep every adapter on this PC.
    /// </summary>
    internal IReadOnlyList<LmLanCandidate> LmAdapters()
    {
        var all = Adapters();
        if (!FollowsNetwork()) return all;
        var saved = _rt.Settings.Lm.LanIp;
        if (!LmLanPick.IsAuto(saved) && LmLanPick.ParseV4(saved) is { } ip
            && all.Any(c => LmLanPick.Usable(c) && c.Address.Equals(ip)))
            return all;
        var planned = PlanningAdapters();
        return planned.Count > 0 ? planned : all;
    }

    static readonly object GwMu = new();
    static long _gwAt;
    static IReadOnlyDictionary<string, IPAddress>? _gw;

    /// <summary>Drops the remembered adapter list and routers (a network change).</summary>
    public static void InvalidateNetCache() { LmLanPick.InvalidateCache(); lock (GwMu) _gw = null; }

    static IReadOnlyDictionary<string, IPAddress> DefaultGateways()
    {
        lock (GwMu)
        {
            if (_gw is not null && System.Diagnostics.Stopwatch.GetElapsedTime(_gwAt) < LmLanPick.CacheFor) return _gw;
        }
        var d = new Dictionary<string, IPAddress>(StringComparer.Ordinal);
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var g in ni.GetIPProperties().GatewayAddresses)
                    if (g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) { d[ni.Name] = g.Address; break; }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { }
        lock (GwMu) { _gw = d; _gwAt = System.Diagnostics.Stopwatch.GetTimestamp(); }
        return d;
    }

    // ---- watcher ----

    public void Start()
    {
        lock (_mu)
        {
            if (_poll is not null || _disposed) return;
            _cts = new CancellationTokenSource();
            try { NetworkChange.NetworkAddressChanged += OnChanged; NetworkChange.NetworkAvailabilityChanged += OnAvail; } catch (Exception ex) when (ex is PlatformNotSupportedException or NetworkInformationException) { }
            // Also poll: some systems miss the event when a hotspot reuses the adapter name.
            _poll = new Timer(_ => Kick(), null, PollEvery, PollEvery);
        }
        Kick();
    }

    // [2026-12-20 standing player list tags] a Network diagnostics result from before the change may be stale
    void OnChanged(object? s, EventArgs e)
    {
        Local.Parity.StandingNetTags.NoteNetworkChanged();
        InvalidateNetCache();
        if (Adapters().Count == 0) _rt.PortMap.NoteNetworkChanged();
        else _rt.PortMap.Poke();
        Kick();
    }
    void OnAvail(object? s, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable) _rt.PortMap.NoteNetworkChanged();
        OnChanged(s, e);
    }

    int _busy;
    volatile bool _again;

    internal void Kick()
    {
        CancellationToken ct;
        lock (_mu) { if (_disposed || _cts is null) return; ct = _cts.Token; }
        // [2026-12-05 settings freeze] One check at a time. A slow check (a command that hangs) used to be joined by a new one
        // every 30 s, each waiting in the same queue, and Play waited behind all of them. A change that arrives meanwhile is
        // remembered and checked right after.
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) { _again = true; return; }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Debounce, ct);
                var snap = await TakeAsync(ct);
                var key = WatchKey(snap);
                var cabs = 0; try { cabs = CabsRunning(); } catch { }
                var retryKey = key + "|cabs:" + cabs;
                // Waiting (cabs open) tries again at the next poll. NeedsFix and Error wait until the route or the
                // running-game state changes, so a stuck prompt is not retried every 30 s.
                lock (_mu) { if (_lastTried == retryKey && !_retryWaiting) return; }
                var r = await RunAsync(user: false, ct);
                lock (_mu)
                {
                    _lastTried = retryKey;
                    _retryWaiting = r.State == AutoNetworkResult.Waiting;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _rt.Log.Warn("network", "Network check failed: " + ex.Message); }
            finally
            {
                Volatile.Write(ref _busy, 0);
                if (_again) { _again = false; Kick(); }
            }
        }, ct);
    }

    public void Dispose()
    {
        lock (_mu)
        {
            if (_disposed) return;
            _disposed = true;
            try { NetworkChange.NetworkAddressChanged -= OnChanged; NetworkChange.NetworkAvailabilityChanged -= OnAvail; } catch { }
            _poll?.Dispose(); _poll = null;
            try { _cts?.Cancel(); } catch { }
        }
    }

    // ---- facts ----

    /// <summary>
    /// The main network right now. [2026-12-05 settings freeze] Windows runs no command here any more: the Wi-Fi name came from
    /// <c>netsh wlan show interfaces</c> every 30 s (and up to three times per check), which hangs on some PCs (error 0x800700e8,
    /// or minutes of waiting) and, when the default terminal is Windows Terminal, opens a tab. The name only told two networks
    /// with the same adapter, subnet and router apart, and those need the same cab and LM addresses anyway.
    /// </summary>
    /// <summary>
    /// [2026-12-08] What the watcher compares between checks: the network (adapter, subnet, router) plus every address this PC has
    /// now. Multi-cab IPs adding or removing addresses on the same subnet, or this PC's own address changing inside its subnet,
    /// used to leave the network key unchanged, so the check was skipped and the stand-in LM stayed on an address that was gone.
    /// </summary>
    internal string WatchKey(NetSnapshot? snap)
    {
        string addresses;
        try { addresses = string.Join(",", Adapters().Where(LmLanPick.Usable).Select(a => a.Address.ToString()).Distinct().OrderBy(a => a, StringComparer.Ordinal)); }
        catch (Exception) { addresses = ""; }
        var cabs = 0; try { cabs = CabsRunning(); } catch { }
        return (snap?.Key ?? "none") + "|" + snap?.Address + "|" + addresses + "|cabs:" + cabs;
    }

    public async Task<NetSnapshot?> TakeAsync(CancellationToken ct = default)
    {
        var adapters = Adapters();
        var gws = Gateways();
        string? nm = null;
        if (Linux)
        {
            try
            {
                var r = await Run("nmcli", new[] { "-t", "-f", "NAME,DEVICE", "connection", "show", "--active" }, TimeSpan.FromSeconds(8), ct);
                if (r.ExitCode == 0) nm = r.Stdout;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or TimeoutException) { }
        }
        return AutoNetwork.Take(adapters, gws, iface => nm is not null ? AutoNetwork.ParseNmcliProfile(nm, iface) : null, ClientAddedIps());
    }

    List<QuickFolderIn> ReadFolders()
    {
        var l = new List<QuickFolderIn>();
        foreach (var e in ClientLmQuickStart.PlayFolders(_rt))   // [2026-12-03] only folders ticked for Play
        {
            try { l.Add(GameFolderDetect.ReadFolder(e.Path, true, e.Name)); } catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { }
        }
        return l;
    }

    /// <summary>[2026-12-04] Shown when another LM or relay is up, so the cab and LM addresses are left alone.</summary>
    public const string ForeignLmLine = "Another LM or relay is running, so the cab and LM addresses were left as they are. Close it, then press Fix.";

    /// <summary>
    /// [2026-12-04] Seam: a plain line when another LM or relay is running (the built-in LM saw one and stayed off, or the
    /// game's own LM program is open). Null when none is. Auto setup never rewrites lmnfig.ini or the cab addresses then.
    /// </summary>
    public Func<string?> ForeignLmProbe { get; set; } = OfficialLmProcess;

    internal string? ForeignLm()
    {
        try { if (_rt.Lm.Status().State == LmState.Blocked) return ForeignLmLine; } catch (Exception) { }
        try { if (ForeignLmProbe() is { } line) return line; } catch (Exception) { }
        return null;
    }

    /// <summary>The game's own LM program (vsac29_Release_LM.exe) is running on this PC.</summary>
    internal static string? OfficialLmProcess()
    {
        try
        {
            return Exvs2.CardServer.Local.Update.ProcessGuard.Scan().Any(b => b.Kind == Exvs2.CardServer.Local.Update.BlockerKind.Lm) ? ForeignLmLine : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>The planner's answer for this network right now (no changes made).</summary>
    public async Task<AutoNetworkDecision> InspectAsync(CancellationToken ct = default)
    {
        if (!FollowsNetwork()) return AutoNetworkDecision.Nothing;
        return InspectWith(await TakeAsync(ct));
    }

    /// <summary>The planner's answer for a snapshot that was just taken (one check takes it once, not once per question).</summary>
    AutoNetworkDecision InspectWith(NetSnapshot? snap)
    {
        if (!FollowsNetwork()) return AutoNetworkDecision.Nothing;
        var adapters = Adapters();
        var state = AutoNetwork.LoadState(_rt.Config.DataDir);
        var cidr = snap?.Subnet;
        var lin = Linux && snap is not null ? LinuxFirewallProbe(cidr) : LinuxFirewallHint.None;
        var win = Windows ? WindowsFirewallProbe() : WindowsFirewallHint.None;
        var lmStatus = _rt.Lm.Status();
        var port = _rt.Server?.Context.GameListen?.IPEndPoint?.Port ?? 28080;
        var input = new AutoNetworkInput(snap, adapters, state, ReadFolders(), _rt.Settings.Lm.LanIp,
            lmStatus.State == LmState.Running ? lmStatus.LanIp : null, port, Windows, lin, win, false);
        var d = AutoNetwork.Decide(input);
        // [2026-12-05 settings freeze] Whether the adapter is on DHCP only matters when an address has to be added on Windows. It
        // used to be read (a PowerShell script of a dozen network cmdlets, up to 30 s) on every check.
        if (Windows && snap is not null && d.NeedsAddresses && AdapterIsDhcp(snap.Address)) d = AutoNetwork.Decide(input with { AdapterDhcp = true });
        return d;
    }

    /// <summary>Test seam: this PC's adapters as PowerShell reports them (Windows only). Production runs the script.</summary>
    Func<IReadOnlyList<NicInfo>>? _readNics;
    public Func<IReadOnlyList<NicInfo>> ReadNics { get => _readNics ?? (() => new MultiCabIps(_rt.Config.DataDir).ReadAdapters()); set => _readNics = value; }
    readonly object _dhcpMu = new();
    (string Ip, bool Dhcp, DateTime At)? _dhcp;

    /// <summary>Is the adapter that carries <paramref name="address"/> on DHCP? Remembered for a minute; false when it can't be read.</summary>
    public bool AdapterIsDhcp(string address)
    {
        lock (_dhcpMu)
        {
            if (_dhcp is { } c && c.Ip == address && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(1)) return c.Dhcp;
        }
        var dhcp = false;
        try
        {
            var nics = ReadNics();
            dhcp = nics.FirstOrDefault(n => n.Addresses.Any(a => a.Ip == address))?.Dhcp ?? false;
        }
        catch { }
        lock (_dhcpMu) _dhcp = (address, dhcp, DateTime.UtcNow);
        return dhcp;
    }

    /// <summary>
    /// The one line that blocks Play while this PC's firewall blocks the LM on this network (null when it doesn't).
    /// Only a firewall the Client positively found closed counts; "couldn't check" never blocks.
    /// </summary>
    public async Task<string?> FirewallLineAsync(CancellationToken ct = default)
    {
        if (!FollowsNetwork()) return null;
        var d = await InspectAsync(ct);
        return d.Applicable && d.FirewallBlocked ? AutoNetwork.FirewallLine(Windows) : null;
    }

    // ---- the run ----

    /// <summary>
    /// Matches the cab, LM and firewall to the current network. <paramref name="user"/> false (watcher, Play): nothing that
    /// needs a password or an administrator prompt is done; the answer says so. true (Fix button): one prompt is allowed.
    /// <paramref name="force"/> rewrites the folders and restarts the LM even when nothing looks changed (the Fix button).
    /// </summary>
    public async Task<AutoNetworkResult> RunAsync(bool user, CancellationToken ct = default, bool force = false, TimeSpan? maxWait = null)
    {
        // [2026-12-05 settings freeze] Play passes a limit: another check (the watcher's) is already doing this same job, so Play
        // goes on after a few seconds instead of standing in the queue behind it.
        if (maxWait is { } wait)
        {
            if (!await _gate.WaitAsync(wait, ct)) return new(AutoNetworkResult.Skipped, null);
        }
        else await _gate.WaitAsync(ct);
        try
        {
            var r = await RunCoreAsync(user, ct, force);
            var previous = Line;
            Line = r.Ok ? null : r.Message;
            if (r.State == AutoNetworkResult.Waiting && Line != previous) _rt.Log.Warn("network", Line!);
            if (r.State is AutoNetworkResult.Updated or AutoNetworkResult.NeedsFix or AutoNetworkResult.Error
                || Line != previous) _rt.NotifyChanged();
            return r;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _rt.Log.Warn("network", "Network setup failed: " + ex.Message);
            var r = new AutoNetworkResult(AutoNetworkResult.Error, "Couldn't update the cab and LM for this network: " + ex.Message);
            Line = r.Message;
            return r;
        }
        finally { _gate.Release(); }
    }

    async Task<AutoNetworkResult> RunCoreAsync(bool user, CancellationToken ct, bool force)
    {
        if (!FollowsNetwork()) return new(AutoNetworkResult.Skipped, null);
        var dir = _rt.Config.DataDir;
        var snapNow = await TakeAsync(ct);   // one snapshot for the whole check
        var d = InspectWith(snapNow);
        var state = AutoNetwork.LoadState(dir);

        if (!d.Applicable)
        {
            // Not a LAN setup: the network doesn't matter. Still take back what the Client added to networks that are gone.
            var removed = await CleanStaleAsync(d, state, snapNow, addsPending: false, ct);
            if (snapNow is not null && state.Key != snapNow.Key) { state.Key = snapNow.Key; AutoNetwork.SaveState(dir, state); }
            return removed is not null ? new(AutoNetworkResult.Updated, removed) : new(AutoNetworkResult.Unchanged, null);
        }
        // [2026-12-09] Only VPN addresses on this PC: say it in one plain line (once in the log). Nothing is rewritten and Play isn't blocked.
        if (d.OnlyVpn)
        {
            if (!string.Equals(Line, d.Line, StringComparison.Ordinal)) _rt.Log.Warn("network", d.Line!);
            return new(AutoNetworkResult.Error, d.Line);
        }
        if (d.Line == AutoNetwork.NoNetwork) return new(AutoNetworkResult.NeedsFix, AutoNetwork.NoNetwork);
        if (!d.Consistent && (d.Plan is null || d.Plan.Problems.Count > 0 || snapNow is null))
            return new(AutoNetworkResult.Error, d.Line ?? d.Plan?.Problems.FirstOrDefault() ?? "Couldn't work out the cab and LM addresses for this network.");
        if (snapNow is null || d.Plan is null) return new(AutoNetworkResult.Unchanged, null);

        var plan = d.Plan;
        // [2026-12-04] Another LM or relay is up: never rewrite lmnfig.ini or the cab addresses under it.
        if (!d.Consistent && ForeignLm() is { } foreign)
        {
            if (!string.Equals(_foreignLmLogged, foreign, StringComparison.Ordinal))
            {
                _rt.Log.Warn("network", "Auto setup left the cab and LM addresses alone: another LM or relay is running.");
                _foreignLmLogged = foreign;
            }
            return new(AutoNetworkResult.NeedsFix, foreign);
        }
        _foreignLmLogged = null;
        var cabsUp = 0; try { cabsUp = CabsRunning(); } catch { }
        // [2026-12-02] Only a setup that doesn't fit this PC's network is rewritten. One that already fits (a first run with no
        // state file, a different router, several addresses on the adapter, an extra test adapter) is adopted as it is.
        var replan = !d.Consistent;
        var needFiles = replan;
        if (cabsUp > 0 && (replan || d.NeedsLmRebind))
            return new(AutoNetworkResult.Waiting, replan ? ClientPortMap.UnroutedGame : AutoNetwork.GameRunningSetup);

        // Windows can't change an adapter without administrator rights and a DHCP-to-fixed choice: the player confirms in Quick start.
        if (Windows && replan && d.NeedsAddresses) return new(AutoNetworkResult.NeedsFix, d.Line ?? AutoNetwork.NeedsSetupWindows);

        var wantFirewall = d.FirewallBlocked;
        var fwLine = AutoNetwork.FirewallLine(Windows);
        // A background run never asks for a password. If the firewall is the only thing left, say so and stop.
        var applyFirewall = user && wantFirewall;

        if (!needFiles)
        {
            // Already fits: adopt it silently. Take back what the Client added to a network that's gone (never an address the files
            // still use) and forget a saved LM address that is a cab's own or isn't on this PC (back to Auto).
            string? tidy = await CleanStaleAsync(d, state, snapNow, addsPending: false, ct);
            var reset = d.ResetLanIp;
            if (reset)
            {
                _rt.Settings.Lm.LanIp = LmLanPick.Auto;
                _rt.Settings.Save(dir);
                _rt.Log.Info("network", "The saved LM address wasn't usable (a cab's own or not on this PC); the LM picks its address itself.");
            }
            state = AutoNetwork.LoadState(dir);
            if (!string.Equals(state.Key, snapNow.Key, StringComparison.Ordinal)) { state.Key = snapNow.Key; AutoNetwork.SaveState(dir, state); }
            ClientLmQuickStart.EnsureSingleIpHook(_rt);
            if ((force && !wantFirewall) || (d.NeedsLmRebind && cabsUp == 0))
            {
                try { await _rt.Lm.ApplyAsync(_rt.Settings.Lm, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { return new(AutoNetworkResult.Error, FirstLine(ex.Message, false)); }
                return new(AutoNetworkResult.Updated, null);
            }
            if (!wantFirewall) return new(tidy is not null || reset ? AutoNetworkResult.Updated : AutoNetworkResult.Unchanged, null);
        }

        var opts = new AutoNetworkOptions(snapNow, user, KeepAuto: true);
        string? staleNote = null;
        if (needFiles)
        {
            staleNote = await CleanStaleAsync(d, state, snapNow, addsPending: d.NeedsAddresses, ct);
            var res = await ClientLmQuickStart.ApplyAsync(_rt, plan, applyFirewall, ct, opts);
            if (!res.Ok)
            {
                _rt.Log.Warn("network", res.Message);
                return new(res.Cancelled || (d.NeedsAddresses && !user) ? AutoNetworkResult.NeedsFix : AutoNetworkResult.Error, FirstLine(res.Message, d.NeedsAddresses && !user));
            }
            state = AutoNetwork.LoadState(dir);
            state.Key = snapNow.Key;
            state.LoopbackFallback = false;   // now on a real network address
            AutoNetwork.SaveState(dir, state);
            _rt.Log.Info("network", "Network changed: cab " + plan.Folders.FirstOrDefault()?.PcbIp + ", LM " + plan.LmIp + " (" + snapNow.Interface + ").");
            if (d.VpnRepair) _rt.Log.Info("network", "A cab or LM address belonged to a VPN (Radmin, Hamachi or similar), so it was moved to this PC's real network address.");
        }
        else if (applyFirewall)
        {
            var fw = await ClientLmQuickStart.ApplyFirewallAsync(_rt, plan, ct);
            if (!fw.Ok) return new(AutoNetworkResult.NeedsFix, fw.Cancelled ? fwLine : FirstLine(fw.Message, false));
        }

        if (wantFirewall && !applyFirewall) return new(AutoNetworkResult.NeedsFix, fwLine);
        if (wantFirewall && applyFirewall)
        {
            // Look again: Fix only counts once the firewall actually lets the LM through.
            var again = await FirewallLineAsync(ct);
            if (again is not null) return new(AutoNetworkResult.NeedsFix, again);
        }
        return new(needFiles || applyFirewall ? AutoNetworkResult.Updated : AutoNetworkResult.Unchanged,
            needFiles ? (d.VpnRepair ? AutoNetwork.VpnFixed : AutoNetwork.Updated) : null);
    }

    static string FirstLine(string? s, bool needsPress)
    {
        if (needsPress) return "Your network changed. Press Fix to update the cab and LM addresses (one password prompt).";
        var t = (s ?? "").Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(t) ? "Couldn't update the cab and LM for this network." : t;
    }

    /// <summary>
    /// Takes back addresses the Client added to a network connection whose network is gone (Linux; the Client's own record
    /// says which, so nothing else is ever touched). Returns a plain line when something was taken back.
    /// </summary>
    async Task<string?> CleanStaleAsync(AutoNetworkDecision d, AutoNetworkState state, NetSnapshot? snap, bool addsPending, CancellationToken ct)
    {
        if (!Linux || d.StaleToRemove.Count == 0 || snap is null) return null;
        var cabsUp = 0; try { cabsUp = CabsRunning(); } catch { }
        if (cabsUp > 0) return null;
        string? note = null;
        foreach (var grp in d.StaleToRemove.GroupBy(a => a.Profile, StringComparer.Ordinal))
        {
            var ips = grp.Select(a => IPAddress.Parse(a.Ip)).ToList();
            var reapply = !addsPending && string.Equals(grp.Key, snap.Profile, StringComparison.Ordinal) ? snap.Interface : null;
            var o = await LmAddressSetup.RemoveFromProfileAsync(grp.Key, ips, Path.Combine(_rt.Config.DataDir, "network-backups"), Run, reapply, ct: ct);
            if (o.Ok)
            {
                var gone = grp.Select(a => a.Ip).ToHashSet(StringComparer.Ordinal);
                state.Added.RemoveAll(a => string.Equals(a.Profile, grp.Key, StringComparison.Ordinal) && gone.Contains(a.Ip));
                AutoNetwork.SaveState(_rt.Config.DataDir, state);
                _rt.Log.Info("network", o.Message);
                note = AutoNetwork.StaleRemoved;
            }
            else _rt.Log.Warn("network", o.Message);
        }
        return note;
    }

    /// <summary>Remembers addresses the Client wrote into a network connection, so they can be taken back when that network is gone.</summary>
    public void Record(LmAddressOutcome o, NetSnapshot snap)
    {
        if (o.Connection is null || o.Written.Count == 0) return;
        var st = AutoNetwork.LoadState(_rt.Config.DataDir);
        foreach (var ip in o.Written)
        {
            st.Added.RemoveAll(a => a.Ip == ip && a.Profile == o.Connection);
            st.Added.Add(new AddedAddress(ip, snap.Interface, o.Connection, snap.Subnet, snap.Prefix, DateTimeOffset.UtcNow));
        }
        AutoNetwork.SaveState(_rt.Config.DataDir, st);
    }
}
