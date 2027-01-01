using System.Reflection;
using System.Text.Json;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Web;

/// <summary>Web UI routes on the game listener (docs/spec/WEBUI.md). Pages are embedded files; the API is JSON under /api.</summary>
public static class ClientWeb
{
    private static readonly string[] Pages = { "index", "home", "setup", "settings", "patches", "updates", "card", "logs", "anim-preview" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    /// <summary>[2026-11-22] Settings sub-tabs (deep links are /settings/&lt;tab&gt; or /settings#&lt;tab&gt;).</summary>
    public static readonly string[] SettingsTabs =
    {
        "server", "language", "port", "matchmaking", "room", "lm", "event", "pc", "backups", "export", "password", "security", "images", "import",
        "controls", "hook", "updates", "log",
    };

    /// <summary>Old page paths that are Settings sub-tabs now.</summary>
    public static readonly IReadOnlyDictionary<string, string> MovedPages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["/binds"] = "controls", ["/controls"] = "controls",
        ["/patches"] = "hook", ["/updates"] = "updates", ["/logs"] = "log", ["/log"] = "log",
    };

    public static string? SettingsTabFor(string? path) =>
        path is not null && MovedPages.TryGetValue(path.TrimEnd('/') is { Length: > 0 } p ? p : path, out var t) ? t : null;

