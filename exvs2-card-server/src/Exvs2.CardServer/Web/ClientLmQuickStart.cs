using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;

namespace Exvs2.CardServer.Web;

/// <summary>[2026-11-30] Quick start APIs: detect cab folders, plan/apply stand-in LM setup, and the health checklist.</summary>
public static class ClientLmQuickStart
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed class PreviewBody
    {
        public List<string>? Paths { get; set; }
        public string? Mode { get; set; }
        public bool? ApplyFirewall { get; set; }
        /// <summary>One folder with its own LM address (Single IP off). Only Settings > LM sets it.</summary>
        public bool? Separate { get; set; }
        /// <summary>The player confirmed that Windows may briefly drop the connection to switch a DHCP adapter to a fixed address.</summary>
        public bool? ConfirmDhcp { get; set; }
    }

    public static LmHealthReport Health(ClientRuntime rt, IReadOnlyList<LmLanCandidate>? adapters = null, DateTimeOffset? now = null)
    {
        adapters ??= rt.AutoNetwork.PlanningAdapters();
        var folders = new List<LmHealthFolder>();
        foreach (var e in rt.Games.List())
        {
            try
            {
                var s = rt.Games.State(e.Name);
                folders.Add(new LmHealthFolder(s.Name, s.PcbIp, s.LmIp, s.Server, s.Terminal, s.Exists && s.LooksLikeGame, null, e.LaunchWithPlay));
            }
            // [2026-12-02 item 27] never drop a listed folder: say which one and why
            catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
            {
                folders.Add(new LmHealthFolder(e.Name, null, null, null, null, false, ex.Message));
            }
        }
        var lm = rt.Lm.Status();
        DateTimeOffset? since = null;
        try { if (rt.Parity.Cabs.LastStartedUtc() is { } t) since = DateTime.SpecifyKind(t, DateTimeKind.Utc); } catch { }
        var cabRunning = false;
        try { cabRunning = rt.Parity.Cabs.RunningCount() > 0; } catch { }
        var port = rt.Server?.Context.GameListen?.IPEndPoint?.Port ?? 28080;
        var linux = OperatingSystem.IsLinux();
        var primary = LanSetupHint.PrimaryOf(adapters.Where(LmLanPick.Usable).ToList());
        var cidr = primary is null ? null : LinuxFirewall.CidrOf(primary.Address, primary.PrefixLength is > 0 and <= 32 ? primary.PrefixLength : 24);
        var fwL = linux ? rt.AutoNetwork.LinuxFirewallProbe(cidr) : LinuxFirewallHint.None;
        var thisPcOnly = folders.Count > 0 && folders.All(f => LmLanPick.ParseV4(f.PcbIp) is { } ip && IPAddress.IsLoopback(ip));
        // [2026-12-03] Single IP without admin: one ready cab sharing this PC's address with the LM. Windows needs nothing in the
        // cab; Linux (Wine/Proton) needs the hook key LmDiscoveryAltPort.
        var sharedIpReuse = false;
        var shareHookMissing = false;
        try
        {
            var ready = new List<GameFolderState>();
            var readyPaths = new List<string>();
            foreach (var e in PlayFolders(rt))
            {
                try
                {
                    var s = rt.Games.State(e.Name);
                    if (s.Exists && s.LooksLikeGame) { ready.Add(s); readyPaths.Add(e.Path); }
                }
                catch (GameFolderException) { }
            }
            if (ready.Count == 1 && SharesAddress(ready[0].PcbIp, ready[0].LmIp))
            {
                sharedIpReuse = true;
                shareHookMissing = SingleIpShare.NeedsHookKey() && !HookKeyOn(rt, readyPaths[0]);
            }
        }
        catch { }
        var reg = rt.CabRegistration();   // [2026-12-14] did the card server see this cab register?
        var snap = new LmHealthSnapshot(
            CardServerRunning: rt.Started && rt.Server is not null,
            CardServer: $"{LmQuickStart.ThisPcHost}:{port}",
            LmMode: lm.Mode,
            LmState: lm.State,
            LmBoundIp: lm.LanIp,
            OtherLmOnLan: lm.State == LmState.Blocked,
            CabsHeard: lm.Cabs,
            CabRunning: cabRunning,
            CabSince: since,
            Now: now ?? DateTimeOffset.UtcNow,
            LinuxFirewall: linux ? fwL : null,
            WindowsFirewall: OperatingSystem.IsWindows() ? WindowsFirewall.Inspect(null) : null,
            SharedIpReuse: sharedIpReuse,
            ShareHookMissing: shareHookMissing,
            GamePorts: ExtraGamePorts(rt),
            CabOnlineProblem: rt.CabLink.Line,
            CabRegisteredAt: reg.At,
            CabRegisteredKnown: reg.Known,
            IgnoreOtherLms: rt.Settings.Lm.IgnoreOtherLms);
        return LmHealthCheck.Run(folders, adapters, snap, thisPcOnly, OperatingSystem.IsWindows());
    }

    /// <summary>[2026-12-05] This Client's extra game ports (one per other matchmaking server), for the Server= health line.</summary>
    static IReadOnlyCollection<int> ExtraGamePorts(ClientRuntime rt)
    {
        var l = new List<int>();
        try
        {
            foreach (var x in rt.Config.Config.Listen.ExtraGame ?? new())
                if (CardServerPort.PortOf(x.Url) is int p) l.Add(p);
        }
        catch (Exception) { }
        return l;
    }

    public static object HealthDto(LmHealthReport r) => new
    {
        ready = r.Ready,
        anyProblem = r.AnyProblem,
        items = r.Items.Select(i => new { id = i.Id, level = i.Level.ToString().ToLowerInvariant(), message = i.Message, fix = i.Fix }).ToList(),
    };

    /// <summary>[2026-12-06 EXV-90] Cab folders on this PC (read-only scan): a previous Client's list, the folders next to the ones
    /// already added, and the usual game locations (Windows and Linux).</summary>
    public static IReadOnlyList<DetectedGameFolder> DetectFolders(ClientRuntime rt)
    {
        var listed = rt.Games.List().Select(e => e.Path).ToList();
        var prev = PreviousClientData.Find(rt.Config.DataDir, Path.GetDirectoryName(rt.Config.Path)).Select(c => c.Path).ToList();
        return GameFolderDetect.Find(listed, previousClientDirs: prev, nextToRoots: GameFolderDetect.ParentsOf(listed));
    }

    /// <summary>One found folder for the pages: its cab and LM addresses and its card masked to the last 4 only.</summary>
    public static object DetectDto(DetectedGameFolder f, IReadOnlyList<DetectedGameFolder>? all = null)
    {
        var info = GameFolderDetect.Describe(f.Path);
        var tick = all is not null && GameFolderDetect.TickByDefault(f, all);
        return new { path = f.Path, name = f.Name, reason = f.Reason, listed = f.Listed, previous = f.Reason == GameFolderDetect.ReasonPrevious,
            ticked = tick, cabIp = info.CabIp, lmIp = info.LmIp, card = info.Card };
    }

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        IResult Ok(object o) => Results.Json(o, Json);

        app.MapGet("/api/op/lm/health", (HttpContext h) => { Op(h); return Ok(HealthDto(Health(rt))); });

        app.MapGet("/api/op/lm/quick/detect", (HttpContext h) =>
        {
            Op(h);
            var found = DetectFolders(rt);
            var adapters = rt.AutoNetwork.Adapters();
            // Setup ticks only the primary folder, so the default mode stays "This computer, one cab".
            var mode = LmQuickStart.DefaultMode(adapters, found.Count(f => GameFolderDetect.TickByDefault(f, found)));
            return Ok(new
            {
                folders = found.Select(f => DetectDto(f, found)),
                previousCount = found.Count(f => !f.Listed && f.Reason == GameFolderDetect.ReasonPrevious),
                // [2026-12-03] The page picks the mode from how many folders are ticked (one cab = single IP), not from
                // how many were found next to each other (_P2 to _P4 siblings made a one-cab player get loopback).
                singleIpAvailable = adapters.Any(LmLanPick.Usable),
                defaultMode = mode == LmNetworkMode.SingleIp ? "singleip" : mode.ToString().ToLowerInvariant(),
                defaultModeLabel = LmQuickStart.Label(mode),
            });
        });

        // [2026-12-06 EXV-90] Cabs > Game folders: the same read-only scan, only the folders not added yet. Adding goes through
        // /api/op/games/add (backups first), one folder at a time.
        app.MapGet("/api/op/games/detect", (HttpContext h) =>
        {
            Op(h);
            var found = DetectFolders(rt).Where(f => !f.Listed).ToList();
            return Ok(new { folders = found.Select(f => DetectDto(f, found)), previousCount = found.Count(f => f.Reason == GameFolderDetect.ReasonPrevious) });
        });

        app.MapPost("/api/op/lm/quick/preview", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<PreviewBody>(h);
            return Ok(PreviewDto(BuildPlan(rt, b), b.ApplyFirewall == true));
        });

        // [2026-12-02 items 2 and 27] The one Fix button: rewrite every listed folder's addresses for this PC with the
        // Quick start planner (no typing). A LAN setup that needs a new adapter address goes to Quick start instead.
        app.MapPost("/api/op/lm/quick/fix", async (HttpContext h) =>
        {
            Op(h); Write(h);
            // [2026-12-03] Fix only touches the folders ticked to launch with Play, never an unticked cab. [2026-12-10] The one exception is
            // a cab Play just refused (its own Play button gates it ticked or not): that cab gets its LM address repaired too, and only that.
            var listed = PlayFolders(rt);
            var refused = rt.Parity.GateRefusedIds;
            var gateIds = listed.Select(e => e.Id).Concat(refused).Distinct(StringComparer.Ordinal).ToList();
            if (gateIds.Count == 0) return Ok(new { ok = false, message = rt.Games.List().Count == 0 ? "Add a game folder first." : "Tick a game folder for Play first.", fix = "/setup/quick" });
            var cabsUp = 0; try { cabsUp = rt.Parity.Cabs.RunningCount(); } catch { }
            if (cabsUp > 0) throw new ApiException(409, "cab_running", "Close your cabs first, then press Fix again.");
            // After the repair, the same check Play makes must pass: "Fixed" is only said when Play would now go ahead.
            object Done(bool ok, string message, string? fix, object? health)
            {
                if (ok && rt.Parity.GateProblem(gateIds, repair: true, cabAddresses: false) is { } left) { ok = false; message = left; fix = null; }
                return new { ok, message, fix, health };
            }
            if (listed.Count == 0) return Ok(Done(true, "Fixed. Press Play.", null, HealthDto(Health(rt))));
            // [2026-12-02 auto network] A LAN setup follows the network: the same automatic run the Client does by itself, with
            // the one password prompt allowed (firewall, address). Nothing to type.
            var auto = await rt.AutoNetwork.InspectAsync(h.RequestAborted);
            if (auto.Applicable)
            {
                var ar = await rt.AutoNetwork.RunAsync(user: true, h.RequestAborted, force: true);
                return Ok(Done(ar.Ok, ar.Ok ? "Fixed. Press Play." : OneLine(ar.Message),
                    !ar.Ok && OperatingSystem.IsWindows() && auto.NeedsAddresses ? "/setup/quick" : null, HealthDto(Health(rt))));
            }
            var adapters = rt.AutoNetwork.Adapters();
            var local = adapters.Where(LmLanPick.Usable).Select(c => c.Address.ToString()).ToHashSet(StringComparer.Ordinal);
            var folders = listed.Select(e => { try { return GameFolderDetect.ReadFolder(e.Path, true, e.Name); } catch { return null; } }).Where(x => x is not null).Select(x => x!).ToList();
            var current = FolderAutoAddress.CurrentLm(rt.Settings.Lm.LanIp, folders, local);
            // [2026-12-03] One folder: the automatic choice (single IP on this PC's network address, loopback with no network).
            var mode = listed.Count == 1 ? null : "lan";
            var fixBody = new PreviewBody { Paths = listed.Select(e => e.Path).ToList(), Mode = mode };
            var plan = BuildPlan(rt, fixBody);
            if (!plan.CanApply || plan.AddressesToAdd.Count > 0)
                return Ok(new { ok = false, message = OneLine(plan.Problems.FirstOrDefault() ?? "This needs one administrator prompt. Open Quick start to finish."), fix = "/setup/quick" });
            var result = await ApplyAsync(rt, plan, false, h.RequestAborted);
            if (result.Ok) RememberFallback(rt, IsAutoFallback(fixBody, plan.Folders.Count, plan.Mode, rt.AutoNetwork.PlanningAdapters()));
            return Ok(Done(result.Ok, result.Ok ? "Fixed. Press Play." : OneLine(result.Message), result.Ok ? null : "/setup/quick", HealthDto(Health(rt))));
        });

        app.MapPost("/api/op/lm/quick/apply", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<PreviewBody>(h);
            var plan = BuildPlan(rt, b);
            if (!plan.CanApply) throw new ApiException(400, "quick_start", plan.Problems.Count > 0 ? string.Join(" ", plan.Problems) : "Nothing to apply. Tick a cab folder first.");
            var cabsUp = 0; try { cabsUp = rt.Parity.Cabs.RunningCount(); } catch { }
            if (cabsUp > 0) throw new ApiException(409, "cab_running", "Close your cabs first. Quick start writes cab files and may change this PC's addresses, so it is only done when no cab is running.");
            var result = await ApplyAsync(rt, plan, b.ApplyFirewall == true, h.RequestAborted);
            if (result.Ok) RememberFallback(rt, IsAutoFallback(b, plan.Folders.Count, plan.Mode, rt.AutoNetwork.PlanningAdapters()));
            return Ok(new { ok = result.Ok, message = result.Message, steps = result.Steps, health = HealthDto(Health(rt)), cancelled = result.Cancelled });
        });

        // [2026-12-03] Settings > LM "Single IP mode" checkbox: one listed cab shares this PC's address (on) or gets its own LM address (off).
        app.MapPost("/api/op/lm/quick/single", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<SingleIpBody>(h);
            var r = await SetSingleIpAsync(rt, b.On == true, h.RequestAborted);
            return Ok(new { ok = r.Ok, message = r.Message, health = HealthDto(Health(rt)) });
        });
    }

    /// <summary>The Settings > LM checkbox state: whether exactly one cab is listed, and whether it shares this PC's address with the LM.
    /// A folder with no address yet counts as ticked (the default).</summary>
    public static (bool OneCab, bool Single) SingleIpState(ClientRuntime rt)
    {
        var l = PlayFolders(rt);
        if (l.Count != 1) return (false, false);
        try
        {
            var st = rt.Games.State(l[0].Name);
            var pcb = (st.PcbIp ?? "").Trim();
            if (pcb.Length == 0) return (true, true);
            return (true, !FolderAutoAddress.IsLoopback(pcb) && string.Equals(pcb, (st.LmIp ?? "").Trim(), StringComparison.Ordinal));
        }
        catch (GameFolderException) { return (true, true); }
    }

    public sealed class SingleIpBody { public bool? On { get; set; } }

    public const string SingleIpNeedsOneCab = "Single IP is for one cab. Tick one game folder for Play, or use Setup if you play with several.";
    public const string SingleIpCloseCab = "Close your cab first, then try again.";

    /// <summary>The Settings > LM checkbox. On: the cab and the LM share this PC's address. Off: the previous separate-address setup.
    /// Writes the folder's inis (with backups) and restarts the LM, only when no cab is running.</summary>
    public static async Task<ApplyResult> SetSingleIpAsync(ClientRuntime rt, bool on, CancellationToken ct)
    {
        var listed = PlayFolders(rt);
        if (listed.Count != 1) return new(false, false, SingleIpNeedsOneCab, Array.Empty<string>());
        var cabsUp = 0; try { cabsUp = rt.AutoNetwork.CabsRunningNow(); } catch { }
        if (cabsUp > 0) return new(false, false, SingleIpCloseCab, Array.Empty<string>());
        var body = new PreviewBody { Paths = new() { listed[0].Path }, Mode = on ? "singleip" : "lan", Separate = !on };
        var plan = BuildPlan(rt, body);
        if (!plan.CanApply) return new(false, false, plan.Problems.Count > 0 ? plan.Problems[0] : "Couldn't set this up.", Array.Empty<string>());
        var result = await ApplyAsync(rt, plan, false, ct);
        if (result.Ok) RememberFallback(rt, false);
        // Single IP off on Linux: the hook stops copying the LM discovery (backed up first).
        if (result.Ok && !on && SingleIpShare.NeedsHookKey())
            try { SetHookKey(rt, listed[0].Path, false); } catch (GameFolderException ex) { rt.Log.Warn("gamefolders", listed[0].Name + ": " + SingleIpShare.HookKey + ": " + OneLine(ex.Message)); }
        return result;
    }

    public static QuickStartPlan BuildPlan(ClientRuntime rt, PreviewBody b)
    {
        // [2026-12-03] This PC's current address first, the same pick the network watcher makes, so one click is enough.
        var adapters = rt.AutoNetwork.PlanningAdapters();
        var listed = rt.Games.List().ToDictionary(e => CabRunningCheck.Norm(e.Path), e => e, StringComparer.OrdinalIgnoreCase);
        var paths = (b.Paths ?? new()).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var folders = new List<QuickFolderIn>();
        foreach (var path in paths)
        {
            if (GameFolderService.FolderProblem(path) is { } why) throw new ApiException(400, "game_folder", why);
            var full = Path.GetFullPath(path);
            var hit = listed.GetValueOrDefault(CabRunningCheck.Norm(full));
            folders.Add(GameFolderDetect.ReadFolder(full, hit is not null, hit?.Name));
        }
        LmNetworkMode? mode = null;
        if (!string.IsNullOrWhiteSpace(b.Mode))
        {
            var raw = b.Mode.Trim();
            mode = raw.Equals("thispconly", StringComparison.OrdinalIgnoreCase) || raw.Equals("this-pc-only", StringComparison.OrdinalIgnoreCase) || raw.Equals("loopback", StringComparison.OrdinalIgnoreCase)
                ? LmNetworkMode.ThisPcOnly
                : raw.Equals("singleip", StringComparison.OrdinalIgnoreCase) || raw.Equals("single-ip", StringComparison.OrdinalIgnoreCase) || raw.Equals("thispconecab", StringComparison.OrdinalIgnoreCase) || raw.Equals("this-pc-one-cab", StringComparison.OrdinalIgnoreCase)
                    ? LmNetworkMode.SingleIp
                : raw.Equals("lan", StringComparison.OrdinalIgnoreCase) || raw.Equals("thispcandmylan", StringComparison.OrdinalIgnoreCase) || raw.Equals("network", StringComparison.OrdinalIgnoreCase)
                    ? LmNetworkMode.Lan
                    : throw new ApiException(400, "mode", "Pick This computer, one cab, or Also other cabinets on my network.");
        }
        if (mode is LmNetworkMode.Lan && folders.Count == 1 && b.Separate != true)
            mode = LmNetworkMode.SingleIp;
        else if (mode is null)
            mode = LmQuickStart.DefaultMode(adapters, folders.Count);
        var port = rt.Server?.Context.GameListen?.IPEndPoint?.Port ?? 28080;
        var linux = OperatingSystem.IsLinux();
        var windows = OperatingSystem.IsWindows();
        var primary = LanSetupHint.PrimaryOf(adapters.Where(LmLanPick.Usable).ToList());
        var cidr = primary is null ? null : LinuxFirewall.CidrOf(primary.Address, primary.PrefixLength is > 0 and <= 32 ? primary.PrefixLength : 24);
        var fw = linux ? rt.AutoNetwork.LinuxFirewallProbe(cidr) : LinuxFirewallHint.None;
        var wfw = windows ? WindowsFirewall.Inspect(null) : WindowsFirewallHint.None;
        var plan = LmQuickStart.Plan(folders, adapters, $"{LmQuickStart.ThisPcHost}:{port}", mode, fw, wfw, windows, false);
        // [2026-12-05 settings freeze] Whether the adapter is on DHCP only matters when Windows has to add an address; it is read
        // (PowerShell, slow on some PCs) only then, and remembered for a minute.
        // [2026-12-06] Converting DHCP needs an explicit confirm (the connection may drop briefly). A single cab never converts.
        if (windows && primary is not null && plan.AddressesToAdd.Count > 0 && rt.AutoNetwork.AdapterIsDhcp(primary.Address.ToString()))
            plan = LmQuickStart.Plan(folders, adapters, $"{LmQuickStart.ThisPcHost}:{port}", mode, fw, wfw, windows, true, confirmDhcp: b.ConfirmDhcp == true);
        // Loopback is never assigned. With no network the plan cannot apply (the game cannot bind 127.0.0.x).
        return plan;
    }

    /// <summary>Loopback is no longer a fallback (the game cannot bind 127.0.0.x other than .1). Kept so older call sites compile.</summary>
    public static bool IsAutoFallback(PreviewBody b, int folderCount, LmNetworkMode mode, IReadOnlyList<LmLanCandidate> adapters) => false;

    static void RememberFallback(ClientRuntime rt, bool fallback)
    {
        try
        {
            var st = AutoNetwork.LoadState(rt.Config.DataDir);
            if (st.LoopbackFallback == fallback) return;
            st.LoopbackFallback = fallback;
            AutoNetwork.SaveState(rt.Config.DataDir, st);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static object PreviewDto(QuickStartPlan p, bool applyFirewall = false) => new
    {
        canApply = p.CanApply,
        mode = p.Mode == LmNetworkMode.ThisPcOnly ? "thispconly" : p.Mode == LmNetworkMode.SingleIp ? "singleip" : "lan",
        modeLabel = LmQuickStart.Label(p.Mode),
        sharedIpReuse = p.SharedIpReuse,
        adapter = p.Adapter,
        prefix = p.Prefix,
        lmIp = p.LmIp,
        server = p.Server,
        folders = p.Folders.Select(f => new { path = f.Path, name = f.Name, alreadyListed = f.AlreadyListed, seat = f.Seat, pcbIp = f.PcbIp, lmIp = f.LmIp, server = f.Server, ipChanged = f.IpChanged, seatChanged = f.SeatChanged, serverChanged = f.ServerChanged }),
        addressesToAdd = p.AddressesToAdd,
        adminNeeded = p.AdminNeeded,
        convertDhcp = p.ConvertDhcp,
        dhcpConvertNeeded = p.DhcpConvertNeeded,
        firewallLikelyBlocked = p.FirewallLikelyBlocked,
        firewallCommands = p.FirewallCommands,
        notes = p.Notes,
        problems = p.Problems,
        adminWarning = LmQuickStart.AdminWarning(p, applyFirewall),
        adminWarningKey = LmQuickStart.AdminWarningKey(p, applyFirewall),
        adminPrompts = LmQuickStart.AdminPromptCount(p, applyFirewall),
    };

    public sealed record ApplyResult(bool Ok, bool Cancelled, string Message, IReadOnlyList<string> Steps);

    public static async Task<ApplyResult> ApplyAsync(ClientRuntime rt, QuickStartPlan plan, bool applyFirewall, CancellationToken ct, AutoNetworkOptions? auto = null)
    {
        var steps = new List<string>();
        if (!plan.CanApply) return new(false, false, string.Join(" ", plan.Problems), steps);

        var hookChoice = rt.Settings.HookPatches ?? new HookPatchChoice();
        IReadOnlyDictionary<string, bool>? switches = hookChoice.Install
            ? (hookChoice.Any ? hookChoice.Switches() : null)
            : HookDllSettings.Known.ToDictionary(k => k.Key, _ => false);

        GameFolderEntry? Listed(string path) =>
            rt.Games.List().FirstOrDefault(x => CabRunningCheck.Norm(x.Path) == CabRunningCheck.Norm(path));

        try
        {
        foreach (var f in plan.Folders)
        {
            ct.ThrowIfCancellationRequested();
            // Re-running Setup or switching modes must be idempotent: a folder already in the list is updated, never added twice.
            var e = Listed(f.Path);
            var added = false;
            if (e is null)
            {
                try
                {
                    e = rt.Games.Add(f.Path, f.Name);
                    added = true;
                    if (rt.Games.LastAddMessage is { } replaced) steps.Add(replaced);
                }
                catch (GameFolderException ex)
                {
                    e = Listed(f.Path);
                    if (e is null) return new(false, false, OneLine(ex.Message), steps);
                }
            }
            if (added)
            {
                try { steps.Add(e.Name + ": " + rt.Games.DevMenuDefaults(e.Id)); } catch (GameFolderException ex) { steps.Add(e.Name + ": Dev menu defaults not set: " + ex.Message); }
                try { steps.Add(e.Name + ": " + rt.Games.FreePlayDefaults(e.Id)); } catch (GameFolderException ex) { steps.Add(e.Name + ": Free play not set: " + ex.Message); }
                var hook = rt.Hooks.AutoInstall(e.Path, switches, rt.Parity.Cabs.Hooks);
                (hook.State is "skipped" or "error" ? (Action<string, string>)rt.Log.Warn : rt.Log.Info)("patches", $"{e.Name}: {hook.Message}");
                steps.Add(e.Name + ": " + hook.Message);
                if (rt.Games.LastCardNote is { } cardNote) steps.Add(e.Name + ": " + cardNote);
            }
            GameFolderPreview pv;
            try
            {
                pv = rt.Games.Preview(e.Id, new GameFolderEdit { Terminal = f.Seat, PcbIp = f.PcbIp, LmIp = f.LmIp, Server = f.Server, ServerAlsoLm = true, SnowForceAddresses = auto is not null, SnowInterfaceName = auto?.Snap.Interface });
            }
            catch (GameFolderException ex) { return new(false, false, OneLine(ex.Message), steps); }
            if (pv.Running is not null) return new(false, false, "Close " + e.Name + " first. " + pv.Running, steps);
            if (pv.Rows.Count > 0)
            {
                var r = rt.Games.Apply(pv.Id);
                if (!r.Ok) return new(false, false, r.Message, steps);
                steps.Add(e.Name + ": saved seat, IPs and card server address (files backed up first).");
            }
            else steps.Add(e.Name + ": seat, IPs and card server address were already right.");
            if (plan.SharedIpReuse && SingleIpShare.NeedsHookKey())
            {
                // [2026-12-03] Single IP on Linux: the only cab file change is this hook key (backed up first). No address, no admin.
                try { steps.Add(e.Name + ": " + SetHookKey(rt, e.Path, true)); }
                catch (GameFolderException ex) { return new(false, false, e.Name + ": " + OneLine(ex.Message), steps); }
            }
        }

        foreach (var note in rt.Games.EnsureSeats()) steps.Add(note);

        if (plan.AddressesToAdd.Count > 0)
        {
            var addr = await AddAddressesAsync(rt, plan, ct, auto);
            steps.Add(addr.Message);
            if (!addr.Ok) return new(false, addr.Cancelled, addr.Message, steps);
        }

        if (applyFirewall && plan.FirewallLikelyBlocked)
        {
            var fw = await ApplyFirewallAsync(rt, plan, ct);
            steps.Add(fw.Message);
            if (!fw.Ok && !fw.Cancelled) return new(false, false, fw.Message, steps);
            if (fw.Cancelled) steps.Add("Firewall change was declined; the LM ports were not opened. You can apply them later from the health check.");
        }

        rt.Settings.Lm.Mode = LmMode.Local;
        if (auto is { KeepAuto: true }) rt.Settings.Lm.LanIp = "auto";
        else if (!string.IsNullOrWhiteSpace(plan.LmIp) && GameOptions.IsIPv4(plan.LmIp)) rt.Settings.Lm.LanIp = plan.LmIp;
        rt.Settings.Save(rt.Config.DataDir);
        try
        {
            await rt.Lm.ApplyAsync(rt.Settings.Lm, ct);
            var st = rt.Lm.Status();
            // Auto picks the address the folders now name. If it landed anywhere else, pin the planned one (never a cab's).
            if (auto is { KeepAuto: true } && st.State == LmState.Running && !string.Equals(st.LanIp, plan.LmIp, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(plan.LmIp) && GameOptions.IsIPv4(plan.LmIp))
            {
                rt.Settings.Lm.LanIp = plan.LmIp;
                rt.Settings.Save(rt.Config.DataDir);
                await rt.Lm.ApplyAsync(rt.Settings.Lm, ct);
                st = rt.Lm.Status();
            }
            steps.Add(st.State == LmState.Running
                ? "Started the stand-in LM (Local)."
                : st.State == LmState.Blocked
                    ? st.Message
                    : "Tried to start the stand-in LM: " + st.Message);
            if (st.State is LmState.Error or LmState.Off)
                return new(false, false, st.Message, steps);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            steps.Add("Couldn't start the stand-in LM: " + ex.Message);
            return new(false, false, ex.Message, steps);
        }

        rt.Log.Info("lm", "Quick start finished: stand-in LM " + plan.LmIp + " for " + plan.Folders.Count + " cab folder(s).");
        rt.NotifyChanged();
        return new(true, false, "The stand-in LM is set up. Check the list below, then press Play when you're ready.", steps);
        }
        catch (GameFolderException ex) { return new(false, false, OneLine(ex.Message), steps); }
        catch (IOException ex) { return new(false, false, OneLine(ex.Message), steps); }
    }

    static async Task<ApplyResult> AddAddressesAsync(ClientRuntime rt, QuickStartPlan plan, CancellationToken ct, AutoNetworkOptions? auto = null)
    {
        var needs = new List<CabIpNeed>();
        foreach (var f in plan.Folders)
            needs.Add(new CabIpNeed(f.Name, f.PcbIp, f.Seat, "cab"));
        if (!string.IsNullOrWhiteSpace(plan.LmIp)) needs.Add(new CabIpNeed("LM", plan.LmIp, null, "lm"));

        if (OperatingSystem.IsLinux())
        {
            var adapters = rt.AutoNetwork.Adapters();
            // [2026-12-02 auto network] The main address is the one the planner used (an address left over from another
            // network on the same adapter is never the "main" one).
            var primaryIp = auto is not null ? IPAddress.Parse(auto.Snap.Address) : LanSetupHint.PrimaryOf(adapters.Where(LmLanPick.Usable).ToList())?.Address;
            if (primaryIp is null || string.IsNullOrWhiteSpace(plan.Adapter))
                return new(false, false, "This PC has no usable LAN address to add the extra IPs to.", Array.Empty<string>());
            var adds = plan.AddressesToAdd.Select(IPAddress.Parse).ToList();
            var backup = Path.Combine(rt.Config.DataDir, "network-backups");
            var outcome = await LmAddressSetup.ApplyManyAsync(plan.Adapter, primaryIp, adds, plan.Prefix, backup, rt.AutoNetwork.Run, rt.AutoNetwork.HasAddress, ct: ct, allowPrompt: auto?.AllowPrompt ?? true);
            if (outcome.Ok)
            {
                // Remember what was written, so it is taken back when this network is gone.
                var snapNow = auto?.Snap ?? await rt.AutoNetwork.TakeAsync(ct);
                if (snapNow is not null) rt.AutoNetwork.Record(outcome, snapNow);
                var st = LinuxMultiCabIps.LoadState(rt.Config.DataDir);
                st.On = true; st.At = DateTimeOffset.UtcNow; st.Adapter = plan.Adapter; st.Prefix = plan.Prefix;
                foreach (var ip in plan.AddressesToAdd)
                    if (!st.Added.Contains(ip)) st.Added.Add(ip);
                LinuxMultiCabIps.SaveState(rt.Config.DataDir, st);
            }
            return new(outcome.Ok, false, outcome.Message, Array.Empty<string>());
        }

        if (OperatingSystem.IsWindows())
        {
            var ips = new MultiCabIps(rt.Config.DataDir);
            var status = ips.GetStatus();
            if (status.On)
            {
                var off = ips.TurnOff();
                if (!off.Ok && !off.Cancelled) return new(false, false, off.Message, Array.Empty<string>());
                if (off.Cancelled) return new(false, true, MultiCabIps.AdminDeclinedMessage, Array.Empty<string>());
            }
            var r = await Task.Run(() => ips.TurnOn(needs, fixSkip: true, convertDhcp: plan.ConvertDhcp, persist: true), ct);
            return new(r.Ok, r.Cancelled, r.Message, Array.Empty<string>());
        }

        return new(false, false, "Adding addresses automatically is only supported on Windows and Linux.", Array.Empty<string>());
    }

    internal static async Task<ApplyResult> ApplyFirewallAsync(ClientRuntime rt, QuickStartPlan plan, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            var dir = Path.Combine(rt.Config.DataDir, "netip");
            Directory.CreateDirectory(dir);
            var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
            var result = Path.Combine(dir, $"fw-{stamp}.result.json");
            var script = Path.Combine(dir, $"fw-{stamp}.ps1");
            var fwBytes = Encoding.UTF8.GetBytes(WindowsFirewall.ApplyScript(result));
            var fwSha = WindowsPowerShell.Sha256Hex(fwBytes);
            File.WriteAllBytes(script, fwBytes);
            var ps = new WindowsPowerShell();
            var r = await Task.Run(() => ps.RunElevated(script, result, TimeSpan.FromMinutes(2), fwSha), ct);
            if (r.Cancelled) return new(false, true, "The administrator prompt was declined; the firewall was not changed.", Array.Empty<string>());
            if (r.ExitCode != 0) return new(false, false, "Couldn't apply the firewall change.", Array.Empty<string>());
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(r.Output) && File.Exists(result) ? File.ReadAllText(result) : r.Output);
                if (doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                    return new(true, false, "Added a Windows firewall allow rule for the LM's UDP ports (Private and Domain profiles).", Array.Empty<string>());
                var err = doc.RootElement.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array
                    ? string.Join(" ", errs.EnumerateArray().Select(x => x.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)))
                    : "";
                return new(false, false, string.IsNullOrWhiteSpace(err) ? "Couldn't apply the firewall change." : "Couldn't apply the firewall change: " + err, Array.Empty<string>());
            }
            catch (JsonException) { return new(false, false, "Couldn't apply the firewall change.", Array.Empty<string>()); }
        }
        if (OperatingSystem.IsLinux())
        {
            var cmds = LinuxFirewall.PkexecCommands(new LinuxFirewallHint(true, plan.FirewallCommands.Count > 0 ? "ufw" : null, plan.FirewallCommands, ""));
            if (cmds.Count == 0) return new(true, false, "No firewall change was needed.", Array.Empty<string>());
            foreach (var line in cmds)
            {
                var parts = SplitCommand(line);
                if (parts.Count == 0) continue;
                var r = await rt.AutoNetwork.Run(parts[0], parts.Skip(1).ToList(), TimeSpan.FromMinutes(2), ct);
                if (r.ExitCode != 0)
                    return new(false, r.ExitCode == 126 || r.ExitCode == 127 || (r.Stderr ?? "").Contains("dismissed", StringComparison.OrdinalIgnoreCase),
                        "Couldn't apply the firewall change: " + (string.IsNullOrWhiteSpace(r.Stderr) ? r.Stdout : r.Stderr).Trim(), Array.Empty<string>());
            }
            return new(true, false, "Opened the LM's UDP ports in this PC's firewall.", Array.Empty<string>());
        }
        return new(false, false, "Firewall apply is only supported on Windows and Linux.", Array.Empty<string>());
    }

    static List<string> SplitCommand(string line)
    {
        var r = new List<string>();
        var cur = new StringBuilder();
        var q = false;
        foreach (var ch in line.Trim())
        {
            if (ch == '\'') { q = !q; continue; }
            if (!q && char.IsWhiteSpace(ch)) { if (cur.Length > 0) { r.Add(cur.ToString()); cur.Clear(); } continue; }
            cur.Append(ch);
        }
        if (cur.Length > 0) r.Add(cur.ToString());
        return r;
    }

    static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }

    public sealed record AutoAddressResult(string State, string? Message, bool QuickStartFix);

    /// <summary>Every adapter name and description on this PC, for clearing a copied install's VPN / virtual adapter names.</summary>
    public static IReadOnlyCollection<string> AdapterNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!string.IsNullOrWhiteSpace(n.Name)) names.Add(n.Name);
                if (!string.IsNullOrWhiteSpace(n.Description)) names.Add(n.Description);
            }
        }
        catch { }
        return names;
    }

    /// <summary>
    /// [2026-12-02 item 1] Add folder writes the new folder's addresses so a copied install never keeps a leftover LM or
    /// cab address (config.ini, lmnfig.ini and SnowLauncher.ini together, backed up first). Only for the built-in
    /// stand-in LM in its usual one-LM mode; Official / Lite / Custom / Relay and one-LM-per-cab are left as they are.
    /// Never throws: the outcome is one plain line for the page (and Quick start as the Fix when it can't finish here).
    /// </summary>
    public static AutoAddressResult AutoAddresses(ClientRuntime rt, GameFolderEntry added, IReadOnlyList<LmLanCandidate>? adapters = null,
        IReadOnlyCollection<string>? adapterNames = null)
    {
        try
        {
            var lm = rt.Settings.Lm;
            if (lm.Mode != LmMode.Local || lm.OneLmPerCab) return new("skipped", null, false);
            // [2026-12-04] another LM or relay is up: leave this folder's addresses as they are
            if (rt.AutoNetwork.ForeignLm() is { } foreign) return new("skipped", foreign, true);
            adapters ??= rt.AutoNetwork.PlanningAdapters();
            var mine = GameFolderDetect.ReadFolder(added.Path, true, added.Name);
            var others = rt.Games.List().Where(e => e.Id != added.Id)
                .Select(e => { try { return GameFolderDetect.ReadFolder(e.Path, true, e.Name); } catch { return null; } })
                .Where(x => x is not null).Select(x => x!).ToList();
            var port = rt.Server?.Context.GameListen?.IPEndPoint?.Port ?? 28080;
            var plan = FolderAutoAddress.Plan(mine, others, adapters, lm.LanIp, port);
            if (!plan.Write) return new("needs_quick_start", plan.Note, true);
            var pv = rt.Games.Preview(added.Id, new GameFolderEdit
            {
                Terminal = plan.Seat, PcbIp = plan.PcbIp, LmIp = plan.LmIp, Server = plan.Server, ServerAlsoLm = true,
                AlsoSnowLauncher = true, SnowForceAddresses = true, ClearStaleInterfaces = adapterNames ?? AdapterNames(),
            });
            if (pv.Rows.Count > 0)
            {
                var r = rt.Games.Apply(pv.Id);
                if (!r.Ok) return new("error", r.Message, true);
            }
            if (plan.SetLmAddress)
            {
                lm.LanIp = plan.LmIp;
                rt.Settings.Save(rt.Config.DataDir);
                var cabsUp = 0; try { cabsUp = rt.Parity.Cabs.RunningCount(); } catch { }
                if (cabsUp == 0) _ = Task.Run(() => rt.Lm.ApplyAsync(rt.Settings.Lm));
            }
            if (SingleIpShare.NeedsHookKey() && (plan.Mode == LmNetworkMode.SingleIp || SharesAddress(plan.PcbIp, plan.LmIp)))
            {
                try { SetHookKey(rt, added.Path, true); }
                catch (GameFolderException ex) { rt.Log.Warn("gamefolders", added.Name + ": " + SingleIpShare.HookKey + ": " + ex.Message); }
            }
            rt.Log.Info("gamefolders", $"{added.Name}: addresses set for {LmQuickStart.Label(plan.Mode)}.");
            RememberFallback(rt, others.Count == 0 && plan.Mode == LmNetworkMode.ThisPcOnly && !adapters.Any(LmLanPick.Usable));
            return new("ok", plan.Mode == LmNetworkMode.SingleIp
                ? "This cab and the stand-in LM use this PC's network address."
                : plan.Mode == LmNetworkMode.Lan
                ? "This cab is set up to play with the other cabinets on your network."
                : others.Count == 0 && !adapters.Any(LmLanPick.Usable) ? AutoNetwork.NoNetworkFallback
                : "This cab is set up to play on this computer.", false);
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
        {
            return new("error", "Couldn't set this cab's addresses: " + ex.Message, true);
        }
    }


    /// <summary>[2026-12-03] Each cab's address dropdown (by folder name): this PC's addresses, local-only ones, the stand-in LM's address.</summary>
    public static Dictionary<string, IReadOnlyList<KnownIp>> KnownIpsByCab(ClientRuntime rt, IReadOnlyList<GameFolderState> cabs, string? lmBound)
    {
        var adapters = rt.AutoNetwork.PlanningAdapters();
        var lm = LmLanPick.ParseV4(lmBound) is not null ? lmBound : cabs.Select(c => c.LmIp).FirstOrDefault(x => LmLanPick.ParseV4(x) is not null);
        return cabs.ToDictionary(c => c.Name, c => KnownCabIps.Build(adapters, lm, c.PcbIp, cabs.Where(o => o.Name != c.Name).Select(o => o.PcbIp ?? "")));
    }

    /// <summary>One built-in LM, one listed cab: the LM address is shared state, so a new cab address in the edit also sets the LM address (the same one on this PC's
    /// network, 127.0.0.2 on loopback). Nothing else is touched; several cabs keep their own addresses. Returns true when it added the LM address.</summary>
    public static bool SyncLmWithCabEdit(ClientRuntime rt, string folder, GameFolderEdit edit)
    {
        if (string.IsNullOrWhiteSpace(edit.PcbIp) || !string.IsNullOrWhiteSpace(edit.LmIp)) return false;
        if (!SingleCabLocalLm(rt)) return false;
        var pcb = LmLanPick.ParseV4(edit.PcbIp);
        if (pcb is null) return false;
        edit.LmIp = IPAddress.IsLoopback(pcb) && pcb.ToString() != LmQuickStart.LoopbackLm ? LmQuickStart.LoopbackLm : pcb.ToString();
        edit.SnowForceAddresses = true;
        return true;
    }

    static bool SingleCabLocalLm(ClientRuntime rt)
    {
        var lm = rt.Settings.Lm;
        return lm.Mode == LmMode.Local && !lm.OneLmPerCab && rt.Games.List().Count == 1;
    }

    /// <summary>After a cab's addresses were saved: with one cab and the built-in LM, the LM follows the cab's LM address (Auto on this PC's network, the loopback
    /// address on loopback), shared-IP reuse is on when they share a LAN address, and the LM restarts onto it when no cab is running. Never throws.</summary>
    public static void SyncLmAfterApply(ClientRuntime rt)
    {
        try
        {
            if (!SingleCabLocalLm(rt)) return;
            var e = rt.Games.List()[0];
            var st = rt.Games.State(e.Name);
            var lmIp = LmLanPick.ParseV4(st.LmIp);
            if (lmIp is null) return;
            var pcb = LmLanPick.ParseV4(st.PcbIp);
            var loop = IPAddress.IsLoopback(lmIp);
            var want = loop ? lmIp.ToString() : LmLanPick.Auto;
            var settings = rt.Settings.Lm;
            if (!string.Equals(settings.LanIp, want, StringComparison.OrdinalIgnoreCase))
            {
                settings.LanIp = want;
                rt.Settings.Save(rt.Config.DataDir);
                var cabsUp = 0; try { cabsUp = rt.Parity.Cabs.RunningCount(); } catch { }
                if (cabsUp == 0) _ = Task.Run(() => rt.Lm.ApplyAsync(rt.Settings.Lm));
            }
            if (pcb is not null && pcb.Equals(lmIp) && !loop && SingleIpShare.NeedsHookKey())
            {
                try { SetHookKey(rt, e.Path, true); }
                catch (GameFolderException ex) { rt.Log.Warn("gamefolders", e.Name + ": " + SingleIpShare.HookKey + ": " + ex.Message); }
            }
            RememberFallback(rt, false);
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { }
    }

    /// <summary>[2026-12-03] For the one listed cab that shares this PC's address with the stand-in LM: on Linux, makes sure the hook key
    /// LmDiscoveryAltPort is set (backed up first). Windows needs nothing. No-op with several cabs or when they don't share an address.
    /// Never touches adapters or addresses, and never asks for admin.</summary>
    public static void EnsureSingleIpHook(ClientRuntime rt)
    {
        if (!SingleIpShare.NeedsHookKey()) return;
        try
        {
            var ready = new List<GameFolderEntry>();
            foreach (var e in PlayFolders(rt))
            {
                try
                {
                    var s = rt.Games.State(e.Name);
                    if (s.Exists && s.LooksLikeGame) ready.Add(e);
                }
                catch (GameFolderException) { }
            }
            if (ready.Count != 1) return;
            var e0 = ready[0];
            var st = rt.Games.State(e0.Name);
            if (!SharesAddress(st.PcbIp, st.LmIp) || HookKeyOn(rt, e0.Path)) return;
            SetHookKey(rt, e0.Path, true);
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
        {
            rt.Log.Warn("network", "Couldn't set " + SingleIpShare.HookKey + ": " + OneLine(ex.Message));
        }
    }

    /// <summary>[2026-12-03] The folders ticked to launch with Play. Single IP, the LM start, the health check, Fix and the automatic
    /// network run count only these; an unticked folder is never counted and never rewritten. With nothing ticked, none count.</summary>
    public static IReadOnlyList<GameFolderEntry> PlayFolders(ClientRuntime rt) => rt.Games.List().Where(e => e.LaunchWithPlay).ToList();

    /// <summary>One cab and the LM on the same address of this PC's network (not loopback).</summary>
    public static bool SharesAddress(string? pcbIp, string? lmIp)
    {
        var p = LmLanPick.ParseV4(pcbIp); var l = LmLanPick.ParseV4(lmIp);
        return p is not null && l is not null && p.Equals(l) && !IPAddress.IsLoopback(p);
    }

    static bool HookKeyOn(ClientRuntime rt, string folder)
    {
        try { return SingleIpShare.HookKeyOn(rt.Hooks.Read(folder).Settings.FirstOrDefault(x => x.Key == SingleIpShare.HookKey)?.Value); }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Writes LmDiscoveryAltPort (49001 on, 0 off) in the cab's xinput-hook.ini. Backs it up first; a no-op when already right.</summary>
    static string SetHookKey(ClientRuntime rt, string folder, bool on) =>
        rt.Hooks.SetValue(folder, SingleIpShare.HookKey, on ? SingleIpShare.AltPort.ToString(System.Globalization.CultureInfo.InvariantCulture) : "0");

    static string OneLine(string? m)
    {
        var t = (m ?? "").Replace("\r", " ").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return t.Length > 0 ? t : "Something went wrong.";
    }
}
