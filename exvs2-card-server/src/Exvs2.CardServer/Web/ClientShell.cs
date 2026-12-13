using System.Text.Json;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-01 web-UI-only Client] What the old desktop window showed and did, for the web UI's Home page: one read
/// (status lights, versions, master list, Play state, startup options, every cab row with its seat) and the few actions
/// that had no web route yet (LM IP, open this page in the default browser, the built-in window's marker cookie).
/// Everything here is for the operator on this PC only (loopback), like the window it replaces; writes also need the
/// same-origin check. Play / Stop / seat / Start with Play / Arrange / Restart / Port keep their existing routes.
/// No server address is built in: every name and URL comes from the user's own settings and master list.
/// </summary>
public static class ClientShell
{
    private static bool SafeIntegrityBad(ClientRuntime rt, GameFolderEntry g)
    {
        try { return rt.Parity.IntegrityLine(g) is not null; } catch (Exception) { return false; }
    }

    private static string? SafeCardLine(ClientRuntime rt, GameFolderEntry g, bool running)
    {
        try { return rt.Parity.CardLine(g, running); } catch (Exception) { return null; }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    private static IResult Ok(object o) => Results.Json(o, Json);
    private static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }

    /// <summary>The cookie the built-in window's first page load sets (its own web view or app-window profile only; never the user's default browser).</summary>
    public const string ShellCookie = "exvs2-shell";
    /// <summary>The page the Client opens at start and from the tray.</summary>
    public const string HomePath = "/home";

    public sealed class PathBody { public string? Path { get; set; } }
    public sealed class LmIpBody { public string? Value { get; set; } }

