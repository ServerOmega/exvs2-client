using System.Net.NetworkInformation;
using System.Text.Json;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-21] Multi-cab on one PC: linked cab folders (Game folders), the card swapper and Multi-cab IPs (Cabs).
/// Operator only. Card secrets never leave the server: pages, responses and the log only get masked ids ("•••• 1234").
/// </summary>
public static class ClientMultiCab
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static IResult Ok(object o) => Results.Json(o, Json);
    private static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }
    public sealed class LinkedBody { public string? Main { get; set; } public int Count { get; set; } = 1; public List<string>? Paths { get; set; } public string? Folder { get; set; } public bool Confirm { get; set; } }
    public sealed class CardBody { public string? Folder { get; set; } public string? Id { get; set; } public string? Label { get; set; } public string? Name { get; set; } public long? CardId { get; set; } }
    public sealed class NetBody { public bool FixSkip { get; set; } public bool ConvertDhcp { get; set; } }

    private static T G<T>(Func<T> f)
    {
        try { return f(); }
        catch (GameFolderException ex) { throw new ApiException(400, "game_folder", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ApiException(409, "io", "Windows refused a file step: " + ex.Message); }
    }

    /// <summary>True when the card server already has this card (by access code or by the card's key).</summary>
    public static bool OnServer(ServerContext ctx, CardIdentity c)
    {
        try
        {
            if (ctx.Cards.FindByAccessCode(c.AccessCode).Count > 0) return true;
            return ctx.Cards.FindByUid(CardKeys.Derive(c.AccessCode, c.ChipId).Uid) is not null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { return true; }   // can't tell: treat as taken
    }

    /// <summary>[2026-12-05] Ends every open card session for this card on the card server (a swap or undo just moved it).
    /// Returns how many ended; a card the server doesn't have yet has none.</summary>
    public static int EndSessionsOf(ServerContext ctx, CardIdentity c)
    {
        try
        {
            var rec = ctx.Cards.FindByUid(CardKeys.Derive(c.AccessCode, c.ChipId).Uid);
            return rec is null ? 0 : ctx.Cards.EndSessions(rec.CardId);
        }
        catch (ArgumentException) { return 0; }
    }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        var running = new CabRunningCheck();
        var linked = new LinkedCabFolders(running: running);
        var cards = new CardSwapper(rt.Config.DataDir, () => rt.Games.List(), running, c => OnServer(ctx, c), store: rt.Games.CabCards, endSessions: c => EndSessionsOf(ctx, c), nameOf: c => ClientCardNames.ServerNameOf(ctx, c));
        var ips = new MultiCabIps(rt.Config.DataDir);
        app.MapGet("/multicab.js", () => ClientWeb.Static(ClientWeb.Asset("multicab.js"), "text/javascript; charset=utf-8"));

        GameFolderEntry Folder(string? idOrName) => rt.Games.List().FirstOrDefault(f => f.Id == idOrName) ?? rt.Games.List().FirstOrDefault(f => f.Name == idOrName)
            ?? throw new ApiException(400, "folder", "No such game folder.");
        List<GameFolderState> States() => rt.Games.List().Select(e => { try { return rt.Games.State(e.Name); } catch (GameFolderException) { return null; } }).OfType<GameFolderState>().ToList();

        // ---------- linked cab folders ----------
        LinkedCabFolders.Leftover LeftoverOf(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ApiException(400, "leftover", "Pick a half-made cab folder.");
            var all = LinkedCabFolders.FindLeftovers(rt.Games.List().Select(f => f.Path));
            var hit = all.FirstOrDefault(x => LinkedCabFolders.SamePath(x.Path, path) || LinkedCabFolders.SamePath(x.CabPath, path)
                || x.Name.Equals(path, StringComparison.OrdinalIgnoreCase) || x.CabName.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (hit is null) throw new ApiException(400, "leftover", "No half-made cab folder matches that path.");
            return hit;
        }
        object LeftoverJson(LinkedCabFolders.Leftover x) => new { path = x.Path, name = x.Name, cabPath = x.CabPath, cabName = x.CabName, bytes = x.Bytes };

        app.MapGet("/api/op/linked", (HttpContext h) =>
        {
            Op(h);
            return Ok(new {
                folders = rt.Games.List().Select(f => new { id = f.Id, name = f.Name, path = f.Path, missing = GameFolderService.IsMissing(f), exeFound = File.Exists(Exvs2.CardServer.Local.Parity.CabLauncher.ExeIn(f.Path)), badge = !Directory.Exists(f.Path) ? "missing" : !File.Exists(Exvs2.CardServer.Local.Parity.CabLauncher.ExeIn(f.Path)) ? "exe missing" : linked.Badge(f.Path) }),
                leftovers = LinkedCabFolders.FindLeftovers(rt.Games.List().Select(f => f.Path)).Select(LeftoverJson).ToList(),
            });
        });

        object PreviewFor(GameFolderEntry main, int count)
        {
            if (count is < 1 or > 8) throw new ApiException(400, "count", "Make 1 to 8 cabs at a time.");
            var states = States();
            var mainState = states.FirstOrDefault(s => s.Id == main.Id);
            var paths = NewCabSlots.Paths(main.Path, rt.Games.List().Select(f => f.Path), count);
            var present = LocalIps();
            var newIps = NewCabSlots.Ips(mainState?.PcbIp, states.SelectMany(s => new[] { s.PcbIp, s.LmIp }).Concat(present), paths.Count);
            var newSeats = NewCabSlots.Seats(states.Select(s => s.Terminal), paths.Count);
            var cabs = paths.Select((p, i) =>
            {
                var plan = linked.Preview(main.Path, p);
                return new
                {
                    path = p, name = Path.GetFileName(p), ok = plan.Ok, problems = plan.Problems, notes = plan.Notes, convert = plan.Convert,
                    copyBytes = plan.CopyBytes, sharedBytes = plan.SharedBytes, freedLaterBytes = plan.FreedLaterBytes,
                    ip = i < newIps.Count ? newIps[i] : null, seat = i < newSeats.Count ? newSeats[i] : (int?)null,
                    counts = new { copy = plan.Steps.Count(s => s.Kind == LinkedCabFolders.Kind.Copy), link = plan.Steps.Count(s => s.Kind == LinkedCabFolders.Kind.Link), moveAside = plan.Steps.Count(s => s.Kind == LinkedCabFolders.Kind.MoveAside) },
                    steps = plan.Steps.Where(s => s.Kind != LinkedCabFolders.Kind.MakeDir).OrderByDescending(s => s.Kind == LinkedCabFolders.Kind.Link).ThenByDescending(s => s.Bytes).Take(40)
                        .Select(s => new { kind = s.Kind.ToString().ToLowerInvariant(), path = s.RelPath, bytes = s.Bytes, target = s.Kind == LinkedCabFolders.Kind.Link ? s.Target : null }),
                };
            }).ToList();
            var problems = new List<string>();
            if (paths.Count < count) problems.Add($"Only {paths.Count} free folder name{(paths.Count == 1 ? "" : "s")} next to the main folder.");
            if (newIps.Count < paths.Count) problems.Add("Not enough free cab IPs on the main cab's network (or the main cab has no IP in config.ini).");
            if (newSeats.Count < paths.Count) problems.Add("Not enough free seats (an LM has 16).");
            return new { main = new { id = main.Id, name = main.Name, path = main.Path, ip = mainState?.PcbIp }, cabs, problems,
                ok = problems.Count == 0 && cabs.All(c => c.ok) && cabs.Count > 0 };
        }

        app.MapPost("/api/op/linked/preview", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<LinkedBody>(h);
            return Ok(G(() => PreviewFor(Folder(b.Main), b.Count)));
        });

        app.MapPost("/api/op/linked/create", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<LinkedBody>(h);
            var main = Folder(b.Main);
            return Ok(G(() =>
            {
                var states = States();
                var mainState = states.First(s => s.Id == main.Id);
                var paths = NewCabSlots.Paths(main.Path, rt.Games.List().Select(f => f.Path), b.Count);
                if (b.Paths is { Count: > 0 } asked && !asked.Select(CabRunningCheck.Norm).SequenceEqual(paths.Select(CabRunningCheck.Norm)))
                    throw new ApiException(409, "changed", "The folders changed since the preview. Preview again.");
                var newIps = NewCabSlots.Ips(mainState.PcbIp, states.SelectMany(s => new[] { s.PcbIp, s.LmIp }).Concat(LocalIps()), paths.Count);
                var newSeats = NewCabSlots.Seats(states.Select(s => s.Terminal), paths.Count);
                if (paths.Count < b.Count || newIps.Count < paths.Count || newSeats.Count < paths.Count) throw new ApiException(409, "slots", "Not enough free folders, IPs or seats. Preview again.");
                var plans = paths.Select(p => linked.Preview(main.Path, p)).ToList();
                if (plans.FirstOrDefault(p => !p.Ok) is { } bad) throw new ApiException(409, "refused", $"{Path.GetFileName(bad.Cab)}: {string.Join(" ", bad.Problems)}");
                var made = new List<object>();
                for (var i = 0; i < plans.Count; i++)
                {
                    var (view, card) = cards.AddRandom(Path.GetFileName(plans[i].Cab) + " card");
                    linked.Apply(plans[i], () => card);
                    var e = rt.Games.Add(plans[i].Cab, Path.GetFileName(plans[i].Cab));
                    try { rt.Parity.Cabs.InheritProfile(e.Name, main.Name); } catch (Exception) { }   // [2026-11-28] Linux: the new cab starts with the main cab's runner
                    string ipSeat;
                    try
                    {
                        var pv = rt.Games.Preview(e.Name, new GameFolderEdit { PcbIp = newIps[i], Terminal = newSeats[i], RandomizeSerial = true });
                        var r = string.IsNullOrEmpty(pv.Id) ? null : rt.Games.Apply(pv.Id);
                        ipSeat = r is null || r.Ok ? $"IP {newIps[i]}, seat {newSeats[i]}" : "IP and seat not set: " + r.Message;
                    }
                    catch (GameFolderException ex) { ipSeat = "IP and seat not set: " + ex.Message; }
                    rt.Log.Info("multicab", $"made linked cab '{e.Name}' from '{main.Name}': data and mods linked, new card {view.Masked}, {ipSeat}");
                    made.Add(new { id = e.Id, name = e.Name, path = e.Path, card = view.Masked, ip = newIps[i], seat = newSeats[i], ipSeat });
                }
                _ = Task.Run(() => rt.Lm.FollowLmIniAsync());
                return new { ok = true, made, tinyWall = made.Count > 0 ? "If you use TinyWall (or another firewall that allows programs by path), allow each new cab's vsac29_Release.exe." : null };
            }));
        });

        app.MapPost("/api/op/linked/undo", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<LinkedBody>(h);
            var f = Folder(b.Folder);
            return Ok(G(() =>
            {
                // Separate from Remove: taking a cab off the list must never unlink data/mods.
                if (!b.Confirm)
                    throw new ApiException(409, "confirm",
                        $"This removes the data and mods links inside '{f.Name}'. It does not take the cab off the list. If this cab has no own copy of those folders, it will not be able to start. The main folder's files are not touched.");
                var said = linked.Unlink(f.Path);
                rt.Log.Info("multicab", $"'{f.Name}': links removed ({string.Join(" ", said)}). Card data on the card server is untouched.");
                return new { ok = true, message = said.Count > 0 ? string.Join(" ", said) + " Cards on the card server are untouched." : "This folder has no links." };
            }));
        });

        app.MapPost("/api/op/linked/cleanup", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<LinkedBody>(h);
            return Ok(G(() =>
            {
                var left = LeftoverOf(b.Folder);
                linked.CleanLeftover(left.Path);
                rt.Log.Info("multicab", $"removed leftover '{left.Name}'");
                return new { ok = true, message = $"Removed the half-made folder {left.Name}. Your real cab folders were not touched." };
            }));
        });

        app.MapPost("/api/op/linked/resume", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<LinkedBody>(h);
            var main = Folder(b.Main);
            return Ok(G(() =>
            {
                var left = LeftoverOf(b.Folder);
                var states = States();
                var mainState = states.FirstOrDefault(s => s.Id == main.Id) ?? throw new ApiException(400, "folder", "The main folder has no cab settings yet.");
                var newIps = NewCabSlots.Ips(mainState.PcbIp, states.SelectMany(s => new[] { s.PcbIp, s.LmIp }).Concat(LocalIps()), 1);
                var newSeats = NewCabSlots.Seats(states.Select(s => s.Terminal), 1);
                if (newIps.Count < 1 || newSeats.Count < 1) throw new ApiException(409, "slots", "Not enough free IPs or seats. Preview again.");
                if (Directory.Exists(left.CabPath) && Directory.EnumerateFileSystemEntries(left.CabPath).Any())
                    throw new ApiException(409, "exists", left.CabName + " already exists and is not empty.");
                linked.CleanLeftover(left.Path);
                var plan = linked.Preview(main.Path, left.CabPath);
                if (!plan.Ok) throw new ApiException(409, "refused", left.CabName + ": " + string.Join(" ", plan.Problems));
                var (view, card) = cards.AddRandom(left.CabName + " card");
                linked.Apply(plan, () => card);
                var e = rt.Games.Add(plan.Cab, left.CabName);
                string ipSeat;
                try
                {
                    var pv = rt.Games.Preview(e.Name, new GameFolderEdit { PcbIp = newIps[0], Terminal = newSeats[0], RandomizeSerial = true });
                    var r = string.IsNullOrEmpty(pv.Id) ? null : rt.Games.Apply(pv.Id);
                    ipSeat = r is null || r.Ok ? $"IP {newIps[0]}, seat {newSeats[0]}" : "IP and seat not set: " + r.Message;
                }
                catch (GameFolderException ex) { ipSeat = "IP and seat not set: " + ex.Message; }
                rt.Log.Info("multicab", $"resumed linked cab '{e.Name}' from '{main.Name}': data and mods linked, new card {view.Masked}, {ipSeat}");
                _ = Task.Run(() => rt.Lm.FollowLmIniAsync());
                return new { ok = true, made = new[] { new { id = e.Id, name = e.Name, path = e.Path, card = view.Masked, ip = newIps[0], seat = newSeats[0], ipSeat } },
                    tinyWall = "If you use TinyWall (or another firewall that allows programs by path), allow each new cab's vsac29_Release.exe.",
                    message = $"Created {e.Name} ({ipSeat}, card {view.Masked})." };
            }));
        });

        // ---------- card swapper ----------
        object Sessions() => ctx.Cards.OpenSessions()
            .Where(s => s.CardId is not null)
            .Select(s => new { cardId = s.CardId, name = ctx.Cards.FindById(s.CardId!.Value)?.Name })
            .ToList();
        object CardsView() => new { cards = cards.List(), cabs = cards.Cabs(), sessions = Sessions() };
        app.MapGet("/api/op/cards/saved", (HttpContext h) => { Op(h); return Ok(G(CardsView)); });
        app.MapPost("/api/op/cards/add-current", async (HttpContext h) => { Op(h); Write(h); var b = await Body<CardBody>(h); return Ok(G(() => { var v = cards.AddCurrent(Folder(b.Folder).Id, b.Label); rt.Log.Info("cards", $"saved the card in {v.InCab} ({v.Masked}) as '{v.Label}'"); return CardsView(); })); });
        // [2026-12-07] A new card is named by the player and registered at once: its name is its in-game name, so the game has
        // nothing left to ask for when the card is first used.
        app.MapPost("/api/op/cards/add-random", async (HttpContext h) => { Op(h); Write(h); var b = await Body<CardBody>(h); return Ok(G(() =>
        {
            var name = ClientCardNames.Check(b.Name ?? b.Label);
            var (v, card) = cards.AddRandom(name);
            var registered = false;
            try { registered = ClientCardNames.Register(ctx, card, name); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { rt.Log.Warn("cards", "Couldn't register the new card: " + ex.GetType().Name); }
            rt.Log.Info("cards", $"new card {v.Masked} made as '{name}'" + (registered ? " and registered" : ", not registered yet"));
            return new { cards = cards.List(), cabs = cards.Cabs(), sessions = Sessions(), name, registered,
                message = registered ? $"“{name}” is ready. Use it in a cab to play." : $"“{name}” is saved, but it isn't registered yet, so the game will ask you to set it up." };
        })); });
        app.MapPost("/api/op/cards/rename", async (HttpContext h) => { Op(h); Write(h); var b = await Body<CardBody>(h); return Ok(G(() =>
        {
            var card = cards.Load().FirstOrDefault(x => x.Id == (b.Id ?? ""))?.Card ?? throw new ApiException(404, "card", "That card isn't in the list.");
            var name = ClientCardNames.Rename(ctx, card, b.Name ?? b.Label);
            cards.RenameCard(card, name);
            try { rt.Games.Vault.Rename(rt.Games.Vault.Find(card)?.Id ?? "", name); } catch (GameFolderException) { }
            return CardsView();
        })); });
        app.MapPost("/api/op/cards/remove", async (HttpContext h) => { Op(h); Write(h); var b = await Body<CardBody>(h); return Ok(G(() => { cards.Remove(b.Id ?? ""); return CardsView(); })); });
        app.MapPost("/api/op/cards/unlock", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<CardBody>(h);
            return Ok(G(() =>
            {
                if (b.CardId is not long id || id <= 0) throw new ApiException(400, "card", "Pick a card to unlock.");
                if (ctx.Cards.FindById(id) is null) throw new ApiException(404, "card_gone", "This card is no longer on this server.");
                var n = ctx.Cards.EndSessions(id);
                ctx.Cards.Audit("operator", "card.unlock", id, "ended " + n + " cab session(s)");
                return new { ok = true, ended = n, view = CardsView() };
            }));
        });
        app.MapPost("/api/op/cards/swap", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<CardBody>(h);
            return Ok(G(() => { var f = Folder(b.Folder); if (running.RunningIn(f.Path) is null) CabSessions.EndForFolder(rt, f.Path); var r = cards.Swap(f.Id, b.Id ?? ""); rt.Log.Info("cards", r.Message); try { rt.SettleCardNames(force: true); } catch (Exception) { } return new { message = r.Message, view = CardsView() }; }));
        });
        app.MapPost("/api/op/cards/undo", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<CardBody>(h);
            return Ok(G(() => { var f = Folder(b.Folder); if (running.RunningIn(f.Path) is null) CabSessions.EndForFolder(rt, f.Path); var r = cards.Undo(f.Id); rt.Log.Info("cards", r.Message); return new { message = r.Message, view = CardsView() }; }));
        });

        // ---------- multi-cab IPs ----------
        List<CabIpNeed> Needs()
        {
            var n = new List<CabIpNeed>();
            foreach (var s in States())
            {
                if (!string.IsNullOrWhiteSpace(s.PcbIp)) n.Add(new(s.Name, s.PcbIp!.Trim(), s.Terminal, "cab"));
            }
            foreach (var s in States().Where(s => !string.IsNullOrWhiteSpace(s.LmIp)).GroupBy(s => s.LmIp!.Trim()))
                if (!n.Any(x => x.Ip == s.Key)) n.Add(new(string.Join(", ", s.Select(x => x.Name)), s.Key, null, "lm"));
            // [2026-11-25] one LM per cab: each cab's own LM address (client.json), only while that setting is on
            var lmSet = rt.Settings.Lm;
            if (lmSet.OneLmPerCab && lmSet.Mode is Exvs2.CardServer.Local.Lm.LmMode.Local or Exvs2.CardServer.Local.Lm.LmMode.Relay)
                foreach (var b in lmSet.CabLms ?? new())
                    if (Exvs2.CardServer.Local.Lm.LmLanPick.ParseV4(b.LmIp)?.ToString() is { } ip && !n.Any(x => x.Ip == ip)) n.Add(new(b.Folder + " (own LM)", ip, null, "lm"));
            return n;
        }
        // [2026-12-04] Multi-cab IPs are automatic. A cab address that is shared, missing or not an IPv4 address is replaced by a
        // free one before the plan is made (CabIpRepair picks it; Game folders writes it with a timestamped backup), so the section
        // never blocks on a clash. Only with two or more cabs: one cab keeps the player's own IP.
        string? fixLine = null;
        string? AutoFix(IReadOnlyList<PresentIp> present)
        {
            try
            {
                var lmIps = Needs().Where(n => n.Role == "lm").Select(n => n.Ip).Append(rt.Settings.Lm.LanIp);
                var r = CabIpAutoFix.Run(rt.Games, lmIps, present, m => rt.Log.Info("netip", m), m => rt.Log.Warn("netip", m));
                if (r.Line is not null) fixLine = r.Line;
            }
            catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException or ApiException)
            { rt.Log.Warn("netip", "Couldn't give every cab its own address: " + ex.Message); }
            return fixLine;
        }
        // [2026-11-28] Linux: the same switch through NetworkManager (see LinuxMultiCabIps); Windows keeps its PowerShell path.
        IReadOnlyList<Exvs2.CardServer.Local.Lm.LmLanCandidate> Adapters()
        {
            try { return Exvs2.CardServer.Local.Lm.LmLanPick.Enumerate(); }
            catch (Exception) { return Array.Empty<Exvs2.CardServer.Local.Lm.LmLanCandidate>(); }
        }
        object LinuxView()
        {
            var state = LinuxMultiCabIps.LoadState(rt.Config.DataDir);
            var adapters = Adapters();
            var fix = AutoFix(CabIpRepair.PresentFrom(adapters));
            var plan = LinuxMultiCabIps.Plan(Needs(), adapters, state);
            // "On" is only true while the addresses are really there (a reboot that dropped them, or a manual removal, turns it Off).
            var on = state.On && state.Added.Count > 0 && state.Added.All(a => plan.Rows.Any(r => r.Ip == a && r.State is "added" or "present"));
            var single = MultiCabIps.IsSingleCab(Needs());
            return new
            {
                windows = false, linux = true, supported = true, autoFix = fix, singleCab = single,
                status = new { on = single ? false : on, since = state.At, adapter = state.Adapter, added = state.Added, skipFixed = Array.Empty<string>(), dhcpConverted = false, note = (string?)null },
                plan = new { rows = plan.Rows.Select(r => new { folder = r.Folder, ip = r.Ip, seat = r.Seat, role = r.Role, state = r.State, note = r.Note }), toAdd = single ? Array.Empty<string>() : plan.ToAdd, problems = plan.Problems, notes = plan.Notes, skipFixCandidates = Array.Empty<string>(), dhcp = false, singleCab = single },
            };
        }
        bool CabsUp() { try { return rt.Parity.Cabs.RunningCount() > 0 || rt.Lm.Status().Cabs > 0; } catch { return false; } }
        app.MapGet("/api/op/netip", (HttpContext h) =>
        {
            Op(h);
            if (OperatingSystem.IsLinux()) return Ok(LinuxView());
            if (!OperatingSystem.IsWindows())
                return Ok(new { windows = false, supported = false, message = "Multi-cab IPs are Windows-only for now.", needs = Needs() });
            try
            {
                var nics = ips.ReadAdaptersCached(h.Request.Query.ContainsKey("fresh") ? TimeSpan.Zero : TimeSpan.FromSeconds(20));   // [2026-12-05] opening or refreshing Cabs doesn't run PowerShell every time
                var status = ips.GetStatus(nics);
                var fix = AutoFix(CabIpRepair.PresentFrom(nics));
                var plan = MultiCabIps.Plan(Needs(), nics, ips.LoadState(), convertDhcp: false);
                return Ok(new { windows = true, status, autoFix = fix, singleCab = plan.SingleCab, plan });
            }
            catch (InvalidOperationException ex) { throw new ApiException(500, "netip", ex.Message); }
        });
        app.MapPost("/api/op/netip/on", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<NetBody>(h);
            if (OperatingSystem.IsLinux())
            {
                if (MultiCabIps.IsSingleCab(Needs())) throw new ApiException(400, "netip", MultiCabIps.SingleCabNote);
                if (CabsUp()) throw new ApiException(409, "cab_running", LinuxMultiCabIps.CabRunning);
                var adaptersNow = Adapters();
                AutoFix(CabIpRepair.PresentFrom(adaptersNow));
                var plan = LinuxMultiCabIps.Plan(Needs(), adaptersNow, LinuxMultiCabIps.LoadState(rt.Config.DataDir));
                if (plan.Problems.Count > 0) throw new ApiException(400, "netip", plan.Problems[0]);
                if (plan.ToAdd.Count == 0 || plan.Adapter is null || LmLanPick.ParseV4(plan.Primary) is not { } primary) throw new ApiException(400, "nothing_to_add", LinuxMultiCabIps.NothingToAdd);
                var adds = plan.ToAdd.Select(a => LmLanPick.ParseV4(a)!).ToList();
                rt.Log.Info("netip", $"Multi-cab IPs On: adding {plan.ToAdd.Count} address(es) on {plan.Adapter} (no cab is running).");
                var o = await LmAddressSetup.ApplyManyAsync(plan.Adapter, primary, adds, plan.Prefix, Path.Combine(rt.Config.DataDir, "network-backups"), ClientLanHint.Run, ClientLanHint.HasAddress, ct: h.RequestAborted);
                if (o.Ok)
                {
                    var st = LinuxMultiCabIps.LoadState(rt.Config.DataDir);
                    foreach (var a in plan.ToAdd) if (!st.Added.Contains(a)) st.Added.Add(a);
                    st.On = true; st.At = DateTimeOffset.Now; st.Adapter = plan.Adapter; st.Prefix = plan.Prefix;
                    LinuxMultiCabIps.SaveState(rt.Config.DataDir, st);
                }
                rt.Log.Info("netip", "Multi-cab IPs On: " + (o.Ok ? o.Method + (o.Persistent ? ", saved" : "") + "." : "not added automatically."));
                if (o.Ok) await FollowAddressesAsync(rt);
                return Ok(new { ok = o.Ok, cancelled = false, message = o.Message, detail = o.Detail, command = o.Command, backup = o.BackupFile, method = o.Method, added = plan.ToAdd });
            }
            if (!OperatingSystem.IsWindows()) throw new ApiException(400, "windows_only", "Multi-cab IPs are Windows-only for now.");
            if (MultiCabIps.IsSingleCab(Needs())) throw new ApiException(400, "netip", MultiCabIps.SingleCabNote);
            var r = await Task.Run(() =>
            {
                try { AutoFix(CabIpRepair.PresentFrom(ips.ReadAdapters())); } catch (InvalidOperationException) { }   // TurnOn reads the adapters again and reports that itself
                return ips.TurnOn(Needs(), b.FixSkip, b.ConvertDhcp);
            });
            rt.Log.Info("netip", "Multi-cab IPs On: " + r.Message);
            if (r.Ok && !r.Cancelled) await FollowAddressesAsync(rt);
            return Ok(new { r.Ok, r.Cancelled, r.Message, r.Added, r.Skipped, r.Errors, autoFix = fixLine });
        });
        app.MapPost("/api/op/netip/off", async (HttpContext h) =>
        {
            Op(h); Write(h);
            if (MultiCabIps.IsSingleCab(Needs())) throw new ApiException(400, "netip", MultiCabIps.SingleCabNote);
            if (OperatingSystem.IsLinux())
            {
                if (CabsUp()) throw new ApiException(409, "cab_running", LinuxMultiCabIps.CabRunning);
                var st = LinuxMultiCabIps.LoadState(rt.Config.DataDir);
                if (!st.On || st.Added.Count == 0 || string.IsNullOrEmpty(st.Adapter)) return Ok(new { ok = true, cancelled = false, message = LinuxMultiCabIps.NotOn });
                var gone = st.Added.Select(a => LmLanPick.ParseV4(a)).OfType<System.Net.IPAddress>().ToList();
                rt.Log.Info("netip", $"Multi-cab IPs Off: removing the {gone.Count} address(es) On added (no cab is running).");
                var o = await LmAddressSetup.RemoveManyAsync(st.Adapter, gone, st.Prefix, Path.Combine(rt.Config.DataDir, "network-backups"), ClientLanHint.Run, ClientLanHint.HasAddress, ct: h.RequestAborted);
                if (o.Ok) LinuxMultiCabIps.SaveState(rt.Config.DataDir, new LinuxMultiCabState());
                rt.Log.Info("netip", "Multi-cab IPs Off: " + (o.Ok ? "removed." : "not removed automatically."));
                if (o.Ok) await FollowAddressesAsync(rt);
                return Ok(new { ok = o.Ok, cancelled = false, message = o.Message, detail = o.Detail, command = o.Command, backup = o.BackupFile });
            }
            if (!OperatingSystem.IsWindows()) throw new ApiException(400, "windows_only", "Multi-cab IPs are Windows-only for now.");
            var r = ips.TurnOff();
            rt.Log.Info("netip", "Multi-cab IPs Off: " + r.Message);
            if (r.Ok && !r.Cancelled) await FollowAddressesAsync(rt);
            return Ok(r);
        });
    }

    /// <summary>
    /// [2026-12-08] After Multi-cab IPs turned on or off, this PC's addresses changed. Match the cab and LM files to them (the
    /// network auto-setup) and move the built-in stand-in LM onto the LM address the cabs' lmnfig.ini files now name, so it
    /// doesn't keep listening on an address that is gone. Never while a cab's game is running.
    /// </summary>
    internal static async Task FollowAddressesAsync(ClientRuntime rt)
    {
        ClientAutoNetwork.InvalidateNetCache();
        bool cabsUp; try { cabsUp = rt.Parity.Cabs.RunningCount() > 0 || rt.Lm.Status().Cabs > 0; } catch { cabsUp = true; }
        if (cabsUp) return;
        try { await rt.AutoNetwork.RunAsync(user: false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { rt.Log.Warn("network", "Network check after Multi-cab IPs failed: " + ex.Message); }
        try { await rt.Lm.FollowLmIniAsync(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { rt.Log.Warn("lm", "The stand-in LM couldn't follow the new addresses: " + ex.Message); }
    }

    private static IEnumerable<string> LocalIps()
    {
        try { return NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Select(a => a.Address.ToString()).ToList(); }
        catch { return Array.Empty<string>(); }
    }
}
