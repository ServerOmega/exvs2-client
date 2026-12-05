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
        try { return LmLanPick.Enumerate() ?? Array.Empty<LmLanCandidate>(); } catch { return Array.Empty<LmLanCandidate>(); }
    }

    static IReadOnlyDictionary<string, IPAddress> DefaultGateways()
    {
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

    void OnChanged(object? s, EventArgs e) => Kick();
    void OnAvail(object? s, NetworkAvailabilityEventArgs e) => Kick();

    void Kick()
    {
        CancellationToken ct;
        lock (_mu) { if (_disposed || _cts is null) return; ct = _cts.Token; }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Debounce, ct);
                var snap = await TakeAsync(ct);
                var key = snap?.Key ?? "none";
                lock (_mu) { if (_lastTried == key) return; }
                var r = await RunAsync(user: false, ct);
                // Waiting (cabs open) and the like try again at the next change or poll; a settled answer is not repeated.
                lock (_mu) { _lastTried = r.State == AutoNetworkResult.Waiting ? null : key; }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _rt.Log.Warn("network", "Network check failed: " + ex.Message); }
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

    public async Task<NetSnapshot?> TakeAsync(CancellationToken ct = default)
    {
        var adapters = Adapters();
        var gws = Gateways();
        string? nm = null, ssid = null;
        if (Linux)
        {
            try
            {
                var r = await Run("nmcli", new[] { "-t", "-f", "NAME,DEVICE", "connection", "show", "--active" }, TimeSpan.FromSeconds(8), ct);
                if (r.ExitCode == 0) nm = r.Stdout;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or TimeoutException) { }
        }
        else if (Windows)
        {
            try
            {
                var r = await Run("netsh", new[] { "wlan", "show", "interfaces" }, TimeSpan.FromSeconds(8), ct);
                if (r.ExitCode == 0) ssid = AutoNetwork.ParseNetshSsid(r.Stdout);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or TimeoutException) { }
        }
        return AutoNetwork.Take(adapters, gws, iface =>
            nm is not null ? AutoNetwork.ParseNmcliProfile(nm, iface)
            : ssid is not null && (iface.Contains("wi-fi", StringComparison.OrdinalIgnoreCase) || iface.Contains("wireless", StringComparison.OrdinalIgnoreCase) || iface.Contains("wlan", StringComparison.OrdinalIgnoreCase)) ? ssid : null, ClientAddedIps());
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

    bool FollowsNetwork()
    {
        var lm = _rt.Settings.Lm;
        return lm.Mode == LmMode.Local && !lm.OneLmPerCab;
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
        var snap = await TakeAsync(ct);
        var adapters = Adapters();
        var state = AutoNetwork.LoadState(_rt.Config.DataDir);
        var cidr = snap?.Subnet;
        var lin = Linux && snap is not null ? LinuxFirewallProbe(cidr) : LinuxFirewallHint.None;
        var win = Windows ? WindowsFirewallProbe() : WindowsFirewallHint.None;
        var dhcp = false;
        if (Windows && snap is not null)
        {
            try
            {
                var nic = new MultiCabIps(_rt.Config.DataDir).ReadAdapters().FirstOrDefault(n => n.Addresses.Any(a => a.Ip == snap.Address));
                dhcp = nic?.Dhcp ?? false;
            }
            catch { }
        }
        var lmStatus = _rt.Lm.Status();
        var port = _rt.Server?.Context.GameListen?.IPEndPoint?.Port ?? 28080;
        return AutoNetwork.Decide(new AutoNetworkInput(snap, adapters, state, ReadFolders(), _rt.Settings.Lm.LanIp,
            lmStatus.State == LmState.Running ? lmStatus.LanIp : null, port, Windows, lin, win, dhcp));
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
    public async Task<AutoNetworkResult> RunAsync(bool user, CancellationToken ct = default, bool force = false)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var r = await RunCoreAsync(user, ct, force);
            Line = r.Ok ? null : r.Message;
            if (r.State is AutoNetworkResult.Updated or AutoNetworkResult.NeedsFix or AutoNetworkResult.Error) _rt.NotifyChanged();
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
        var d = await InspectAsync(ct);
        var state = AutoNetwork.LoadState(dir);
        var snapNow = await TakeAsync(ct);

        if (!d.Applicable)
        {
            // Not a LAN setup: the network doesn't matter. Still take back what the Client added to networks that are gone.
            var removed = await CleanStaleAsync(d, state, snapNow, addsPending: false, ct);
            if (snapNow is not null && state.Key != snapNow.Key) { state.Key = snapNow.Key; AutoNetwork.SaveState(dir, state); }
            return removed is not null ? new(AutoNetworkResult.Updated, removed) : new(AutoNetworkResult.Unchanged, null);
        }
        if (d.Line == AutoNetwork.NoNetwork) return new(AutoNetworkResult.NeedsFix, AutoNetwork.NoNetwork);
        if (!d.Consistent && (d.Plan is null || d.Plan.Problems.Count > 0 || snapNow is null))
            return new(AutoNetworkResult.Error, d.Line ?? d.Plan?.Problems.FirstOrDefault() ?? "Couldn't work out the cab and LM addresses for this network.");
        if (snapNow is null || d.Plan is null) return new(AutoNetworkResult.Unchanged, null);

        var plan = d.Plan;
        // [2026-12-04] Another LM or relay is up: never rewrite lmnfig.ini or the cab addresses under it.
        if (!d.Consistent && ForeignLm() is { } foreign)
        {
            _rt.Log.Warn("network", "Auto setup left the cab and LM addresses alone: another LM or relay is running.");
            return new(AutoNetworkResult.NeedsFix, foreign);
        }
        var cabsUp = 0; try { cabsUp = CabsRunning(); } catch { }
        // [2026-12-02] Only a setup that doesn't fit this PC's network is rewritten. One that already fits (a first run with no
        // state file, a different router, several addresses on the adapter, an extra test adapter) is adopted as it is.
        var replan = !d.Consistent;
        var needFiles = replan;
        if (cabsUp > 0 && replan)
            return new(AutoNetworkResult.Waiting, d.NetworkChanged
                ? AutoNetwork.GameRunningChanged
                : AutoNetwork.GameRunningSetup);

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
            needFiles ? AutoNetwork.Updated : null);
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