    /// <summary>Only a top-level browser navigation is redirected: not the Settings frame, not ?embed=1, not fetches.</summary>
    public static bool WantsRedirect(HttpRequest r)
    {
        if (r.Query.ContainsKey("embed")) return false;
        var dest = r.Headers["Sec-Fetch-Dest"].ToString();
        if (dest.Length > 0) return string.Equals(dest, "document", StringComparison.OrdinalIgnoreCase);
        return r.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>[2026-12-06 perf] The embedded files never change while the Client runs, so each is read (and each page's links
    /// versioned) once and kept: every page load asked for about 40 of them, each copied out of the program again.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]?> AssetCache = new(StringComparer.Ordinal);

    public static byte[]? Asset(string name) => AssetCache.GetOrAdd(name, ReadAsset);

    /// <summary>[2026-12-06 perf] One of the web UI's own files (not a page): tagged and revalidated instead of re-sent, see <see cref="StaticAssetResult"/>.</summary>
    public static IResult Static(byte[]? bytes, string contentType) => bytes is null ? Results.NotFound() : new StaticAssetResult(bytes, contentType);

    private static byte[]? ReadAsset(string name)
    {
        var res = "Exvs2.CardServer.Web.wwwroot." + name;
        using var s = typeof(ClientWeb).Assembly.GetManifestResourceStream(res);
        if (s is null) return null;
        using var ms = new MemoryStream(); s.CopyTo(ms);
        return name.EndsWith(".html", StringComparison.Ordinal) ? VersionAssetLinks(ms.ToArray()) : ms.ToArray();
    }

    /// <summary>Cache-busting: every page links its own scripts and styles as <c>/app.js?v=&lt;build&gt;</c>, so a browser
    /// that kept an older build's app.js (seen 2026-11-19: "Add folder does nothing" until the cache was cleared) loads the
    /// new one after an update. Responses are also sent with <c>Cache-Control: no-store</c>.</summary>
    public static readonly string AssetVersion = Uri.EscapeDataString(Exvs2.CardServer.Core.BuildInfo.Display);
    private static readonly System.Text.RegularExpressions.Regex AssetLink =
        new(@"(src|href)=""(/[A-Za-z0-9_-]+\.(?:js|css))""", System.Text.RegularExpressions.RegexOptions.Compiled);
    public static byte[] VersionAssetLinks(byte[] html) =>
        System.Text.Encoding.UTF8.GetBytes(AssetLink.Replace(System.Text.Encoding.UTF8.GetString(html), m => $"{m.Groups[1].Value}=\"{m.Groups[2].Value}?v={AssetVersion}\""));

    /// <summary>How long an /api/status answer is reused (0 = never). Tests that change state behind the web UI's back set it.</summary>
    public static TimeSpan StatusCacheFor { get; set; } = TimeSpan.FromSeconds(1);

    private const long MaxTablesFile = 4L << 20;   // the real file is about 30 KB
    private static IResult Ok(object o) => Results.Json(o, Json);
    public sealed class PortBody { public int Port { get; set; } public List<string>? Folders { get; set; } public bool Confirm { get; set; } }
    private static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }

    /// <summary>[2026-12-16] The ban notice for /api/status, or null. A signed-in card is remembered so the next check includes it.</summary>
    static object? ModerationBody(ClientRuntime rt, WebSecurity sec, HttpContext h)
    {
        try
        {
            if (sec.Owner(h) is long id && rt.Server?.Context.Cards.FindById(id) is { PilotId: > 0 } card)
                rt.Moderation.NotePilot(card.PilotId);
        }
        catch (Exception) { }
        var view = rt.Moderation.View();
        if (view is not { Blocked: true }) return null;
        return new
        {
            blocked = true,
            lines = view.Lines.Select(l => new { text = l.Text, error = l.Error, reason = l.Reason, until = l.Until, scope = l.Scope, kind = l.Kind }),
        };
    }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        // [2026-11-20] Disruptive actions while cabs are running or connected need {"confirm":true}; without it the
        // answer is 409 "confirm" with what would happen, and the page asks the operator first.
        static async Task NeedConfirm(HttpContext h, string? why)
        {
            if (why is null) return;
            bool ok = false;
            try
            {
                if (h.Request.ContentLength is not 0)
                {
                    using var doc = await JsonDocument.ParseAsync(h.Request.Body, cancellationToken: h.RequestAborted);
                    ok = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("confirm", out var c) && c.ValueKind == JsonValueKind.True;
                }
            }
            catch (JsonException) { }
            if (!ok) throw new ApiException(409, "confirm", why);
        }
        string? LmConfirm(string action)
        {
            var n = rt.Lm.Status().Cabs;
            return n > 0 ? $"{action} {n} cab(s) are connected to the LM: they drop out of any lobby or match and must be restarted to join again." : null;
        }
        void Op(HttpContext h) { if (!rt.Security.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }

        // Security headers on every web response.
        app.Use(async (h, next) =>
        {
            if (ServerHost.IsWebRequest(h.Request))
            {
                // [2026-11-27 plan §9.2] another device must use an address or a LAN name, never a re-pointed public domain
                if (h.Connection.RemoteIpAddress is { } rip && !System.Net.IPAddress.IsLoopback(rip.IsIPv4MappedToIPv6 ? rip.MapToIPv4() : rip) && !WebSecurity.HostOk(h)) { h.Response.StatusCode = 421; await h.Response.WriteAsync("Open this page by the PC's address or name."); return; }
                if (h.Connection.RemoteIpAddress is { } local && System.Net.IPAddress.IsLoopback(local.IsIPv4MappedToIPv6 ? local.MapToIPv4() : local) && !WebSecurity.HostOk(h) && h.Request.Path.StartsWithSegments("/api/op")) { h.Response.StatusCode = 403; await h.Response.WriteAsync("Operator only: use this PC, or sign in with the operator password."); return; }
                WebSecurity.EnsureCsrfCookie(h);
                h.Response.Headers["X-Content-Type-Options"] = "nosniff";
                // [2026-11-22] A page opened as a Settings sub-tab (?embed=1) may be framed by this same web UI only.
                var embed = h.Request.Query.ContainsKey("embed");
                h.Response.Headers["X-Frame-Options"] = embed ? "SAMEORIGIN" : "DENY";
                h.Response.Headers["Referrer-Policy"] = "no-referrer";
                h.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
                h.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
                h.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
                h.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; frame-ancestors " + (embed ? "'self'" : "'none'");
                h.Response.Headers["Cache-Control"] = "no-store";
            }
            await next(h);
        });

        // [2026-11-22] Game folders, Controls, Hook settings, Updates and Log are Settings sub-tabs now (Cabs stays its own page). A browser
        // navigating to the old page goes to /settings/<tab> (query and #hash kept); the Settings page embeds the old page
        // in a frame (Sec-Fetch-Dest: iframe, or ?embed=1), which is not redirected. Scripts and tests still get the page.
        app.Use(async (h, next) =>
        {
            if (HttpMethods.IsGet(h.Request.Method))
            {
                var path = h.Request.Path.Value ?? "";
                var q = h.Request.QueryString.HasValue ? h.Request.QueryString.Value : "";
                // [2026-12-04] Status was retired: / serves Home (same page as /home). /index redirects there.
                // Exe patches goes to Hook settings.
                if (path is "" or "/")
                {
                    if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) { h.Response.Redirect("/setup" + q); return; }
                    // Fall through to serve home.html at /.
                }
                else if (path.Equals("/index", StringComparison.OrdinalIgnoreCase))
                {
                    if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) { h.Response.Redirect("/setup" + q); return; }
                    h.Response.Redirect("/home" + q);
                    return;
                }
                // [2026-12-08] The Server browser is the Server tab of Players. The browser keeps an old link's #hash
                // (#master, #connection) across the redirect; ?from=servers opens the Server tab when there is none.
                if (path.Equals("/servers", StringComparison.OrdinalIgnoreCase) || path.Equals("/servers/", StringComparison.OrdinalIgnoreCase))
                {
                    h.Response.Redirect("/players?from=servers");
                    return;
                }
                // [2026-12-13 facelift] Game folders was the same list as Cabs: /games and /settings/games open Cabs now
                if (path.TrimEnd('/').Equals("/games", StringComparison.OrdinalIgnoreCase) || path.TrimEnd('/').Equals("/settings/games", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/games.html", StringComparison.OrdinalIgnoreCase))
                {
                    h.Response.Redirect("/cabs" + q);
                    return;
                }
                if (path.Equals("/patches", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/settings/patches", StringComparison.OrdinalIgnoreCase))
                {
                    h.Response.Redirect("/settings/hook" + q);
                    return;
                }
                if (WantsRedirect(h.Request) && SettingsTabFor(path) is { } tab)
                {
                    h.Response.Redirect("/settings/" + tab + q);
                    return;
                }
            }
            await next(h);
        });
        app.MapGet("/settings/{tab}", (HttpContext h, string tab) =>
        {
            if (string.Equals(tab, "patches", StringComparison.OrdinalIgnoreCase)) return Results.Redirect("/settings/hook");
            if (!SettingsTabs.Contains(tab)) return Results.Redirect("/settings");
            if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) return Results.Redirect("/setup");
            return Results.Bytes(Asset("settings.html")!, "text/html; charset=utf-8");
        });
        app.MapGet("/settings-tabs.js", () => ClientWeb.Static(Asset("settings-tabs.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/settings-search.js", () => ClientWeb.Static(Asset("settings-search.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/cabs-find.js", () => ClientWeb.Static(Asset("cabs-find.js"), "text/javascript; charset=utf-8"));   // [2026-12-13] lands a Settings search result on the Cabs page

        // ---- pages ----
        app.MapGet("/{page?}", (HttpContext h, string? page) =>
        {
            // [2026-12-04] / is Home (Status was retired). /index is redirected above.
            page = string.IsNullOrEmpty(page) || page == "index" ? "home" : page;
            // [2026-11-22] anim.css / anim.js belong to the standalone /anim-preview page (UI animation preview, no API use).
            if (page is "app.css" or "app.js" or "icons.svg" or "theme.js" or "anim.css" or "anim.js" or "skins.css" or "skins.js" or "motion.css" or "motion.js")
            {
                // [2026-11-22] icons.svg isn't shipped (any more): a missing asset is a 404, not a 500 from Bytes(null)
                var bytes = Asset(page);
                if (bytes is null) return Results.NotFound();
                return Static(bytes, page.EndsWith(".css") ? "text/css; charset=utf-8" : page.EndsWith(".js") ? "text/javascript; charset=utf-8" : "image/svg+xml");
            }
            // [2026-11-22] Matching original EX favicon; browsers ask for it even without a link tag.
            if (page == "favicon.ico") return ClientWeb.Asset("favicon.ico") is { } ico ? Static(ico, "image/x-icon") : Results.NoContent();
            // [2026-11-23] The Windows Client's own icon (src/Exvs2.Client/client.ico): the VS Mobile look's top-left logo.
            if (page == "exvs2-icon.png") return ClientWeb.Asset("exvs2-icon.png") is { } png ? Static(png, "image/png") : Results.NotFound();
            if (!Pages.Contains(page)) return Results.NotFound();
            if (page == "setup" && !sec.Operator(h)) return Results.StatusCode(403);
            // First run: a page load from this PC goes to setup until it is finished or skipped.
            if (!rt.Settings.SetupComplete && page != "setup" && WebSecurity.Loopback(h)) return Results.Redirect("/setup");
            return Results.Bytes(Asset(page + ".html")!, "text/html; charset=utf-8");
        });

        // [2026-11-21] Setup wizard: /setup/3 or /setup/match is the same page on that step (browser Back/Forward work).
        app.MapGet("/setup/{step}", (HttpContext h, string step) =>
        {
            if (!sec.Operator(h)) return Results.StatusCode(403);
            if (SetupWizard.Resolve(step) is null) return Results.Redirect("/setup");
            return Results.Bytes(Asset("setup.html")!, "text/html; charset=utf-8");
        });

        // Bundled M PLUS 1p (and OFL.txt). Names must stay under /fonts; no path segments.
        app.MapGet("/fonts/{file}", (string file) =>
        {
            if (string.IsNullOrEmpty(file) || file.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
                return Results.NotFound();
            var ok = file.Equals("OFL.txt", StringComparison.OrdinalIgnoreCase)
                || (file.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase)
                    && file.StartsWith("MPLUS1p-", StringComparison.Ordinal))
                || ClientSkins.Fonts.Contains(file);
            if (!ok) return Results.NotFound();
            var bytes = Asset("fonts." + file);
            if (bytes is null) return Results.NotFound();
            var type = file.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase) ? "font/woff2" : "text/plain; charset=utf-8";   // OFL.txt, OFL-skins.txt
            return Static(bytes, type);
        });

        // ---- public status ----
        // [2026-12-06 perf] The answer is kept for 1 s per kind of viewer (operator / this PC / signed-in card): every open page asks
        // every 1.5-3 s and each answer looks at the cabs, the network and the LM. Anything that changes state drops it at once: every
        // write request (before and after it runs), the Client's own change events, and ?fresh=1 (the "Check again" button). A
        // request that started before a change never stores its older answer.
        long statusEpoch = 0;
        var statusCache = new System.Collections.Concurrent.ConcurrentDictionary<int, (long Epoch, long At, byte[] Body)>();
        void StatusChanged() => Interlocked.Increment(ref statusEpoch);
        rt.Changed += StatusChanged;
        rt.Lm.Changed += StatusChanged;
        app.Use(async (h, next) =>
        {
            var write = !HttpMethods.IsGet(h.Request.Method) && !HttpMethods.IsHead(h.Request.Method) && !HttpMethods.IsOptions(h.Request.Method);
            if (write) StatusChanged();
            try { await next(h); }
            finally { if (write) StatusChanged(); }
        });
        app.MapGet("/api/status", (HttpContext h) =>
        {
            var key = (sec.Operator(h) ? 1 : 0) | (WebSecurity.Loopback(h) ? 2 : 0) | (sec.Owner(h) is not null ? 4 : 0);
            var fresh = h.Request.Query.ContainsKey("fresh");
            var epoch = Interlocked.Read(ref statusEpoch);
            var now = Environment.TickCount64;
            if (!fresh && StatusCacheFor > TimeSpan.Zero && statusCache.TryGetValue(key, out var hit) && hit.Epoch == epoch && now - hit.At < StatusCacheFor.TotalMilliseconds)
                return Results.Bytes(hit.Body, "application/json; charset=utf-8");
            var body = JsonSerializer.SerializeToUtf8Bytes(StatusBody(h), Json);
            // stored only when nothing changed while it was being worked out
            if (Interlocked.Read(ref statusEpoch) == epoch) statusCache[key] = (epoch, now, body);
            return Results.Bytes(body, "application/json; charset=utf-8");
        });
        object StatusBody(HttpContext h)
        {
            var lm = rt.Lm.Status();
            var mm = rt.Matchmaker.Last;
            var op = sec.Operator(h);
            // [2026-12-03] One plain line for how the stand-in LM is set up (no addresses in it); safe for every viewer.
            var modeLineCabs = new List<string?>();
            if (lm.State == Exvs2.CardServer.Local.Lm.LmState.Running)
                foreach (var e in rt.Games.List()) { try { modeLineCabs.Add(rt.Games.State(e.Name).PcbIp); } catch (Exvs2.CardServer.Local.GameFiles.GameFolderException) { } }
            var modeLine = Exvs2.CardServer.Local.Net.LmModeLine.Compute(lm.Mode.ToString(), lm.State == Exvs2.CardServer.Local.Lm.LmState.Running, lm.LanIp, modeLineCabs);
            // [2026-12-03] Settings > LM checkbox: ticked = one cab whose config.ini address is this PC's own and the LM entry is the same one.
            var (oneCab, singleIp) = op ? ClientLmQuickStart.SingleIpState(rt) : (false, false);
            return new
            {
                name = rt.Settings.Name, version = ServerContext.Version,
                // [2026-11-23] stable per data folder, not a secret: the web UI scopes Recent cards with this
                installId = rt.InstallId,
                // [2026-11-20] cabs crash on the VERSUS mode select without data\gamedata-defaults.json: say so loudly
                tablesMissing = op && !Exvs2.CardServer.Core.Game.GameTables.IsAvailable(ctx.Config.Config.GameData.TablesPath)
                    ? Exvs2.CardServer.Core.Game.GameTables.ResolvePath(ctx.Config.Config.GameData.TablesPath) : null,
                tablesImport = op && !Exvs2.CardServer.Core.Game.GameTables.IsAvailable(ctx.Config.Config.GameData.TablesPath)
                    ? PreviousClientData.Find(rt.Config.DataDir, Path.GetDirectoryName(rt.Config.Path)).Select(c => new { c.Name, c.Path, written = c.Written, c.HasConfig }).ToList()
                    : null,
                // [2026-11-22] "file" (data\gamedata-defaults.json or gameData.tablesPath), "bundled" (built into this Client) or "none"
                tablesSource = op ? Exvs2.CardServer.Core.Game.GameTables.SourceOf(ctx.Config.Config.GameData.TablesPath) : null,
                // versions shown on the Status page and footer; game is IB-1.13-b106547 (test menu) until the game's own m_GameVersion is read
                client = new { product = Exvs2.CardServer.Core.BuildInfo.Product, version = Exvs2.CardServer.Core.BuildInfo.Display, commit = Exvs2.CardServer.Core.BuildInfo.Commit, game = rt.Parity.GameVersion(), gamePlaceholder = rt.Parity.GameVersionIsPlaceholder },
                setupComplete = rt.Settings.SetupComplete, restartNeeded = rt.Settings.RestartNeeded,
                cardServer = new { state = "running", port = ctx.GameListen?.IPEndPoint?.Port, cards = ctx.Cards.CardCount() },
                lm = new { mode = lm.Mode, state = lm.State, message = lm.Message, modeLine = modeLine.Kind == "none" ? null : new { kind = modeLine.Kind, text = modeLine.Text }, singleIp = op ? (bool?)singleIp : null, oneCab = op ? (bool?)oneCab : null, networkNotice = op ? rt.PortMap.RouteWarning ?? rt.AutoNetwork.Line : null, lanIp = op ? lm.LanIp : null, cabs = lm.Cabs, seats = lm.Seats.Select(s => new { s.Seat, s.Label, since = s.Since }), hub = lm.HubConnected, hubLm = lm.HubLm, rttMs = lm.HubRttMs, hubProblem = lm.HubProblem, mismatch = op ? ClientCabIpRepair.Mismatch(rt, lm.LanIp) : null, mismatchLine = op ? ClientCabIpRepair.Line(ClientCabIpRepair.Mismatch(rt, lm.LanIp), lm.LanIp) : null,
                    // [2026-11-25] one LM per cab: addresses for the operator only
                    perCab = lm.Instances?.Select(i => new { folder = i.Folder, cabIp = op ? i.CabIp : null, lmIp = op ? i.LmIp : null, state = i.State, message = op ? i.Message : Exvs2.CardServer.Local.Lm.LmModule.NoAddresses(i.Message), cabs = i.Cabs, hub = i.HubConnected }) },
                matchmaking = new { label = ctx.Matchmaking.Label, state = mm.State, message = mm.Message, online = mm.Online, searching = mm.Searching, inMatch = mm.InMatch, version = mm.Version },
                // [2026-12-16] ban or timeout from the matchmaker, for everyone who opens the web UI. Null when this PC is not blocked.
                // The page rewrites a timeout's end into the browser's local time. No card code and no address.
                moderation = ModerationBody(rt, sec, h),
                // Ban offline cab mode: the red banner line, or null. Independent of the netcode fingerprint banner.
                banOffline = rt.Moderation.OfflineLine is { } banLine ? new { text = banLine } : null,
                update = ClientUpdateView.Update(rt, op),
                // [2026-12-10 update banner] the big "new version" banner at the top, for everyone who opens the web UI. The operator's
                // Dismiss is kept in the Client and only hides it for the operator; others can hide it for their own browser tab only.
                updateBanner = !rt.ServerProfile ? rt.UpdateBanner(includeDismissed: !op) : null,
                // [2026-12-02] the matchmaker's "update required to match" verdict (or a hook conflict between this PC's cabs)
                hookCompat = ClientUpdateView.HookCompat(rt, op),
                // [2026-12-05 hook lock] a game folder still on an older hook: one line and a one-click Update (operator only)
                hookStale = op && rt.HookFolderNotice() is { } stale ? new { message = stale.Message, fix = stale.Fix } : null,
                hookRequired = HookReject.Remembered is { Length: > 0 } hookReq ? new { message = hookReq } : null,
                operatorAccess = op, notifications = rt.Settings.Notifications, local = WebSecurity.Loopback(h), passwordSet = sec.PasswordSet, signedInCard = sec.Owner(h) is not null,
                folderPicker = op && WebSecurity.Loopback(h) && rt.FolderPicker is not null,
                oldServerPicker = op && WebSecurity.Loopback(h) && rt.OldServerPicker is not null,
                pathPicker = op && WebSecurity.Loopback(h) && rt.PathPicker is not null,
                play = op ? new { state = rt.Parity.PlayState(), folders = rt.Games.List().Count, integrity = rt.Parity.IntegrityView().AllLines.FirstOrDefault() } : null,
                lanHint = op ? ClientLanHint.View(rt) : null,
                lmHealth = op ? ClientLmQuickStart.HealthDto(ClientLmQuickStart.Health(rt)) : null,
                hookTest = op ? rt.HookTestWarning : null,
                // [2026-12-06 integrity gate] one red banner line per cab file that fails the check (empty = none)
                integrity = op ? rt.Parity.IntegrityView() : null,
                netcode = op ? rt.Parity.NetcodeView() : null,   // [2026-12-15] big red netcode banner
                pilotClaim = op && rt.LastPilotClaim is { } pc ? new { at = pc.At, holder = pc.Holder, message = pc.Message } : null,
                // Auto HTTPS stayed down: ask before using plain HTTP. No address, IP or location; a saved name is ok.
                // one plain line while the active saved HTTPS server is not answering and the Client keeps retrying it
                httpsReconnecting = op ? rt.HttpsReconnecting : null,
                httpsFallbackAsk = op && rt.HttpsFallbackAsk is { } ask ? new { id = ask.Id, label = ask.Label, message = ask.Message, connectAnyway = HttpsFirst.ConnectAnyway, notNow = HttpsFirst.NotNow } : null,
            };
        }

        // ---- operator ----
        app.MapPost("/api/op/login", async (HttpContext h) => { Write(h); var b = await Body<Dictionary<string, string>>(h); sec.LoginOperator(h, b.GetValueOrDefault("password")); return Ok(new { ok = true }); });
        app.MapPost("/api/logout", (HttpContext h) => { Write(h); sec.Logout(h); return Ok(new { ok = true }); });

        // [2026-12-06 integrity gate] light poll for the red banner (every page asks every few seconds)
        app.MapGet("/api/op/integrity", (HttpContext h) => { Op(h); return Ok(rt.Parity.IntegrityView()); });
        app.MapGet("/api/op/netcode", (HttpContext h) => { Op(h); return Ok(rt.Parity.NetcodeView()); });   // [2026-12-15] big red netcode banner
        // [2026-12-10 team-up status] light poll for the one-line "waiting for your partner" note and the "please update" note
        app.MapGet("/api/op/teamup", (HttpContext h) =>
        {
            Op(h);
            var (lines, update) = rt.Parity.TeamUpView();
            return Ok(new { lines = lines.Select(l => new { card = l.Card, state = l.State }), update });
        });
        // [2026-12-06] "Dismiss" on the red banner: hides those lines (UI state in this process only); the next fresh check brings them back
        app.MapPost("/api/op/integrity/dismiss", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, List<string>>>(h);
            rt.Parity.Integrity.Dismiss(b.GetValueOrDefault("keys"));
            return Ok(rt.Parity.IntegrityView());
        });

        app.MapGet("/api/op/settings", (HttpContext h) =>
        {
            Op(h);
            var m = ctx.Matchmaking;
            var envSecret = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EXVS2_TAG_SECRET"));
            return Ok(new
            {
                name = rt.Settings.Name, setupComplete = rt.Settings.SetupComplete,
                setupProgress = rt.Settings.SetupProgress, setupSteps = SetupWizard.Steps.Select(x => new { id = x.Id, title = x.Title, optional = x.Optional }),
                matchUrl = PendingMatchUrl(rt) ?? m.MatchUrl, matchLabel = m.Label,
                plainHttp = ClientRuntime.PlainHttpRisk(PendingMatchUrl(rt) ?? m.MatchUrl) is not null,
                httpsUpgradeUrl = ClientRuntime.HttpsUpgradeUrl(PendingMatchUrl(rt) ?? m.MatchUrl),
                httpsMode = rt.Servers.FindByUrl(PendingMatchUrl(rt) ?? m.MatchUrl)?.HttpsMode ?? HttpsFirst.ModeAuto,
                httpsNote = rt.HttpsNote,
                tagSecretSet = ctx.TagSecretSet || File.Exists(ctx.Config.InData(m.TagSecretFile)), tagSecretFromEnv = envSecret,
                // [2026-11-22 tag keys] own-key / shared / needs-invite / … for the selected server (never the key)
                tagKey = rt.Servers.FindByUrl(PendingMatchUrl(rt) ?? m.MatchUrl) is { } activeRow ? KeyView(rt, activeRow.Id) : null,
                lm = rt.Settings.Lm.PublicView(), hubCardName = rt.HubCardName(), relayTokenSet = rt.Lm.RelayTokenSet, lmCodeSet = rt.Lm.LmCodeSet, passwordSet = sec.PasswordSet,
                suggestedOfficialExe = rt.Lm.ResolveOfficialExe(), suggestedLiteExe = Exvs2.CardServer.Local.Lm.LmSettings.SuggestedLitePath(),
                continueHookDiagnostics = rt.Settings.ContinueHookDiagnostics,
                discordPresence = rt.Settings.DiscordPresence, discordAppId = rt.Settings.DiscordAppId, discordAppIdDefault = Exvs2.CardServer.Local.Presence.DiscordPresence.DefaultAppId, presence = rt.PresenceMessage, notifications = rt.Settings.Notifications, openWebOnStart = rt.Settings.OpenWebOnStart, webUiMode = rt.Settings.WebUiMode, webWindow = rt.WebWindowAvailable, closeToTray = rt.Settings.CloseToTray, startLmOnStart = rt.Settings.StartLmOnStart, hookPatches = rt.Settings.HookPatches, backupOtherHooks = rt.Settings.BackupOtherHooks, backupConfigs = rt.Settings.BackupConfigs, backupKeep = rt.Settings.BackupKeep, customRooms = rt.Settings.CustomRooms, friends = rt.Settings.Friends, teams = rt.Settings.Teams, replayDownloadsForOwners = rt.Settings.ReplayDownloadsForOwners, cabUploads = rt.Settings.CabUploads, classProgression = true /* [2026-12-17] always on */, lanWebAccess = rt.Settings.LanWebAccess, routerPortMap = rt.PortMap.View(), webLoopbackOnly = rt.WebLoopbackOnly, restartNeeded = rt.Settings.RestartNeeded, hookOnline = rt.HookOnlineWarning,
                update = rt.Settings.Update, selfUpdate = rt.Updater is not null, defaultFeed = Exvs2.CardServer.Local.Update.ReleaseFeed.DefaultFeed, package = Exvs2.CardServer.Core.Config.AppInstall.FromEnvironment().KindName, updateCommand = Exvs2.CardServer.Core.Config.AppInstall.FromEnvironment().UpdateCommand, updateHint = Exvs2.CardServer.Core.Config.AppInstall.FromEnvironment().UpdateHintEnglish,
                lanChoices = LanChoices(),
                gamePort = ctx.GameListen?.IPEndPoint?.Port,
                // [2026-11-20 split cabs] extra game ports and the saved server each sends its cabs to (no addresses or secrets)
                cabRoutes = rt.Parity.CabRoutes().Select(r => new { port = r.Port, server = r.Server, found = r.Found, secretSet = r.SecretSet }),
                // [2026-11-22] the main game port's server (the user's own saved name), so it lists with the extra ports
                baseServer = string.IsNullOrWhiteSpace(m.Label) ? null : m.Label,
            });
        });
        app.MapPost("/api/op/settings", async (HttpContext h) => { Op(h); Write(h); var e = await Body<SettingsEdit>(h); await rt.ApplySettingsAsync(e, h); return Ok(new { ok = true, restartNeeded = rt.Settings.RestartNeeded }); });

        app.MapGet("/api/op/backups", (HttpContext h) =>
        {
            Op(h);
            return Ok(new
            {
                backupOtherHooks = rt.Settings.BackupOtherHooks, netcodeUnlocked = rt.Settings.NetcodeUnlocked,
                backupConfigs = rt.Settings.BackupConfigs,
                backupKeep = rt.Settings.BackupKeep,
                folders = rt.Games.List().Select(f =>
                {
                    string? running = null;
                    try { if (Directory.Exists(f.Path) && rt.Hooks.FolderIsRunning(f.Path)) running = CabRunningCheck.ProgramRunningFrom(f.Path) ?? "The game in this folder is running."; }
                    catch (Exception) { }
                    IEnumerable<object> entries = Array.Empty<object>();
                    try
                    {
                        entries = rt.Backups.List(f.Path).Select(e => new
                        {
                            e.Id, e.Kind, e.Source, e.OriginalName, e.RelPath, e.Sha256, e.Version, e.Note, at = e.At,
                            official = e.Kind == FolderBackups.KindHook && e.Sha256 is { } sha && rt.Backups.OfficialSha?.Invoke(sha) == true,
                            supportedCard = e.Kind == FolderBackups.KindCardReader && e.Sha256 is { } csha && rt.Backups.SupportedCardSha?.Invoke(csha) == true,
                        });
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    return new { f.Id, f.Name, path = f.Path, exists = Directory.Exists(f.Path), running, entries };
                }).ToList(),
            });
        });
        app.MapPost("/api/op/backups/restore", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            return G(() =>
            {
                var e = rt.Games.Find(b.GetValueOrDefault("folder") ?? b.GetValueOrDefault("name") ?? "");
                var r = rt.Backups.Restore(e.Path, b.GetValueOrDefault("id") ?? "", new CabRunningCheck());
                rt.NotifyChanged();
                return new { ok = true, unofficialHook = r.UnofficialHook, unsupportedCardReader = r.UnsupportedCardReader, message = r.Message, id = r.Entry.Id, originalName = r.Entry.OriginalName };
            });
        });
        app.MapPost("/api/op/backups/open", async (HttpContext h) =>
        {
            Op(h); Write(h);
            if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", "Opening the backups folder only works on this PC.");
            var b = await Body<Dictionary<string, string>>(h);
            return G(() =>
            {
                var e = rt.Games.Find(b.GetValueOrDefault("folder") ?? b.GetValueOrDefault("name") ?? "");
                var err = rt.Backups.Open(e.Path);
                if (err is not null) throw new GameFolderException(err);
                return new { ok = true, path = FolderBackups.BackupRoot(e.Path) };
            });
        });
        app.MapPost("/api/op/backups/now", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            return G(() =>
            {
                var raw = b.GetValueOrDefault("folder") ?? b.GetValueOrDefault("name") ?? "";
                var targets = string.IsNullOrWhiteSpace(raw)
                    ? rt.Games.List().ToList()
                    : new[] { rt.Games.Find(raw) }.ToList();
                var folders = new List<object>();
                var total = 0;
                foreach (var e in targets)
                {
                    if (!Directory.Exists(e.Path)) { folders.Add(new { e.Id, e.Name, count = 0, message = "Folder not found." }); continue; }
                    var list = rt.Backups.SnapshotExisting(e.Path, "Manual backup");
                    total += list.Count;
                    folders.Add(new { e.Id, e.Name, count = list.Count });
                }
                return new { ok = true, count = total, folders };
            });
        });
        // [2026-11-21] Stand-in LM settings: preview (no write). Secrets appear only as Saved / Not set / Replace / Clear.
        app.MapPost("/api/op/settings/lm/preview", async (HttpContext h) =>
        {
            Op(h); Write(h);   // [2026-11-24 security audit L1] same-origin like every other POST
            var e = await Body<SettingsEdit>(h);
            return Ok(LmSettingsPreview.Build(rt, e));
        });
        // [2026-11-21] Setup wizard's Next: check one step's fields before saving. Answers {ok, errors: {fieldId: message}};
        // nothing is saved here and no value is sent back.
        app.MapPost("/api/op/setup/check", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<SetupCheckBody>(h);
            var m = ctx.Matchmaking;
            var tagSet = ctx.TagSecretSet || File.Exists(ctx.Config.InData(m.TagSecretFile)) || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EXVS2_TAG_SECRET"));
            var fields = b.Fields ?? new();
            var errors = SetupWizard.Validate(b.Step ?? "", fields, tagSet, rt.Lm.RelayTokenSet, rt.Games.List().Count);
            string F(string k) => (fields.TryGetValue(k, out var v) ? v : null)?.Trim() ?? "";
            var matchUrl = ClientRuntime.CombinedMatchUrl(F("s-match"), F("s-matchport"));
            var masterParts = F("s-master").Split(new[] { ' ', ',', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            string? preferredMatchUrl = null;
            IReadOnlyList<string>? preferredMasters = null;
            // Prefer HTTPS when it answers so a new player does not have to tick the plain-HTTP box or confirm a switch.
            var plainTicked = string.Equals(F("s-plainhttp"), "true", StringComparison.OrdinalIgnoreCase);
            if (rt.PreferHttpsOnAdd && errors.Keys.All(k => k == "s-plainhttp"))
            {
                // the user ticked "Use the plain HTTP address anyway": keep the address as typed
                if (!string.IsNullOrEmpty(matchUrl) && !(plainTicked && !HttpsFirst.TypedHttps(F("s-match"))))
                {
                    try { preferredMatchUrl = await rt.PreferMatchUrlOnAddAsync(HttpsFirst.MatchTypedInput(F("s-match"), F("s-matchport")), h.RequestAborted); }
                    catch (ApiException ax) when (ax.Status == 400) { errors["s-match"] = ax.Message; }
                }
                if (!errors.ContainsKey("s-master") && masterParts.Length > 0)
                {
                    try { preferredMasters = await rt.PreferMasterUrlsOnAddAsync(masterParts, h.RequestAborted); }
                    catch (ApiException ax) when (ax.Status == 400) { errors["s-master"] = ax.Message; }
                }
                var riskUrl = preferredMatchUrl ?? matchUrl;
                var masterRisk = (preferredMasters ?? masterParts.Select(m => m.Contains("://", StringComparison.Ordinal) ? m : "https://" + m))
                    .Any(u => ClientRuntime.PlainHttpRisk(u) is not null);
                if (ClientRuntime.PlainHttpRisk(riskUrl) is null && !masterRisk)
                    errors.Remove("s-plainhttp");
            }
            if (errors.Count == 0 && (SetupWizard.Resolve(b.Step) == "card") && (string.IsNullOrEmpty(F("cardmode")) || F("cardmode") == "new"))
            {
                try
                {
                    rt.Games.ApplySetupCardName(F("s-cardname"));
                    // [2026-12-07] the new card is registered here (named, or as the default name), so the game has nothing left to set up for it
                    rt.SettleCardNames(force: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
            }
            return Ok(new
            {
                ok = errors.Count == 0, step = SetupWizard.Resolve(b.Step), errors,
                // [2026-11-27 plan §9.8] Setup step 4: offer HTTPS when the typed matchmaker is public plain HTTP on port 28090
                plainHttp = ClientRuntime.PlainHttpRisk(preferredMatchUrl ?? matchUrl) is not null,
                httpsUpgradeUrl = ClientRuntime.HttpsUpgradeUrl(preferredMatchUrl ?? matchUrl),
                masterHttpsUpgradeUrl = ClientRuntime.MasterHttpsUpgradeUrl((preferredMasters ?? Array.Empty<string>()).FirstOrDefault() ?? masterParts.FirstOrDefault()),
                preferredMatchUrl,
                preferredMasters,
            });

        });
        // [2026-11-21] Setup step 6: every patch there is, in plain words. Hook DLL patches (what Setup's choice installs)
        // and the exe patch files loaded on this Client (listed only; Setup never changes an exe). Names and descriptions
        // only: no hashes, offsets, paths or bytes.
        app.MapGet("/api/op/setup/patches", (HttpContext h) =>
        {
            Op(h);
            IReadOnlyList<SetupWizard.ExePatchInfo> exe;
            try { exe = rt.Patches.ListPatches().Select(p => new SetupWizard.ExePatchInfo(p.Id, p.Name, p.Description, p.Target, SetupWizard.ExeNeeds)).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExePatchException) { exe = Array.Empty<SetupWizard.ExePatchInfo>(); }
            return Ok(new
            {
                hook = SetupWizard.HookPatches(),
                hookShipped = rt.Hooks.HasShipped,
                exe,
                exeNeeds = SetupWizard.ExeNeeds,
                knownPatchPack = ExeFingerprints.KnownPatched.SelectMany(k => k.Patches).Distinct().ToList(),
                related = new[] { SetupWizard.KeyDelay() },
            });
        });
        // [2026-11-21] Setup wizard progress: which step is showing and which were saved or skipped (step ids only).
        app.MapPost("/api/op/setup/progress", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<SetupProgressEdit>(h);
            rt.Settings.SetupProgress = b.Reset == true ? new SetupProgress() : SetupWizard.Clean(b, rt.Settings.SetupProgress);
            rt.Settings.Save(rt.Config.DataDir);
            return Ok(rt.Settings.SetupProgress);
        });
        app.MapPost("/api/op/lm/start", async (HttpContext h) => { Op(h); Write(h); await rt.Lm.ApplyAsync(rt.Settings.Lm); return Ok(rt.Lm.Status()); });
        app.MapPost("/api/op/lm/stop", async (HttpContext h) => { Op(h); Write(h); await NeedConfirm(h, LmConfirm("Stop the LM?")); await rt.Lm.StopAsync(); return Ok(rt.Lm.Status()); });
        app.MapGet("/api/op/lm/hub-lms", async Task<IResult> (HttpContext h) =>
        {
            Op(h);
            var (ok, msg, lms) = await rt.Lm.ListHubLmsAsync(h.RequestAborted);
            return Ok(new { ok, message = msg, lms = lms.Select(HubLmRow) });
        });
        app.MapPost("/api/op/lm/hub-lms", async Task<IResult> (HttpContext h) =>
        {
            Op(h); Write(h);   // [2026-11-24 security audit L1] it makes the relay connect out: same-origin only
            var b = await Body<HubLmsBody>(h);
            int? port = b.Port is > 0 and <= 65535 ? b.Port : null;
            Exvs2.CardServer.Local.Lm.LmSettings? card = null;
            if (string.Equals(b.Auth, "card", StringComparison.OrdinalIgnoreCase))
            {
                // [2026-11-20 card sign-in] preview the hub's LMs with this Client's card (unsaved master-list pick)
                var passUrl = Exvs2.CardServer.Local.Lm.LmSettings.NormalizePassUrl(b.PassUrl);
                if (passUrl is null) return Ok(new { ok = false, message = Exvs2.CardServer.Local.Lm.LmSettings.PassUrlProblem(b.PassUrl), lms = Array.Empty<object>() });
                string uid;
                try { uid = rt.ResolveHubCard(h, rt.Settings.Lm.HubCardUid); }
                catch (ApiException ax) { return Ok(new { ok = false, message = ax.Message, lms = Array.Empty<object>() }); }
                card = new Exvs2.CardServer.Local.Lm.LmSettings { HubAuth = "card", HubPassUrl = passUrl, HubKey = Exvs2.CardServer.Local.Lm.LmSettings.CardSigninKey(b.HubKey) ? b.HubKey!.Trim() : "", HubCardUid = uid };
            }
            var (ok, msg, lms) = await rt.Lm.ListHubLmsAsync(h.RequestAborted, string.IsNullOrWhiteSpace(b.Host) ? null : b.Host.Trim(), port, card is null ? b.Token : null, card);
            return Ok(new { ok, message = msg, lms = lms.Select(HubLmRow) });
        });
        app.MapPost("/api/op/lm/switch", async Task<IResult> (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<SwitchLmBody>(h);
            if (!b.Confirm && LmConfirm("Switch to another LM?") is { } lmWhy) throw new ApiException(409, "confirm", lmWhy);
            var name = (b.Lm ?? "").Trim();
            if (name.Any(char.IsControl) || name.Length > 64) throw new ApiException(400, "lm", "That LM name is not valid.");
            var next = rt.Settings.Lm.Clone();
            next.Lm = name;
            rt.Settings.Lm = next;
            rt.Settings.Save(rt.Config.DataDir);
            await rt.Lm.ApplyAsync(next);
            return Ok(new { ok = true, lm = next.Lm, status = rt.Lm.Status() });
        });
        // [2026-11-24] Status and Cabs pages: running cabs playing a match without a card (no online modes). Hook 1.3.0-dev16+.
        app.MapGet("/api/op/nocard", (HttpContext h) =>
        {
            Op(h);
            var cabs = rt.NoCardCabs();
            var claim = rt.LastPilotClaim;
            return Ok(new {
                cabs = cabs.Select(c => new { id = c.Id, name = c.Name }),
                message = Exvs2.CardServer.Local.GameFiles.NoCardWarning.Message(cabs),
                pilotClaim = claim is null ? null : new { at = claim.At, holder = claim.Holder, message = claim.Message },
            });
        });
        app.MapGet("/api/op/logs", (HttpContext h, long? after) => { Op(h); return Ok(rt.Log.Since(after ?? 0)); });

        // [2026-11-19] optional master list source for the server browser (off until an address is set)
        var masterList = new ClientMasterList(rt.Config.DataDir);
        // [2026-12-08] servers on a master the player added list themselves (and follow it); with no master saved this does nothing
        var autoList = new MasterAutoList(rt, masterList);
        ClientMasterList.Map(app, rt, masterList, Op, Write, Body<Dictionary<string, string>>, autoList);
        app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
        {
            try
            {
                var stop = app.Lifetime.ApplicationStopping;
                await Task.Delay(TimeSpan.FromSeconds(10), stop);
                using var tick = new PeriodicTimer(TimeSpan.FromMinutes(2));
                do { await autoList.RunAsync(stop, force: true); } while (await tick.WaitForNextTickAsync(stop));
            }
            catch (OperationCanceledException) { }
        }));

        // ---- server browser: switch the active matchmaking server, save a tag secret per server (write-only) ----
        var browserProbe = new Exvs2.CardServer.Local.Net.MatchmakerProbe();
        app.MapGet("/api/op/servers", async (HttpContext h) =>
        {
            Op(h);
            var activeUrl = rt.Config.Config.Matchmaking.MatchUrl;
            var pendingUrl = rt.PendingMatchSwitch is null ? null : rt.SelectedMatchUrl();
            // [2026-12-08] pick up servers the player's master lists now (at most one pass per 30 s; a slow master never holds the page more than 4 s)
            try { await Task.WhenAny(autoList.RunAsync(app.Lifetime.ApplicationStopping), Task.Delay(TimeSpan.FromSeconds(4), h.RequestAborted)); } catch (OperationCanceledException) { }
            var rows = rt.Servers.List();
            var crossMatch = CrossMatchView.Build(masterList.RecentRows(CrossMatchView.MaxAge), rows);   // [2026-12-08] which servers cross-match (the player's own master list)
            // [2026-12-08, from #15] a row only listed automatically from the player's master is a public discovered read
            var checksTask = Task.WhenAll(rows.Select(e => browserProbe.CheckAsync(e.MatchUrl, publicRead: e.AutoListed, h.RequestAborted)));
            var modesTask = Task.WhenAll(rows.Select(e => rt.TagKeys.KeyModeAsync(e.Id, h.RequestAborted)));
            await Task.WhenAll(checksTask, modesTask);
            var checks = await checksTask;
            var modes = await modesTask;
            return Ok(new
            {
                restartNeeded = rt.Settings.RestartNeeded, pending = rt.PendingMatchSwitch is { } ps ? new { label = ps.Offline ? "offline" : ps.Label, currentLabel = rt.LiveMatchLabel(), since = ps.Since } : null, envSecret = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EXVS2_TAG_SECRET")),
                httpsNote = rt.HttpsNote,
                // retired row id -> the row that took over: the page moves favorites made on a merged duplicate
                idAliases = rt.Servers.IdAliases(),
                servers = rows.Select((e, i) => new
                {
                    e.Id, e.Label, e.Region, e.MatchUrl, fromMaster = e.AutoListed, httpsUpgradeUrl = ClientRuntime.HttpsUpgradeUrl(e.MatchUrl),
                    httpsMode = HttpsFirst.NormalizeMode(e.HttpsMode),
                    active = activeUrl.Length > 0 && ServerBook.Key(e.MatchUrl) == ServerBook.Key(activeUrl),
                    pending = pendingUrl is { Length: > 0 } && ServerBook.Key(e.MatchUrl) == ServerBook.Key(pendingUrl),
                    secretSaved = rt.Servers.HasSecret(e.Id), tagKey = KeyView(rt, e.Id), keyMode = modes[i],
                    locked = rt.TagKeys.AccessBlocked(e.Id), lockMessage = rt.TagKeys.AccessBlocked(e.Id) ? ClientTagKeys.InviteNeededMessage : null,
                    state = checks[i].State, online = checks[i].Online, searching = checks[i].Searching, inMatch = checks[i].InMatch,
                    version = checks[i].Version, pingMs = checks[i].PingMs,
                    crossMatch = crossMatch.TryGetValue(e.Id, out var xm) ? new { state = xm.State, group = xm.Group, with = xm.With } : null,
                }),
            });
        });
        // [2026-12-08 cross-match links] Light read (no probes, no fetch): how every saved server relates to the one in use, for the Open rooms notice.
        app.MapGet("/api/op/crossmatch", (HttpContext h) =>
        {
            Op(h);
            var saved = rt.Servers.List();
            var items = CrossMatchView.Build(masterList.RecentRows(CrossMatchView.MaxAge), saved);
            var activeUrl = rt.Config.Config.Matchmaking.MatchUrl;
            return Ok(new
            {
                known = items.Count > 0,
                servers = saved.ToDictionary(e => e.Id, e => CrossMatchView.Relation(items, saved, activeUrl, e.Id)),
            });
        });
        // [2026-11-24] Shared player-counter totals (Players page + Status page). Short cache so both stay in sync
        // without asking every listed server twice in the same few seconds.
        var summaryGate = new object();
        (DateTimeOffset At, object? Body) summaryCache = default;
        app.MapGet("/api/op/servers/summary", async (HttpContext h) =>
        {
            Op(h);
            object? hit = null;
            lock (summaryGate)
            {
                if (summaryCache.Body is not null && DateTimeOffset.UtcNow - summaryCache.At < TimeSpan.FromSeconds(ServerBrowserSummary.CacheSeconds))
                    hit = summaryCache.Body;
            }
            if (hit is not null) return Ok(hit);
            var rows = rt.Servers.List();
            var checks = await Task.WhenAll(rows.Select(e => browserProbe.CheckAsync(e.MatchUrl, publicRead: e.AutoListed, h.RequestAborted)));
            var lists = new Exvs2.CardServer.Local.Parity.RemotePlayers?[rows.Count];
            await Task.WhenAll(rows.Select(async (e, i) =>
            {
                if (checks[i].State != Exvs2.CardServer.Local.Net.MatchState.Online) return;
                try { var r = await rt.Parity.Remote.FetchAsync(e.MatchUrl, privateRooms: true, publicRead: e.AutoListed, h.RequestAborted); lists[i] = r; }
                catch { lists[i] = null; }
            }));
            var tot = ServerBrowserSummary.From(rows.Select((e, i) => (checks[i], lists[i]?.Players, lists[i]?.InCustom, lists[i]?.AtMenu)));
            // [2026-12-07] today's event is the 1-on-1 rule: its line is listed even when nobody is in it yet
            var ev = rt.Config.Config.Event;
            var oneOnOneToday = ev.Enabled && Exvs2.CardServer.Core.Game.EventSchedule.Today(ev, DateTimeOffset.UtcNow, Exvs2.CardServer.Core.Game.EventSchedule.Zone(rt.Config.Config.TimeZone)).Name == "oneOnOneAllCost";
            var body = new { online = tot.Online, inMix = tot.InMix, inClass = tot.InClass, classPartner = tot.ClassPartner, searching = tot.Searching, inMatch = tot.InMatch, answered = tot.Answered,
                inOneOnOne = tot.InOneOnOne, inCustom = tot.InCustom, atMenu = tot.AtMenu, searchLines = ServerBrowserSummary.SearchingLines(tot, oneOnOneToday), updatedAt = DateTimeOffset.UtcNow };
            lock (summaryGate) summaryCache = (DateTimeOffset.UtcNow, body);
            return Ok(body);
        });
        // [2026-11-27 plan §9.8] Probe the usual HTTPS address (port 28443) for a public plain-HTTP matchmaker. Does not change settings.
        app.MapPost("/api/op/servers/https-offer", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            var url = b.GetValueOrDefault("matchUrl") ?? b.GetValueOrDefault("url");
            var upgrade = ClientRuntime.HttpsUpgradeUrl(url);
            if (upgrade is null) return Ok(new { upgradeUrl = (string?)null, state = "none", message = "No usual HTTPS address for this server. HTTPS is offered for public plain HTTP on port 28090." });
            var probe = new Exvs2.CardServer.Local.Net.MatchmakerProbe();
            var st = await probe.CheckAsync(upgrade, h.RequestAborted);
            var online = st.State == Exvs2.CardServer.Local.Net.MatchState.Online;
            return Ok(new { upgradeUrl = upgrade, state = st.State.ToString().ToLowerInvariant(), message = st.Message, version = st.Version, online });
        });
        // [2026-11-27 plan §9.8] Switch a saved server (including the active one) to its usual HTTPS address.
        app.MapPost("/api/op/servers/{id}/use-https", async (HttpContext h, string id) =>
        {
            Op(h); Write(h);
            // "Always HTTPS" never falls back, so switch only to an address that answers now (valid certificate); otherwise the server would be cut off
            if (ClientRuntime.HttpsUpgradeUrl(rt.Servers.Get(id).MatchUrl) is { } offer && !await rt.ProbeHttpsFirstAsync(offer, false, h.RequestAborted))
                throw new ApiException(400, "https_unreachable", HttpsFirst.HttpsDidntAnswer);
            var https = rt.SwitchServerToHttps(id);
            return Ok(new { ok = true, matchUrl = https, httpsMode = HttpsFirst.ModeHttps, pending = rt.PendingMatchSwitch is not null });
        });
        app.MapPost("/api/op/servers/{id}/https-mode", async (HttpContext h, string id) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            await rt.SetHttpsModeAsync(id, b.GetValueOrDefault("mode") ?? b.GetValueOrDefault("httpsMode"), h.RequestAborted);
            var e = rt.Servers.Get(id);
            return Ok(new { ok = true, matchUrl = e.MatchUrl, httpsMode = HttpsFirst.NormalizeMode(e.HttpsMode), httpsNote = rt.HttpsNote, pending = rt.PendingMatchSwitch is not null });
        });
        // Auto mode: the player's answer to "Connect without encryption?" after HTTPS stayed down.
        app.MapPost("/api/op/servers/{id}/https-fallback", async (HttpContext h, string id) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            var raw = b.GetValueOrDefault("anyway") ?? b.GetValueOrDefault("accept") ?? "";
            var anyway = raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw.Equals("anyway", StringComparison.OrdinalIgnoreCase);
            rt.AnswerHttpsFallback(id, anyway);
            var e = rt.Servers.Get(id);
            return Ok(new { ok = true, matchUrl = e.MatchUrl, httpsMode = HttpsFirst.NormalizeMode(e.HttpsMode), httpsNote = rt.HttpsNote, pending = rt.PendingMatchSwitch is not null, httpsFallbackAsk = rt.HttpsFallbackAsk is { } ask ? new { id = ask.Id, label = ask.Label, message = ask.Message } : null });
        });
        app.MapPost("/api/op/servers/add", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            var raw = b.GetValueOrDefault("matchUrl") ?? "";
            var plainHttp = string.Equals(b.GetValueOrDefault("plainHttp"), "true", StringComparison.OrdinalIgnoreCase) && !HttpsFirst.TypedHttps(raw);
            var matchUrl = plainHttp
                ? ClientRuntime.NormalizeMatchUrl(raw) ?? throw new ApiException(400, "match_url", HttpsFirst.BadMatch)
                : await rt.PreferMatchUrlOnAddAsync(raw, h.RequestAborted);
            // [2026-11-27 plan §9.8] a private key goes over plain HTTP to an internet address only with the user's OK
            if (b.GetValueOrDefault("tagSecret") is { Length: > 0 } && ClientRuntime.PlainHttpRisk(matchUrl) is { } risk && b.GetValueOrDefault("confirmPlainHttp") != "true")
                throw new ApiException(409, "plain_http", risk);
            var mode = HttpsFirst.TypedHttps(raw) ? HttpsFirst.ModeHttps : plainHttp ? HttpsFirst.ModeHttp : HttpsFirst.ModeAuto;
            var e = rt.Servers.Add(matchUrl, b.GetValueOrDefault("label"), b.GetValueOrDefault("region"), mode);
            e = rt.AdoptPreferredUrl(e, matchUrl);   // the same server saved on its other scheme is this row, not a second one
            var httpsNote = HttpsFirst.AddFallbackNote(raw, matchUrl);
            if (httpsNote is not null) rt.HttpsNote = httpsNote;
            if (b.GetValueOrDefault("tagSecret") is { Length: > 0 } sec2)
            {
                rt.SetServerSecret(e.Id, sec2);
                try { await rt.Moderation.OnceAsync(h.RequestAborted); } catch (OperationCanceledException) { throw; } catch (Exception) { }
                return Ok(new { e.Id, httpsMode = HttpsFirst.NormalizeMode(e.HttpsMode), httpsNote });
            }
            // [2026-11-22 tag keys] no shared secret pasted: ask the server for this Client's own key (or an invite code)
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EXVS2_TAG_SECRET")) && !rt.Servers.HasSecret(e.Id))
                await rt.TagKeys.EnsureAsync(e.Id, b.GetValueOrDefault("invite"), ct: h.RequestAborted);
            try { await rt.Moderation.OnceAsync(h.RequestAborted); } catch (OperationCanceledException) { throw; } catch (Exception) { }
            return Ok(new { e.Id, tagKey = KeyView(rt, e.Id), httpsMode = HttpsFirst.NormalizeMode(e.HttpsMode), httpsNote });
        });
        // [2026-11-22 tag keys] get (or with force, replace) this Client's own key for a saved server; invite code optional
        app.MapPost("/api/op/servers/{id}/register", async (HttpContext h, string id) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            await rt.TagKeys.EnsureAsync(id, b.GetValueOrDefault("invite"), force: b.GetValueOrDefault("force") == "true", ct: h.RequestAborted);
            return Ok(new { ok = true, tagKey = KeyView(rt, id) });
        });
        // [2026-12-13] Manage my keys: the keys the server holds from this address (never the secrets), and removing some
        app.MapGet("/api/op/servers/{id}/keys", async (HttpContext h, string id) =>
        {
            Op(h);
            var (keys, max) = await rt.TagKeys.ListKeysAsync(id, h.RequestAborted);
            return Ok(new
            {
                ok = true, max,
                keys = keys.Select(k => new { k.Id, k.Name, createdUtc = k.CreatedUtc, lastSeenUtc = k.LastSeenUtc, current = k.Current, inUse = k.InUse }),
            });
        });
        app.MapPost("/api/op/servers/{id}/keys/revoke", async (HttpContext h, string id) =>
        {
            Op(h); Write(h);
            var b = await Body<KeyRevokeBody>(h);
            var (r, st) = await rt.TagKeys.RevokeKeysAsync(id, (b.Ids ?? new()).Take(101).ToList(), b.IncludeInUse, h.RequestAborted);
            return Ok(new { ok = true, revoked = r.Revoked, skippedInUse = r.SkippedInUse, skippedCurrent = r.SkippedCurrent, tagKey = KeyView(rt, id) });
        });
        // [2026-12-08] a favorite star is the player's choice: keep that row even if its master stops listing it
        app.MapPost("/api/op/servers/{id}/keep", (HttpContext h, string id) => { Op(h); Write(h); rt.Servers.Get(id); rt.Servers.MarkKept(id); return Ok(new { ok = true }); });
        app.MapPost("/api/op/servers/{id}/use", async (HttpContext h, string id) => { Op(h); Write(h); await rt.UseServerAsync(id, h.RequestAborted); return Ok(new { ok = true, pending = rt.PendingMatchSwitch is not null }); });
        app.MapPost("/api/op/servers/switch-now", (HttpContext h) => { Op(h); Write(h); var done = rt.ApplyPendingSwitchNow(); if (done) rt.Log.Warn("client", "Pending matchmaking switch applied now by the operator."); return Ok(new { ok = done }); });
        app.MapPost("/api/op/servers/switch-cancel", (HttpContext h) => { Op(h); Write(h); var stay = rt.LiveMatchLabel(); var done = rt.CancelPendingSwitch(); return Ok(new { ok = done, label = stay }); });
        app.MapPost("/api/op/servers/{id}/secret", async (HttpContext h, string id) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            if (ClientRuntime.PlainHttpRisk(rt.Servers.Get(id).MatchUrl) is { } risk && b.GetValueOrDefault("confirmPlainHttp") != "true")
                throw new ApiException(409, "plain_http", risk);
            var active = rt.SetServerSecret(id, b.GetValueOrDefault("tagSecret") ?? "");
            return Ok(new { ok = true, active, pending = active && rt.PendingMatchSwitch is not null });
        });
        app.MapPost("/api/op/servers/{id}/secret/clear", (HttpContext h, string id) => { Op(h); Write(h); var active = rt.ClearServerSecret(id); return Ok(new { ok = true, active, pending = active && rt.PendingMatchSwitch is not null }); });
        app.MapPost("/api/op/servers/{id}/edit", async (HttpContext h, string id) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            var e = rt.Servers.Get(id);
            var url = b.GetValueOrDefault("matchUrl");
            if (!string.IsNullOrWhiteSpace(url) && !HttpsFirst.SameUrl(url, e.MatchUrl) && ServerBook.Key(e.MatchUrl) == ServerBook.Key(rt.Config.Config.Matchmaking.MatchUrl))
                throw new ApiException(409, "active", "Switch to another server before changing the active server's address.");
            rt.Servers.Update(id, b.GetValueOrDefault("label"), b.GetValueOrDefault("region"), url);
            // "Use the plain HTTP address anyway": the one HTTPS choice. Unticked is Auto (HTTPS whenever the server offers it).
            if (b.GetValueOrDefault("plainHttp") is { Length: > 0 } ph)
            {
                var want = string.Equals(ph, "true", StringComparison.OrdinalIgnoreCase) ? HttpsFirst.ModeHttp : HttpsFirst.ModeAuto;
                var have = HttpsFirst.NormalizeMode(rt.Servers.Get(id).HttpsMode);
                if (want == HttpsFirst.ModeHttp ? have != HttpsFirst.ModeHttp : have == HttpsFirst.ModeHttp)
                    await rt.SetHttpsModeAsync(id, want, h.RequestAborted);
            }
            return Ok(new { ok = true, httpsNote = rt.HttpsNote });
        });
        app.MapPost("/api/op/servers/{id}/remove", (HttpContext h, string id) =>
        {
            Op(h); Write(h);
            var e = rt.Servers.Get(id);
            if (ServerBook.Key(e.MatchUrl) == ServerBook.Key(rt.Config.Config.Matchmaking.MatchUrl)) throw new ApiException(409, "active", "Switch to another server before removing the active one.");
            rt.Servers.Remove(id); return Ok(new { ok = true });
        });
        app.MapGet("/api/op/update", (HttpContext h) =>
        {
            Op(h);
            var inst = Exvs2.CardServer.Core.Config.AppInstall.FromEnvironment();
            return Ok(new { settings = rt.Settings.Update, status = rt.Updater?.Status, view = ClientUpdateView.Update(rt, true), selfUpdate = rt.Updater is not null, package = inst.KindName, updateCommand = inst.UpdateCommand, updateHint = inst.UpdateHintEnglish });
        });
        // [2026-12-10 update banner] hide the top banner for this version until the Client starts again
        app.MapPost("/api/op/update/banner/dismiss", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var e = await Body<UpdateBannerDismiss>(h);
            rt.DismissUpdateBanner(e.Version);
            rt.NotifyChanged();
            return Ok(new { ok = true, updateBanner = rt.UpdateBanner() });
        });
        app.MapPost("/api/op/update/check", async (HttpContext h) =>
        {
            Op(h); Write(h);
            if (rt.Updater is null) throw new ApiException(409, "no_updater", "Updates aren't available for this copy (not an installed release build).");
            await rt.CheckForUpdateNowAsync(h.RequestAborted);
            return Ok(rt.Updater.Status);
        });
        app.MapPost("/api/op/update/install", (HttpContext h) => { Op(h); Write(h); var why = rt.InstallUpdate(); if (why is not null) throw new ApiException(409, "update", why); return Ok(new { ok = true, restarting = true }); });
        // [2026-12-02] what blocks an update right now: other Clients, cabs, the LM (named), or another Client operation. Also what a
        // launcher should call before it starts an installer / updater of its own.
        app.MapGet("/api/op/update/preflight", (HttpContext h) =>
        {
            Op(h);
            var (procs, other) = rt.UpdateBlockers(freshScan: true);
            var busy = rt.Busy();
            return Ok(new { ok = busy is null, busy, processes = procs.Select(b => new { kind = b.Kind.ToString().ToLowerInvariant(), pid = b.Pid, text = b.Text }), other, waiting = rt.UpdateWaitArmed });
        });
        // "Wait until closed": apply the ready update by itself once every cab, the LM and other Clients are closed.
        app.MapPost("/api/op/update/wait", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await h.Request.ReadFromJsonAsync<Dictionary<string, bool>>() ?? new();
            rt.SetUpdateWait(b.GetValueOrDefault("on"));
            return Ok(new { ok = true, waiting = rt.UpdateWaitArmed });
        });
        app.MapPost("/api/op/update/hook/install", (HttpContext h) => { Op(h); Write(h); var why = rt.InstallHookUpdate(); if (why is not null) throw new ApiException(409, "update", why); return Ok(new { ok = true, restarting = false }); });
        // [2026-12-05 hook lock] Before Play: is the Client or hook behind? Cached update status and local files only (no network), so it
        // answers at once; the page never waits long for it and starts the cabs anyway if it doesn't answer.
        app.MapGet("/api/op/play-check", (HttpContext h) =>
        {
            Op(h);
            var n = rt.OutOfDate(forPlay: true);
            return Ok(new { message = n?.Message, fix = n?.Fix });
        });
        // [2026-12-05 hook lock] One-click hook fix (the notice's and the Play prompt's Update button).
        app.MapPost("/api/op/hook/update-now", (HttpContext h) =>
        {
            Op(h); Write(h);
            var why = rt.FixOutOfDateHook();
            if (why is not null) throw new ApiException(409, "hook_update", why);
            return Ok(new { ok = true, message = Local.GameFiles.HookFreshness.FixedMessage });
        });
        app.MapPost("/api/op/update/hook/revert", (HttpContext h) => { Op(h); Write(h); var why = rt.RevertHookUpdate(); if (why is not null) throw new ApiException(409, "update", why); return Ok(new { ok = true }); });
        app.MapPost("/api/op/update/revert", (HttpContext h) => { Op(h); Write(h); var why = rt.RevertUpdate(); if (why is not null) throw new ApiException(409, "update", why); return Ok(new { ok = true, restarting = true }); });
        app.MapPost("/api/op/restart", (HttpContext h) => { Op(h); Write(h); rt.RestartSoon(); return Ok(new { ok = true, restarting = true }); });
        // "Restart card server" on the status page: check first (what is running), then restart only the card server.
        app.MapGet("/api/op/cardserver/restart-check", (HttpContext h) => { Op(h); var r = rt.RestartCheck(); return Ok(new { warnings = r.Warnings, cabRunning = r.CabRunning, matchLikely = r.MatchLikely, openCabs = r.OpenCabs, cabSession = r.OpenCabs > 0 ? RestartRisk.OpenCabsWarning(r.OpenCabs) : r.CabRunning ? RestartRisk.CabSessionNote : null }); });
        app.MapPost("/api/op/cardserver/restart", async (HttpContext h) => { Op(h); Write(h); await NeedConfirm(h, rt.RestartCheck().ConfirmText("Restart the card server?")); rt.RestartCardServerManually(WebSecurity.Loopback(h) ? "the web UI on this PC" : "the web UI (operator)"); return Ok(new { ok = true, restarting = true }); });

        // ---- game folders ----
        // [2026-11-19] item 34: every usable local IPv4, VPN / virtual adapters labelled (Auto skips them unless the cabs are there).
        object LanChoices()
        {
            try
            {
                var folders = rt.FolderLanHints();
                var mode = rt.Settings.Lm.Mode;
                return LmLanPick.EnumerateCached().Where(LmLanPick.Usable).GroupBy(c => c.Address.ToString()).Select(g => g.First())
                    .OrderBy(LmLanPick.IsVirtual).Select(c =>
                    {
                        var ip = c.Address.ToString();
                        var used = LmLanPick.UsedByLabel(folders, ip);
                        var virt = LmLanPick.IsVirtual(c);
                        return new { ip, name = c.Interface + (virt ? ", VPN/virtual" : "") + (used is null ? "" : " · " + used), @virtual = virt, usedBy = used, warn = LmLanPick.ClashWarning(mode, folders, ip) };
                    }).ToList();
            }
            catch (Exception) { return Array.Empty<object>(); }
        }
        IResult G(Func<object> f) { try { return Ok(f()); } catch (GameFolderException ex) { throw new ApiException(400, "game_folder", ex.Message); } }
        app.MapGet("/api/op/games", (HttpContext h) =>
        {
            Op(h);
            return G(() =>
            {
                var lm = rt.Lm.Status();
                // [2026-11-19] lmnfig.ini's IpAddress is the real LM's own setting. It matters (and is compared, also with
                // SnowLauncher's LM_IpAddress) only when the built-in LM is Off or "another LM or relay is already running".
                var mode = rt.Settings.Lm.Mode;
                var realLm = mode is Exvs2.CardServer.Local.Lm.LmMode.Off or Exvs2.CardServer.Local.Lm.LmMode.Official or Exvs2.CardServer.Local.Lm.LmMode.Lite or Exvs2.CardServer.Local.Lm.LmMode.Custom || rt.Parity.Settings.ExternalLm;
                var states = rt.Games.List().Select(f => SafeState(rt, f)).Select(x => x is GameFolderState gs && !realLm
                    ? gs with { SnowOutOfSync = gs.SnowOutOfSync.Where(k => k != "LM_IpAddress").ToList() } : x).ToList();
                IReadOnlyCollection<string> local;
                try { local = Exvs2.CardServer.Local.Lm.LmLanPick.EnumerateCached().Select(c => c.Address.ToString()).ToHashSet(); } catch { local = Array.Empty<string>(); }
                var ok = states.OfType<GameFolderState>().ToList();
                var ipChecks = ok.ToDictionary(f => f.Name, f => IpCheck.Check(f.PcbIp, f.LmIp, local, lm.LanIp, lm.State == Exvs2.CardServer.Local.Lm.LmState.Running, ok.Where(o => o.Name != f.Name).Select(o => o.PcbIp), realLm, f.SnowLmIp));
                return new
                {
                    folders = states, ipChecks, realLm,
                    // [2026-11-20 auto-install] hook DLL per folder, for the Game folders page's "Patches" pill
                    hooks = ok.ToDictionary(f => f.Name, f => { var o = rt.Hooks.Read(f.Path); return new { installed = o.DllPresent, enabled = o.Enabled, ini = o.IniPresent }; }),
                    options = new { resolutions = GameOptions.Resolutions, openingSkips = GameFolderService.OpeningScreenSkipValues, keys = GameOptions.KeyNames, keyboardFields = GameOptions.KeyboardFields, controllerFields = GameOptions.ControllerFields, testMenu = TestMenuOptions.All.Select(o => new { key = o.Key, group = o.Group, setting = o.Setting, min = o.Min, max = o.Max, kind = o.Kind, help = o.Help }), testMenuOmitted = TestMenuOptions.Omitted.Select(x => new { item = x.Item, reason = x.Reason }) },
                    thisPc = $"127.0.0.1:{ctx.GameListen?.IPEndPoint?.Port ?? 28080}", lanIp = lm.LanIp,
                    lanChoices = LanChoices(),
                    // [2026-12-03] per-cab address dropdown: this PC's own addresses, local-only ones, the stand-in LM's address
                    knownIps = ClientLmQuickStart.KnownIpsByCab(rt, ok, lm.LanIp),
                    // [2026-11-21] per-cab matchmaking server
                    match = rt.Parity.Match.FolderViews(), matchDefault = rt.Parity.Match.DefaultChoice(),
                    matchServers = rt.Parity.Match.ServerChoices(), matchSplitWarning = rt.Parity.Match.SplitWarning(),
                    lanHint = ClientLanHint.View(rt),
                };
            });
        });
        app.MapPost("/api/op/games/add", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<Dictionary<string, string>>(h);
            return G(() =>
            {
                var e = rt.Games.Add(b.GetValueOrDefault("path") ?? "", b.GetValueOrDefault("name"));
                // [2026-11-20 item 14] full dev menu + #6/#27 on by default; "devMenu": "0" opts this folder out
                string? dev = null;
                if (b.GetValueOrDefault("devMenu") is not ("0" or "false" or "off"))
                    try { dev = rt.Games.DevMenuDefaults(e.Id); } catch (GameFolderException ex) { dev = "Dev menu defaults not set: " + ex.Message; }
                // [2026-11-23] TEST menu Free play, opt-in only ("freePlay": "1"); omitted or "0" leaves the folder as it is
                string? freePlay = null;
                if (b.GetValueOrDefault("freePlay") is "1" or "true" or "on")
                    try { freePlay = rt.Games.FreePlayDefaults(e.Id); } catch (GameFolderException ex) { freePlay = "Free play not set: " + ex.Message; }
                // The hook DLL is always installed when this Client has a bundled hook (required for online play).
                // "hook": "0" / Setup "no patches" still copies the DLL but turns the optional QoL patches off.
                // "1" installs even when the saved choice is none (all on then); no "hook" = follow the saved switches.
                object? hook = null;
                var choice = rt.Settings.HookPatches ?? new HookPatchChoice();
                var hookArg = b.GetValueOrDefault("hook");
                var wantSwitches = hookArg is "0" or "false" or "off" ? false : hookArg is "1" or "true" or "on" ? true : choice.Install;
                IReadOnlyDictionary<string, bool>? switches = !wantSwitches
                    ? HookDllSettings.Known.ToDictionary(k => k.Key, _ => false)
                    : choice.Any ? choice.Switches() : null;
                var r = rt.Hooks.AutoInstall(e.Path, switches, rt.Parity.Cabs.Hooks);
                (r.State is "skipped" or "error" ? (Action<string, string>)rt.Log.Warn : rt.Log.Info)("patches", $"{e.Name}: {r.Message}");
                hook = new { state = r.State, message = r.Message, keptIni = r.KeptIni };
                // [2026-12-02 item 1] write this folder's cab / LM / card-server addresses (no typing, no leftover values)
                var addr = ClientLmQuickStart.AutoAddresses(rt, e);
                if (addr.State != "ok") _ = Task.Run(() => rt.Lm.FollowLmIniAsync());   // the LM IP follows the new folder's lmnfig.ini
                _ = rt.Games.EnsureSeats();
                return new { e.Id, e.Name, e.Path, e.LaunchWithPlay, devMenu = dev, freePlay, hook, cardNote = rt.Games.LastCardNote,
                    message = rt.Games.LastAddMessage, replaced = rt.Games.LastAddMessage is not null,
                    addresses = new { state = addr.State, message = addr.Message, fix = addr.QuickStartFix ? "/setup/quick" : null } };
            });
        });
        // [2026-11-30] Opt-in copy of local stats onto this cab's Client card. Never writes card.ini or a public board row.
        async Task<IResult> CopyCardStats(HttpContext h)
        {
            Op(h); Write(h); var b = await Body<Dictionary<string, string>>(h);
            return G(() =>
            {
                var name = (b.GetValueOrDefault("name") ?? b.GetValueOrDefault("id") ?? "").Trim();
                if (name.Length == 0) throw new ApiException(400, "name", "Pick a game folder.");
                var cards = rt.Server?.Context.Cards ?? throw new ApiException(503, "card", "The card server is not running.");
                var r = rt.Games.CopyFolderStatsToClientCard(name, cards, rt.Server.Context.Config.Config);
                if (!r.Ok) throw new ApiException(400, "card", r.Message);
                rt.Log.Info("gamefolders", r.Message);
                return new { ok = true, message = r.Message, backup = (string?)null, copiedStats = r.CopiedStats };
            });
        }
        app.MapPost("/api/op/games/copy-card-stats", (Delegate)CopyCardStats);
        app.MapPost("/api/op/games/replace-card", (Delegate)CopyCardStats);
        app.MapPost("/api/op/games/client-card", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<Dictionary<string, string>>(h);
            return G(() =>
            {
                var name = (b.GetValueOrDefault("name") ?? b.GetValueOrDefault("id") ?? "").Trim();
                if (name.Length == 0) throw new ApiException(400, "name", "Pick a game folder.");
                var raw = (b.GetValueOrDefault("useClientCard") ?? b.GetValueOrDefault("on") ?? "").Trim().ToLowerInvariant();
                var on = raw is "1" or "true" or "on" or "yes";
                var off = raw is "0" or "false" or "off" or "no";
                if (!on && !off) throw new ApiException(400, "useClientCard", "Set useClientCard to on or off.");
                rt.Games.SetUseClientCard(name, on);
                var st = rt.Games.State(name);
                return new { ok = true, id = st is GameFolderState s ? s.Id : name, useClientCard = on, clientCardMasked = st is GameFolderState g ? g.ClientCardMasked : null };
            });
        });
        app.MapPost("/api/op/games/browse", async (HttpContext h) =>
        {
            Op(h); Write(h);
            if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", "The folder picker only opens on this PC. Type the full path instead.");
            return Ok(await rt.BrowseGameFolderAsync(h.RequestAborted));
        });
        // [2026-11-19] In-page path browser: the fallback when the native picker can't open (another device, or the
        // Client window isn't up). Operator only; lists folder and file NAMES of one folder (no contents, no sizes of
        // other users' data), so the operator can click to a path instead of typing it.
        app.MapGet("/api/op/fs/list", (HttpContext h) => { Op(h); if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", "The path list only opens on this PC."); return Ok(PathBrowser.List(h.Request.Query["path"].ToString())); });
        // Native folder/file picker for any data-browse box (pictures, LM exe, patches, server.json, …).
        app.MapPost("/api/op/fs/browse", async (HttpContext h) =>
        {
            Op(h); Write(h);
            if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", "The picker only opens on this PC. Type the full path instead.");
            var b = await Body<Dictionary<string, string>>(h);
            return Ok(await rt.BrowsePathAsync(b.GetValueOrDefault("kind"), h.RequestAborted));
        });
        // Old card server import: native .db file picker (or folder picker) on this PC's window.
        app.MapPost("/api/op/import/browse", async (HttpContext h) =>
        {
            Op(h); Write(h);
            if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", "The file picker only opens on this PC. Type the full path instead.");
            var b = await Body<Dictionary<string, string>>(h);
            var kind = string.Equals(b.GetValueOrDefault("kind"), "folder", StringComparison.OrdinalIgnoreCase) ? OldServerPick.Folder : OldServerPick.Database;
            return Ok(await rt.BrowseOldServerAsync(kind, h.RequestAborted));
        });
        // [2026-11-19] Rename a game folder's display label (by stable id). The folder on disk is never renamed.

        // [2026-11-21] Existing sibling cab folders next to a path (EXVS2IB_V29, _P2, _P3, …), for Setup and Game folders.
        app.MapPost("/api/op/games/siblings", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            return G(() =>
            {
                var raw = (b.GetValueOrDefault("path") ?? b.GetValueOrDefault("folder") ?? "").Trim().Trim('"');
                if (raw.Length == 0) throw new ApiException(400, "path", "Pick a game folder first.");
                string path = raw;
                try { path = rt.Games.Find(raw).Path; } catch (GameFolderException) { }
                if (!Path.IsPathFullyQualified(path) && !Path.IsPathRooted(path))
                    throw new ApiException(400, "path", "Use the full path of a game folder.");
                var listed = rt.Games.List().ToList();
                bool Same(string a, string b) => string.Equals(CabRunningCheck.Norm(a), CabRunningCheck.Norm(b));
                var sibs = NewCabSlots.ExistingSiblings(path, listed.Select(f => f.Path));
                var found = sibs.Select(x =>
                {
                    var e = listed.FirstOrDefault(f => Same(f.Path, x.Path));
                    return new { path = x.Path, name = x.Name, listed = x.Listed, id = e?.Id, display = e?.Name ?? x.Name };
                }).ToList();
                return new { baseName = sibs.FirstOrDefault().Name ?? Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), found, unlisted = found.Count(x => !x.listed) };
            });
        });
        app.MapPost("/api/op/games/rename", async (HttpContext h) => { Op(h); Write(h); var b = await Body<Dictionary<string, string>>(h); return G(() => { var e = rt.Games.Rename(b.GetValueOrDefault("id") ?? b.GetValueOrDefault("name") ?? "", b.GetValueOrDefault("newName") ?? ""); return new { ok = true, e.Id, e.Name }; }); });
        app.MapPost("/api/op/games/match-server", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            var assigned = G(() =>
            {
                var name = b.GetValueOrDefault("id") ?? b.GetValueOrDefault("name") ?? "";
                var server = b.GetValueOrDefault("serverId") ?? "";
                return rt.Parity.Match.Assign(name, server);
            });
            try { await rt.Moderation.OnceAsync(h.RequestAborted); } catch (OperationCanceledException) { throw; } catch (Exception) { }
            return assigned;
        });
        // List only: never unlink data/mods or delete anything in the cab folder. Use /api/op/linked/undo for that, with confirm.
        app.MapPost("/api/op/games/remove", async (HttpContext h) => { Op(h); Write(h); var b = await Body<Dictionary<string, string>>(h); return G(() => { var e = rt.Games.Find(b.GetValueOrDefault("id") ?? b.GetValueOrDefault("name") ?? ""); rt.Games.Remove(e.Id); rt.NotifyChanged(); return new { ok = true, id = e.Id, name = e.Name }; }); });
        app.MapPost("/api/op/games/remove-missing", (HttpContext h) => { Op(h); Write(h); return G(() => { var gone = rt.Games.RemoveMissing(); if (gone.Count > 0) rt.NotifyChanged(); return new { ok = true, count = gone.Count, removed = gone.Select(x => new { x.Id, x.Name }).ToList() }; }); });
        app.MapPost("/api/op/games/preview", async (HttpContext h) => { Op(h); Write(h); var b = await Body<PreviewBody>(h); return G(() => { var edit = b.Edit ?? new GameFolderEdit(); ClientLmQuickStart.SyncLmWithCabEdit(rt, b.Name ?? "", edit); return rt.Games.Preview(b.Name ?? "", edit); }); });
        app.MapPost("/api/op/games/apply", async (HttpContext h) => { Op(h); Write(h); var b = await Body<Dictionary<string, string>>(h); return G(() => { var r = rt.Games.Apply(b.GetValueOrDefault("id") ?? ""); ClientLmQuickStart.SyncLmAfterApply(rt); return r; }); });
        app.MapPost("/api/op/games/undo", async (HttpContext h) => { Op(h); Write(h); var b = await Body<Dictionary<string, string>>(h); return G(() => rt.Games.Undo(b.GetValueOrDefault("name") ?? "")); });
        app.MapPost("/api/op/data/import", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            return G(() =>
            {
                var allowed = PreviousClientData.Find(rt.Config.DataDir, Path.GetDirectoryName(rt.Config.Path));
                var path = b.GetValueOrDefault("path") ?? "";
                if (path.Length == 0)
                {
                    var name = b.GetValueOrDefault("name") ?? "";
                    path = allowed.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))?.Path
                        ?? throw new GameFolderException("Pick a previous Client folder from the list.");
                }
                var msg = PreviousClientData.Import(path, rt.Config.DataDir, Path.GetDirectoryName(rt.Config.Path), allowed);
                return new { ok = true, message = msg, tablesMissing = !Exvs2.CardServer.Core.Game.GameTables.IsAvailable(ctx.Config.Config.GameData.TablesPath) };
            });
        });

        // [2026-11-22] Or the operator picks a gamedata-defaults.json file (from an earlier Client, a backup, another PC):
        // checked like the server reads it, then written to the path the server reads. An existing file is kept as .bak.
        app.MapPost("/api/op/data/tables-file", async (HttpContext h) =>
        {
            Op(h); Write(h);
            if (h.Request.ContentLength is > MaxTablesFile) throw new ApiException(413, "file", "That file is too large to be gamedata-defaults.json.");
            var b = await Body<Dictionary<string, string>>(h);
            var json = b.GetValueOrDefault("json") ?? "";
            if (json.Length == 0) throw new ApiException(400, "file", "Choose a gamedata-defaults.json file.");
            var problems = Exvs2.CardServer.Core.Game.GameTables.Validate(json);
            if (problems.Count > 0)
                throw new ApiException(400, "file", "That file can't be used as gamedata-defaults.json: " + string.Join("; ", problems) + ".");
            var dest = Exvs2.CardServer.Core.Game.GameTables.ResolvePath(ctx.Config.Config.GameData.TablesPath);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            Exvs2.CardServer.Local.GameFiles.SidecarBackup.WriteIfChanged(dest, System.Text.Encoding.UTF8.GetBytes(json));
            Exvs2.CardServer.Core.Game.GameTables.ClearCache();
            rt.Log.Info("data", "gamedata-defaults.json was added from a file the operator picked.");
            return Ok(new { ok = true, message = "gamedata-defaults.json was added. Cabs pick it up the next time they start.", tablesMissing = !Exvs2.CardServer.Core.Game.GameTables.IsAvailable(ctx.Config.Config.GameData.TablesPath) });
        });

        // ---- exe patches (private files only; operator; only while that cab is closed) ----
        IResult P(Func<object> f)
        {
            try { return Ok(f()); }
            catch (ExePatchException ex) { throw new ApiException(400, "exe_patch", ex.Message); }
            catch (GameFolderException ex) { throw new ApiException(400, "game_folder", ex.Message); }
        }
        app.MapGet("/api/op/patches", (HttpContext h) =>
        {
            Op(h);
            return P(() => new
            {
                patchesDir = rt.Patches.PatchesDir,
                defaultDir = ExePatchService.DefaultPatchesDir(rt.Config.DataDir),
                patches = rt.Patches.ListPatches(),
                folders = rt.Patches.ListFolderStatus(),
                // [2026-11-20] hook DLL switches per folder (xinput-hook.ini), keyed by folder name
                hooks = rt.Games.List().ToDictionary(g => g.Name, g => rt.Hooks.Read(g.Path)),
                hookShipped = rt.Hooks.HasShipped,
                // [2026-12-02 items 14-16] the shared netcode profile is shown read-only unless an operator unlocked it
                netcodeLocked = rt.Hooks.LockNetcode,
                netcodeProfile = HookDllSettings.NetcodeProfile.Select(kv => new { key = kv.Key, value = kv.Value }).ToList(),   // a list: dictionary keys would be camel-cased
            });
        });
        app.MapPost("/api/op/patches/hook-set", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            return P(() =>
            {
                var g = rt.Games.Find(b.GetValueOrDefault("name") ?? "");
                var key = b.GetValueOrDefault("key") ?? "";
                var msg = b.ContainsKey("value")
                    ? rt.Hooks.SetValue(g.Path, key, b.GetValueOrDefault("value") ?? "")
                    : rt.Hooks.Set(g.Path, key, b.GetValueOrDefault("on") is "1" or "true" or "on");
                rt.Log.Info("patches", $"{g.Name}: {msg}");
                return new { ok = true, message = msg };
            });
        });
        // [2026-11-27 ping overlay] one ping overlay key written to every cab's xinput-hook.ini (each backed up first)
        app.MapPost("/api/op/patches/hook-set-all", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            return P(() =>
            {
                var key = b.GetValueOrDefault("key") ?? "";
                var value = b.ContainsKey("value") ? b.GetValueOrDefault("value") ?? "" : b.GetValueOrDefault("on") is "1" or "true" or "on" ? "1" : "0";
                var games = rt.Games.List().ToList();
                if (games.Count == 0) throw new GameFolderException("No game folders yet. Add one under Game folders first.");
                var res = rt.Hooks.SetEverywhere(games.Select(g => (g.Name, g.Path)), key, value);
                foreach (var r in res) rt.Log.Info("patches", $"{r.Folder}: {r.Message}");
                var bad = res.Where(r => !r.Ok).ToList();
                var msg = bad.Count == 0
                    ? $"{key} saved in every cab's xinput-hook.ini ({res.Count}). Running cabs use it after they restart."
                    : $"{key} saved in {res.Count - bad.Count} of {res.Count} cabs. Not saved: " + string.Join("; ", bad.Select(r => r.Folder + ": " + r.Message));
                return new { ok = bad.Count == 0, message = msg, results = res.Select(r => new { folder = r.Folder, ok = r.Ok, message = r.Message }) };
            });
        });
        app.MapPost("/api/op/patches/hook-install", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            return P(() =>
            {
                var g = rt.Games.Find(b.GetValueOrDefault("name") ?? "");
                var msg = rt.Hooks.Install(g.Path);
                rt.Log.Info("patches", $"{g.Name}: {msg}");
                return new { ok = true, message = msg };
            });
        });
        app.MapPost("/api/op/patches/dir", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            rt.SetPatchesDir(b.GetValueOrDefault("path"));
            return Ok(new { ok = true, patchesDir = rt.Patches.PatchesDir });
        });
        app.MapPost("/api/op/patches/import", async (HttpContext h) =>
        {
            Op(h); Write(h);
            if (h.Request.HasFormContentType)
            {
                var form = await h.Request.ReadFormAsync();
                var file = form.Files["file"] ?? form.Files.FirstOrDefault();
                if (file is null || file.Length == 0) throw new ApiException(400, "exe_patch", "Choose a patch file to import.");
                if (file.Length > ExePatchFormat.MaxFileBytes) throw new ApiException(400, "exe_patch", "The patch file is larger than 1 MB.");
                using var ms = new MemoryStream();
                await file.CopyToAsync(ms);
                return P(() => rt.Patches.Import(file.FileName, ms.ToArray()));
            }
            var b = await Body<PatchImportBody>(h);
            if (!string.IsNullOrWhiteSpace(b.Path))
            {
                if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", "Importing from a path only works on this PC.");
                return P(() => rt.Patches.ImportFromPath(b.Path!));
            }
            if (string.IsNullOrWhiteSpace(b.FileName) || string.IsNullOrWhiteSpace(b.Content))
                throw new ApiException(400, "exe_patch", "Upload a patch file, or give a full path on this PC.");
            byte[] raw;
            try { raw = Convert.FromBase64String(b.Content.Trim()); }
            catch (FormatException) { raw = System.Text.Encoding.UTF8.GetBytes(b.Content); }
            return P(() => rt.Patches.Import(b.FileName!, raw));
        });
        app.MapPost("/api/op/patches/apply", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<PatchApplyBody>(h);
            return P(() => rt.Patches.Apply(b.Name ?? "", b.Patches ?? Array.Empty<string>()));
        });
        // No built-in fingerprint knows this exe: the operator can vouch for it (hash and size only are kept).
        app.MapPost("/api/op/patches/mark-original", async (HttpContext h) => { Op(h); Write(h); var b = await Body<Dictionary<string, string>>(h); return P(() => rt.Patches.MarkOriginal(b.GetValueOrDefault("name") ?? "")); });
        app.MapPost("/api/op/patches/undo", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            return P(() => rt.Patches.Undo(b.GetValueOrDefault("name") ?? "", b.GetValueOrDefault("target")));
        });
        app.MapPost("/api/op/patches/remove", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            return P(() => { rt.Patches.RemoveImported(b.GetValueOrDefault("id") ?? ""); return new { ok = true }; });
        });

        // ---- import from the old card server (docs/OLD-DB-IMPORT.md): preview, import with a backup first, undo ----
        // Operator-only bulk action. Reads only a private copy of the old database; never an operator card-edit path.
        // [2026-12-02 item 3] every card from an old server lands on a NEW card id on this Client (kept in the saved-card
        // list for Cabs › Swap), so the old id's public row is never taken over or duplicated.
        OldDbImport Importer(List<(string OldAccess, string Uid)>? links = null)
        {
            var saved = new CardSwapper(rt.Config.DataDir, () => rt.Games.List(), new CabRunningCheck(), c => ClientMultiCab.OnServer(ctx, c), store: rt.Games.CabCards);
            return new(ctx.Cards, ctx.BackupDir, (level, text) => { if (level == "warn") rt.Log.Warn("import", text); else rt.Log.Info("import", text); })
            {
                Fresh = rt.ImportKeepsCardIdsForTests ? null : new OldDbImport.FreshCards((a, c) => saved.Taken(new CardIdentity(a, c)), (label, a, c) => saved.AddMinted(label + " (imported)", new CardIdentity(a, c)),
                    rt.Config.Config.Cards.PilotIdMin, rt.Config.Config.Cards.PilotIdMax,
                    links is null ? null : (access, uid) => { lock (links) links.Add((access, uid)); }),
            };
        }
        static OldDbImport.Request Req(ImportBody b) => new() { Path = b.Path, ServerId = b.ServerId, OldConfig = b.OldConfig, Overwrite = b.Overwrite };
        IResult I(Func<object> f)
        {
            try { return Ok(f()); }
            catch (LegacyImportException ex) { throw new ApiException(400, "import", OldDbImport.Mask(ex.Message)); }
            catch (Microsoft.Data.Sqlite.SqliteException ex) { throw new ApiException(400, "import", "The database could not be read (SQLite error " + ex.SqliteErrorCode + ")."); }
            catch (IOException ex) { throw new ApiException(400, "import", "The file could not be read: " + ex.GetType().Name + "."); }
            catch (UnauthorizedAccessException) { throw new ApiException(400, "import", "Windows refused access to that file or folder."); }
        }
        // [2026-11-19] Remember where the old server lives so the card editor can find its pictures (CardImages).
        void RememberOldServer(string? p)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p.Trim('"'))) return;
                var dir = Path.GetFullPath(p.Trim('"'));
                if (File.Exists(dir)) dir = Path.GetDirectoryName(dir)!;
                if (!Directory.Exists(dir) || rt.Settings.OldServerFolder == dir) return;
                rt.Settings.OldServerFolder = dir; rt.Settings.Save(rt.Config.DataDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        IResult RunImport(HttpContext h, ImportBody b)
        {
            bool setup = !rt.Settings.SetupComplete;
            RememberOldServer(b.Path);
            if (!b.Apply) return I(() =>
            {
                var imp = Importer();
                var sum = imp.Preview(Req(b), setup);
                // [2026-11-20] Are this PC's cabs' cards in it? card.ini is read here; only masked codes go to the page.
                if (sum.Kind == "old-server") imp.CheckCabCards(sum, b.Path?.Trim('"'), CabCardCodes());
                return sum;
            });
            if (rt.ImportBlocked() is { } why) throw new ApiException(409, "busy", $"Not now: {why} Cards must not change during an import.");
            rt.Importing = true;
            try
            {
                return I(() =>
                {
                    var links = new List<(string OldAccess, string Uid)>();
                    var sum = Importer(links).Import(Req(b), setup);
                    // [2026-12-06] a closed cab that still holds an imported card's old card file gets the imported card
                    if (links.Count > 0) sum.SwappedCabs = ImportedCardLinks.AutoSwap(rt, ctx, links).Swapped;
                    return sum;
                });
            }
            finally { rt.Importing = false; }
        }
        // [2026-12-06] "Link again": cards an earlier build already imported on a new identity learn their old access code
        // (same old server data, read only), and closed cabs holding that old card file get the imported card.
        IResult LinkAgain(ImportBody b)
        {
            var path = string.IsNullOrWhiteSpace(b.Path) ? rt.Settings.OldServerFolder : b.Path;
            if (string.IsNullOrWhiteSpace(path)) throw new ApiException(400, "import", "Pick the old card server's folder first.");
            if (rt.Importing) throw new ApiException(409, "busy", "Not now: an import is running.");
            b.Path = path;
            RememberOldServer(path);
            return I(() =>
            {
                var links = new List<(string OldAccess, string Uid)>();
                var sum = Importer(links).Link(Req(b));
                var swap = links.Count > 0 ? ImportedCardLinks.AutoSwap(rt, ctx, links) : new ImportedCardLinks.Outcome(new(), 0, 0);
                return new { ok = true, linked = sum.LinkedOldCodes, notImported = sum.LinkNotImported, unmatched = sum.LinkUnmatched, swapped = swap.Swapped, open = swap.Open, kept = swap.Kept };
            });
        }
        IEnumerable<(string Cab, string? AccessCode)> CabCardCodes()
        {
            foreach (var g in rt.Games.List())
            {
                string? code = null;
                try { var ini = Path.Combine(g.Path, "card.ini"); if (File.Exists(ini)) code = IniText.Parse(File.ReadAllBytes(ini)).Get("card", "accessCode"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (!string.IsNullOrWhiteSpace(code)) yield return (g.Name, code);
            }
        }
        // [2026-11-20] When an import may run: one row per condition, for the Import page's checklist (no IPs or codes).
        app.MapGet("/api/op/import/ready", (HttpContext h) =>
        {
            Op(h);
            var checks = rt.ImportChecks();
            return Ok(new { ok = checks.All(c => c.Ok), idleSeconds = rt.Lm.IdleSeconds, reason = rt.ImportBlocked(),
                checks = checks.Select(c => new { id = c.Id, label = c.Label, ok = c.Ok, detail = c.Detail, retryInSeconds = c.RetryInSeconds }) });
        });
        app.MapPost("/api/op/import/preview", async (HttpContext h) => { Op(h); Write(h); var b = await Body<ImportBody>(h); b.Apply = false; return RunImport(h, b); });
        app.MapPost("/api/op/import", async (HttpContext h) => { Op(h); Write(h); var b = await Body<ImportBody>(h); return RunImport(h, b); });
        app.MapPost("/api/op/import/link", async (HttpContext h) => { Op(h); Write(h); var b = await Body<ImportBody>(h); return LinkAgain(b); });
        app.MapGet("/api/op/import/undo", (HttpContext h) =>
        {
            Op(h);
            var imp = Importer();
            var u = imp.LastImport();
            return Ok(new { available = u is not null, backup = u?.Backup, importedAt = u?.ImportedAt, cardsChangedSince = u?.CardsChangedSince ?? 0, summary = u?.LastSummary,
                backups = imp.Backups().Select(x => new { name = x.Name, at = x.At, bytes = x.Bytes }) });
        });
        app.MapPost("/api/op/import/undo", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<UndoBody>(h);
            if (rt.Busy() is { } why) throw new ApiException(409, "busy", $"Not now: {why}.");
            rt.Importing = true;
            try { return I(() => { var (restored, saved) = Importer().Undo(b.Force); return new { ok = true, restored, savedCurrentAs = saved }; }); }
            finally { rt.Importing = false; }
        });

        // ---- card server port (item 24, 2026-11-19): check, plan folder updates, save, restart only the card server ----
        app.MapGet("/api/op/settings/port", (HttpContext h, int? port) => { Op(h); return G(() => CardServerPort.Plan(rt, port ?? CardServerPort.Current(rt))); });
        app.MapPost("/api/op/settings/port", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<PortBody>(h);
            if (rt.Importing) throw new ApiException(409, "busy", "Not now: an import is running.");
            if (!b.Confirm && rt.RestartCheck().ConfirmText("Change the card server port? The card server restarts.") is { } portWhy) throw new ApiException(409, "confirm", portWhy);
            CardServerPort.Result r; Func<Task> restart;
            try { (r, restart) = CardServerPort.Change(rt, b.Port, b.Folders ?? new()); }
            catch (GameFolderException ex) { throw new ApiException(400, "port", ex.Message); }
            _ = Task.Run(async () => { await Task.Delay(400); await restart(); });
            return Ok(r);
        });

        // ---- card owner ----
        app.MapPost("/api/card/login", async (HttpContext h) =>
        {
            Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            string? access = b.GetValueOrDefault("accessCode"), chip = b.GetValueOrDefault("chipId");
            var fromFolder = false;
            if (b.GetValueOrDefault("folder") is { Length: > 0 } folder)
            {
                // Only from this PC: read card.ini server-side; the values never go to the browser.
                if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", "That sign-in only works on this PC.");
                var f = rt.Games.List().FirstOrDefault(x => x.Id == folder) ?? rt.Games.List().FirstOrDefault(x => x.Name == folder) ?? throw new ApiException(400, "folder", "No such game folder.");
                // The card this cab actually uses (the Client card when that is on; otherwise card.ini)
                CardIdentity? ident = null;
                if (rt.Games.CabCards.Get(f.Id) is { UseClientCard: true }) ident = rt.Games.CabCards.Identity(f.Id);
                if (ident is { Valid: true })
                {
                    access = ident.AccessCode; chip = ident.ChipId;
                }
                else
                {
                    var ini = Path.Combine(f.Path, "card.ini");
                    if (!File.Exists(ini)) throw new ApiException(400, "card_ini", "That game folder has no card.ini.");
                    var doc = IniText.Parse(File.ReadAllBytes(ini));
                    access = doc.Get("card", "accessCode"); chip = doc.Get("card", "chipId");
                }
                fromFolder = true;
            }
            // [2026-11-19] Typed sign-in needs only the access code (like the previous card server); a chip id, if sent, is ignored.
            if (fromFolder)
            {
                if (string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(chip) || access.Length > 64 || chip.Length > 64) throw new ApiException(400, "card_ini", "That game folder's card.ini has no access code or chip id.");
                var cardId = sec.LoginOwner(h, access, chip, uid => ctx.Cards.FindByUid(uid) is { } c ? (c.CardId, c.Key) : null, sayUnregistered: true);
                try { ctx.Cards.NoteAccessCode(cardId, access); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // index cards made before access-code sign-in
            }
            else
            {
                if (string.IsNullOrWhiteSpace(access)) throw new ApiException(400, "card", "Enter your card's access code.");
                if (access.Length > 64) throw new ApiException(400, "card", "That doesn't look like an access code.");
                var pin = b.GetValueOrDefault("pin");
                if (pin?.Length > CardPins.MaxLength) throw new ApiException(400, "card", "That PIN is too long.");
                sec.LoginOwnerByAccessCode(h, access, code => ctx.Cards.FindByAccessCode(code), pin);
            }
            // A forgotten sign-in is only hidden from the list; signing in again puts it back.
            try { rt.Games.Vault.ShowOnSignIn(access, chip); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { }
            return Ok(new { ok = true });
        });
        var owner = new CardOwnerService(ctx.Cards, ctx.Rooms, TimeProvider.System);
        OwnerSession Me(HttpContext h) => sec.OwnerSession(h) ?? throw new ApiException(401, "signed_out", "Sign in with your card first.");
        app.MapGet("/api/card/me", (HttpContext h) => Ok(owner.Get(Me(h))));
        app.MapGet("/api/card/results", (HttpContext h) => Ok(owner.Results(Me(h), 30)));
        // [2026-11-27 plan §9.3] optional card PIN: only the signed-in owner of the card sets or removes it
        app.MapGet("/api/card/pin", (HttpContext h) => Ok(new { set = sec.Pins.Has(Me(h).CardId) }));
        app.MapPost("/api/card/pin", async (HttpContext h) =>
        {
            Write(h);
            var me = Me(h);
            var b = await Body<Dictionary<string, string>>(h);
            sec.Pins.Change(me.CardId, b.GetValueOrDefault("current"), b.GetValueOrDefault("next"));
            rt.Log.Info("card", string.IsNullOrEmpty(b.GetValueOrDefault("next")) ? "A card owner removed their card PIN." : "A card owner set a card PIN.");
            return Ok(new { set = sec.Pins.Has(me.CardId) });
        });
        app.MapPost("/api/card/name", async (HttpContext h) => { Write(h); var b = await Body<RenameBody>(h); return Ok(owner.Rename(Me(h), b.Name, b.Revision)); });
        app.MapGet("/api/card/folders", (HttpContext h) => Ok(WebSecurity.Loopback(h) ? rt.Games.List().Where(f => File.Exists(Path.Combine(f.Path, "card.ini"))).Select(f => (object)new { id = f.Id, name = f.Name }) : Array.Empty<object>()));
        ClientCardSwitch.Map(app, rt, ctx);

        ClientParity.Map(app, rt, ctx);
        ClientArrange.Map(app, rt);   // [2026-11-27] Cabs › Arrange windows
        ClientShell.Map(app, rt);     // [2026-12-01] Home: what the old Client window showed and did
        ClientCardReader.Map(app, rt); // [2026-12-06] swap in a supported bngrw.dll already on this PC, and restore
        TabHub.Map(app, rt);   // [2026-11-22] one web UI tab
        ClientBinds.Map(app, rt, ctx);
        ClientCardEditor.Map(app, rt, ctx);
        CardImages.Map(app, rt);
        ClientLmIp.Map(app, rt, ctx);
        ClientMultiCab.Map(app, rt, ctx);
        ClientCardVault.Map(app, rt, ctx);   // [2026-12-05] Your cards + hook card handoff
        ClientCardReveal.Map(app, rt, ctx);   // [2026-12-10] "Show access code" on Cards in cabs (this PC only)
        ClientLanHint.Map(app, rt);
        ClientLmQuickStart.Map(app, rt);
        SetupHookStep.Map(app, rt);
        HookOptionsWeb.Map(app, rt);
        ClientSeats.Map(app, rt, ctx);
        ClientRooms.Map(app, rt, ctx);
        ClientFriends.Map(app, rt, ctx);
        ClientStats.Map(app, rt, ctx);
        ClientI18n.Map(app, rt, ctx);
        ClientLogExport.Map(app, rt);   // [2026-11-29] log export zip
        ClientSecrets.Map(app, rt);   // [2026-11-27 plan §7]
        ClientSkins.Map(app, rt);
        ClientMotion.Map(app, rt);
        ClientLeaderboards.Map(app, rt, ctx);
        ClientProfiles.Map(app, rt, ctx);   // [2026-11-22 profiles]
        ClientCardPlay.Map(app, rt, ctx);
        ClientFailedMatches.Map(app, rt, ctx);
        ClientNetDiag.Map(app, rt);
        ClientCurrentRoom.Map(app, rt, ctx);
        ClientUploads.Map(app, rt, ctx);
        EventWeb.Map(app, rt, ctx);

        // ---- API errors, anything else under /api ----
        app.Map("/api/{**rest}", (HttpContext h) => ApiJson.Error(h, 404, "not_found", "Not found."));   // same {"error":code,"message"} shape as every other error
    }

    private static object SafeState(ClientRuntime rt, GameFolderEntry f)
    {
        try { return rt.Games.State(f.Id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new { id = f.Id, name = f.Name, path = f.Path, exists = false, missing = true, error = "Can't read this folder: " + ex.GetType().Name }; }
    }

    /// <summary>[2026-11-22 tag keys] A saved server's key status for the pages: a word, a sentence, and whether the
    /// saved secret is this Client's own key or a pasted shared one. Never the key or the secret.</summary>
    public sealed class KeyRevokeBody
    {
        public List<string>? Ids { get; set; }
        public bool IncludeInUse { get; set; }
    }

    private static object KeyView(ClientRuntime rt, string id)
    {
        var st = rt.TagKeys.StatusFor(id);
        return new { status = st.Word, message = st.Message, kind = st.Word switch { "own-key" => "own-key", "shared" => "shared", "env" => "env", _ => rt.Servers.HasSecret(id) ? (TagKeyClientKind(rt, id)) : null } };
    }

    private static string TagKeyClientKind(ClientRuntime rt, string id) =>
        Exvs2.CardServer.Core.Matchmaking.TagKeyClient.IsOwnKey(rt.Servers.ReadSecret(id)) ? "own-key" : "shared";


    private static string? PendingMatchUrl(ClientRuntime rt)
    {
        try
        {
            var p = rt.Config.Path;
            if (p is null || !File.Exists(p)) return null;
            var n = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(p), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return n?["matchmaking"]?["matchUrl"]?.GetValue<string>();
        }
        catch { return null; }
    }

    static object HubLmRow(Exvs2.CardServer.Local.Lm.HubLmView l) => new
    {
        id = l.Id, name = l.Name, description = l.Description, used = l.Used, free = l.Free,
        maxCabs = l.MaxCabs, shared = l.Shared, isDefault = l.IsDefault, joined = l.Joined,
    };

    public sealed class HubLmsBody { public string? Host { get; set; } public int? Port { get; set; } public string? Token { get; set; } public string? Auth { get; set; } public string? PassUrl { get; set; } public string? HubKey { get; set; } }
    public sealed class SwitchLmBody { public string? Lm { get; set; } public bool Confirm { get; set; } }
    public sealed class PreviewBody { public string? Name { get; set; } public GameFolderEdit? Edit { get; set; } }
    public sealed class ImportBody { public string? Path { get; set; } public int? ServerId { get; set; } public string? OldConfig { get; set; } public bool Apply { get; set; } public bool Overwrite { get; set; } }
    public sealed class UndoBody { public bool Force { get; set; } }
    public sealed class RenameBody { public string? Name { get; set; } public long? Revision { get; set; } }
    public sealed class PatchImportBody { public string? Path { get; set; } public string? FileName { get; set; } public string? Content { get; set; } }
    public sealed class PatchApplyBody { public string? Name { get; set; } public string[]? Patches { get; set; } }

    /// <summary>[2026-12-10 update banner] Body of POST /api/op/update/banner/dismiss.</summary>
    public sealed class UpdateBannerDismiss { public string? Version { get; set; } }
}