    /// <summary>A path on this web UI ("/cabs?cab=x#y"), or null for anything else (another host, "//host", "\\", control characters).</summary>
    public static string? SafeLocalPath(string? p)
    {
        if (string.IsNullOrEmpty(p) || p.Length > 2048 || p[0] != '/') return null;
        if (p.Length > 1 && (p[1] == '/' || p[1] == '\\')) return null;
        if (p.Any(c => char.IsControl(c) || c == '\\')) return null;
        return p;
    }

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        void Op(HttpContext h)
        {
            if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password.");
            if (!WebSecurity.Loopback(h)) throw new ApiException(403, "this_pc_only", "Only on the PC running the Client.");
        }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }

        app.MapGet("/home.js", () => ClientWeb.Static(ClientWeb.Asset("home.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/home-layout.js", () => ClientWeb.Static(ClientWeb.Asset("home-layout.js"), "text/javascript; charset=utf-8"));   // [2026-12-13 Home facelift]
        app.MapGet("/home.css", () => ClientWeb.Static(ClientWeb.Asset("home.css"), "text/css; charset=utf-8"));

        // The built-in window opens its first page through here: a session cookie in its own web view profile tells the
        // pages to show Back / Reload / Open in browser. A normal browser never gets it (it never loads this URL).
        app.MapGet("/client/shell", (HttpContext h, string? to) =>
        {
            var dest = SafeLocalPath(to) ?? HomePath;
            if (!WebSecurity.Loopback(h)) return Results.Redirect(dest);
            h.Response.Cookies.Append(ShellCookie, "1", new CookieOptions { Path = "/", SameSite = SameSiteMode.Strict, HttpOnly = false, IsEssential = true });
            return Results.Redirect(dest);
        });

        app.MapGet("/api/op/client/home", (HttpContext h) => { Op(h); return Ok(Home(rt)); });

        app.MapPost("/api/op/client/open-browser", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<PathBody>(h);
            var path = SafeLocalPath(b.Path) ?? "";
            if (path == "/") path = "";
            rt.OpenWebInBrowser(path);
            return Ok(new { ok = true });
        });

        // LM IP (the old window's "LM IP…"): Auto, one of this PC's addresses, or a typed Custom IP (valid IPv4). Saving re-applies the LM.
        app.MapGet("/api/op/client/lm-ip", (HttpContext h) => { Op(h); return Ok(LmIpView(rt)); });
        app.MapPost("/api/op/client/lm-ip", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<LmIpBody>(h);
            var v = (b.Value ?? "").Trim();
            if (LmLanPick.IsAuto(v)) v = LmLanPick.Auto;
            else if (GameOptions.IsIPv4(v) && LmLanPick.ParseV4(v) is { } ip) v = ip.ToString();
            else throw new ApiException(400, "lm_ip", "That isn't a valid address, like 192.168.1.69.");
            if (v != LmLanPick.Auto && LmLanPick.ClashWarning(rt.Settings.Lm.Mode, rt.FolderLanHints(), v) is { } clash)
                throw new ApiException(400, "lm_ip", clash);
            rt.Settings.Lm.LanIp = v;
            try { rt.Settings.Save(rt.Config.DataDir); }
            catch (IOException ex) { throw new ApiException(409, "io", "The setting couldn't be saved: " + ex.Message); }
            rt.Log.Info("settings", v == LmLanPick.Auto ? "LM IP set to Auto." : $"LM IP set to {v}.");
            await rt.Lm.ApplyAsync(rt.Settings.Lm);
            rt.NotifyChanged();
            return Ok(LmIpView(rt));
        });
    }

    public sealed record LmIpChoice(string Value, string Label, bool Virtual, string? UsedBy = null, string? Warn = null);

    public static List<LmIpChoice> LmIpChoices(ClientRuntime rt)
    {
        var list = new List<LmIpChoice> { new(LmLanPick.Auto, "Auto (on the cabs' network; skips VPN adapters)", false) };
        try
        {
            var folders = rt.FolderLanHints();
            var mode = rt.Settings.Lm.Mode;
            // [2026-12-04] A cab's own address is listed (labelled "used by Cab 1"), not hidden. A one-line warning
            // is included only when picking it would actually clash (Official/Lite/Custom, or more than one ticked cab on it).
            foreach (var c in rt.AutoNetwork.Adapters().Where(LmLanPick.Usable).GroupBy(c => c.Address.ToString()).Select(g => g.First()).OrderBy(LmLanPick.IsVirtual))
            {
                var ip = c.Address.ToString();
                var used = LmLanPick.UsedByLabel(folders, ip);
                var virt = LmLanPick.IsVirtual(c);
                var tail = (virt ? ", VPN/virtual" : "") + (used is null ? "" : " · " + used);
                list.Add(new(ip, $"{ip} ({c.Interface}{tail})", virt, used, LmLanPick.ClashWarning(mode, folders, ip)));
            }
        }
        catch (Exception) { }
        // A saved address that isn't in this list is shown as Custom IP… in the web UI (LmIpView.current).
        return list;
    }

    private static string Current(ClientRuntime rt) => LmLanPick.IsAuto(rt.Settings.Lm.LanIp) ? LmLanPick.Auto : rt.Settings.Lm.LanIp!.Trim();

    private static object LmIpView(ClientRuntime rt) => new { current = Current(rt), bound = rt.Lm.Status().LanIp, choices = LmIpChoices(rt) };

    /// <summary>[2026-11-22] Setup not finished, or finished but this PC has no game folder any more.</summary>
    public static bool SetupNeeded(ClientRuntime rt)
    {
        if (!rt.Settings.SetupComplete) return true;
        try { return rt.Games.List().Count == 0; } catch (Exception) { return false; }
    }

    /// <summary>Running cab exe paths (null = a cab whose path can't be read), read once per call and shared by every row.</summary>
    private static List<string?> SafeRunning()
    {
        try { return ExactExeRunningCheck.RunningPaths(ExactExeRunningCheck.CabExe).ToList(); }
        catch (Exception) { return new(); }
    }

    /// <summary>Everything the Home page shows, gathered in one pass (one process scan for every cab row).</summary>
    public static object Home(ClientRuntime rt)
    {
        var lm = rt.Lm.Status();
        List<string>? mismatch = null;
        if (lm.LanIp is { } bound) { try { mismatch = ClientCabIpRepair.Mismatch(rt, bound); } catch (Exception) { } }
        string game; bool gamePlaceholder;
        try { game = rt.Parity.GameVersion(); gamePlaceholder = rt.Parity.GameVersionIsPlaceholder; } catch (Exception) { game = GameVersion.Placeholder; gamePlaceholder = true; }
        string play;
        try { play = rt.Parity.PlayState(); } catch (Exception) { play = "idle"; }
        string? noCard = null;
        try { noCard = NoCardWarning.Message(rt.NoCardCabs()); } catch (Exception) { }
        var mm = rt.Matchmaker.Last;
        var noDefault = MatchmakingCarryover.IsEmptyOrStarterUrl(rt.Config.Config.Matchmaking.MatchUrl);
        var mc = rt.MasterCounts;
        var (canArrange, arrangeHelp) = rt.Parity.Arrange.WindowButton();
        var last = rt.Parity.Arrange.Last;
        var up = rt.Updater?.Status;
        var ready = up is { State: Exvs2.CardServer.Local.Update.UpdateState.Ready, Available: not null };

        var cabs = new List<object>();
        IReadOnlyList<GameFolderEntry> games;
        try { games = rt.Games.List(); } catch (Exception) { games = Array.Empty<GameFolderEntry>(); }
        var running = games.Count > 0 ? SafeRunning() : new();
        // [2026-12-07] SHA-256 found vs approved for each failing file, also shown under the Home cab row
        var hashesById = new Dictionary<string, IReadOnlyList<IntegrityHashLine>>(StringComparer.OrdinalIgnoreCase);
        try { foreach (var c in rt.Parity.IntegrityView().Cabs) hashesById[c.Id] = c.Hashes; } catch (Exception) { }
        foreach (var g in games)
        {
            SeatCheck? k = null; string? err = null;
            try { k = rt.SeatChange.Check(g.Name, null); } catch (Exception ex) { err = ex.Message; }
            var exe = CabLauncher.ExeIn(g.Path);
            var exists = false;
            try { exists = File.Exists(exe); } catch (Exception) { }
            // same rule as ExactExeRunningCheck.Running: this exact exe, or a cab whose path can't be told (counts as running)
            var on = exists && running.Any(p => p is null || ExactExeRunningCheck.SameExe(p, exe));
            var stop = rt.SeatChange.StopStatus(g.Name);
            string title;
            try { title = ClientCardSwitch.CabDisplayName(rt, g.Id, g.Name); } catch (Exception) { title = g.Name; }
            cabs.Add(new
            {
                id = g.Id, name = g.Name, title, running = on, exeExists = exists, launchWithPlay = g.LaunchWithPlay,
                stopping = stop is not null && DateTimeOffset.Now - stop.Since < TimeSpan.FromSeconds(30) ? stop.Phase : null,
                seat = k?.CurrentSeat, taken = k?.TakenSeats ?? Array.Empty<int>(), error = err,
                settings = "/cabs?cab=" + Uri.EscapeDataString(g.Id),
                // [2026-12-05] one plain line about this cab's card (refusal, a card the game can't read, or none read yet)
                cardLine = SafeCardLine(rt, g, on),
                // [2026-12-06 integrity gate] true when that line is the red "online play is off" one
                cardLineBad = SafeIntegrityBad(rt, g),
                // [2026-12-07] SHA-256 found vs approved, for each failing file of this cab (shown under the row)
                integrityHashes = hashesById.TryGetValue(g.Id, out var hashes) ? hashes : Array.Empty<IntegrityHashLine>(),
                // [2026-12-06] swap/restore a supported bngrw.dll already on this PC (null when neither applies)
                cardReader = ClientCardReader.ViewOf(rt, g, on),
                hookCard = rt.Games.HookCard.On(g.Id),
                autoTap = rt.Games.AutoTap.On(g.Id),
                // [2026-12-05] a closed cab whose Server= is on this PC but on a port the Client doesn't open (the row adds a Fix button)
                portLine = !on && rt.Parity.StalePort(g) ? CabMatchBook.StalePortLine : null,
            });
        }

        return new
        {
            name = rt.Settings.Name,
            versions = new { client = Exvs2.CardServer.Core.BuildInfo.Display, game, gamePlaceholder, matchmaker = mm.Version },
            cardServer = new { running = rt.Started, url = rt.WebUrl.Replace("http://", "") },
            lm = new { mode = lm.Mode, state = lm.State, message = lm.Message, seats = lm.Seats.Select(s => s.Label), cabs = lm.Cabs, lanIp = lm.LanIp, mismatch },
            matchmaking = new { state = noDefault ? MatchState.NotSet : mm.State, label = rt.Config.Config.Matchmaking.Label, counts = ServerCounts.Counts(mm), message = noDefault || mm.State == MatchState.NotSet ? MatchmakingCarryover.NoDefaultServer : mm.Message, version = mm.Version },
            master = new
            {
                configured = mc.Configured, refreshSeconds = ServerCounts.RefreshSeconds,
                message = mc.Lines.Count == 0 && mc.Configured ? (mc.Message is { Length: > 0 } m ? m : "Loading the master list…") : mc.Message,
                lines = mc.Lines.Select(l => new { name = l.Name, region = l.Region, current = l.Current, state = l.Status.State, counts = ServerCounts.Counts(l.Status) }),
            },
            play, setupNeeded = SetupNeeded(rt), noCard, restartNeeded = rt.Settings.RestartNeeded,
            update = ready ? new { available = up!.Available, prerelease = up.Prerelease, auto = rt.Settings.Update.Mode == Exvs2.CardServer.Local.Update.UpdateMode.Auto } : null,
            arrange = new { enabled = canArrange, help = arrangeHelp, last = last is null ? null : new { at = last.At, lines = Exvs2.CardServer.Local.Arrange.CabArranger.Lines(last) } },
            options = new
            {
                openWebOnStart = rt.Settings.OpenWebOnStart, startLmOnStart = rt.Settings.StartLmOnStart,
                webUiMode = rt.Settings.WebUiMode, webWindow = rt.WebWindowAvailable, closeToTray = rt.Settings.CloseToTray,
            },
            cabs,
            // [2026-12-13 Home facelift] the Customize layout (cards, order, columns)
            layout = rt.Settings.HomeLayout,
        };
    }
}
