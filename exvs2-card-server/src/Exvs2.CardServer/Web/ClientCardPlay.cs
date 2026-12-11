using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// Per-card combat stats, full battle history, and the CPU triad partner / course-score view. The Match history
/// page (<c>/history</c>) is the main place for the battle list and post-match summary; triad stays on My card.
/// Combat is the signed-in card, or any card when the operator asks for it.
/// </summary>
public static class ClientCardPlay
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        var play = new CardPlayData(ctx.Db);
        var combat = new CombatStats(ctx.Db);
        OwnerSession Owner(HttpContext h) => sec.OwnerSession(h) ?? throw new ApiException(401, "signed_out", "Sign in with your card first.");

        app.MapGet("/history", (HttpContext h) =>
        {
            if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) return Results.Redirect("/setup");
            return Results.Bytes(ClientWeb.Asset("history.html")!, "text/html; charset=utf-8");
        });
        app.MapGet("/history.js", () => ClientWeb.Static(ClientWeb.Asset("history.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/cardplay.js", () => ClientWeb.Static(ClientWeb.Asset("cardplay.js"), "text/javascript; charset=utf-8"));
        // [2026-11-22] date / "My matches" / player + suit search shared by Replays and Match history
        app.MapGet("/matchfilter.js", () => ClientWeb.Static(ClientWeb.Asset("matchfilter.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/cardplay.css", () => ClientWeb.Static(ClientWeb.Asset("cardplay.css"), "text/css; charset=utf-8"));

        // [2026-11-20] Cards the viewer may open on Match history: the signed-in card, or every card for the operator.
        app.MapGet("/api/card/history/cards", (HttpContext h) =>
        {
            var local = WebSecurity.Loopback(h);
            var me = sec.OwnerSession(h);
            if (!local && me is null) throw new ApiException(401, "signed_out", "Sign in with your card first (or open this page on the Client PC).");
            IEnumerable<(long Id, string Name, DateTimeOffset? Last)> rows;
            // this PC's operator can pick any card here; anyone else only sees the card they signed in with
            if (local)
                rows = ctx.Cards.List(null, 1, 200).Items.Select(c => (c.CardId, PlayerListClient.CleanName(c.Name) ?? "Card", c.LastPlayedAt));
            else
            {
                var c = ctx.Cards.FindById(me!.CardId);
                rows = c is null ? Array.Empty<(long, string, DateTimeOffset?)>() : new[] { (c.CardId, PlayerListClient.CleanName(c.Name) ?? "Card", c.LastPlayedAt) };
            }
            return Results.Json(new { you = me?.CardId, cards = rows.Select(c => new { id = c.Id, name = c.Name, lastPlayedAt = c.Last }) }, Json);
        });

        // [2026-11-24] you/teammate/opponent1/opponent2, from/to and mine search the full history (not only the newest 200),
        // then the page is the newest `limit` matches. Team and opponent name lists come from every battle, so the pickers stay complete.
        app.MapGet("/api/card/combat", (HttpContext h, int? limit, long? cardId, string? you, string? teammate, string? opponent1, string? opponent2,
            bool? youExact, bool? teammateExact, bool? opponent1Exact, bool? opponent2Exact, string? from, string? to, bool? mine,
            uint? youSuit, uint? teammateSuit, uint? opponent1Suit, uint? opponent2Suit, uint? stage, string? mode, string? rematch) =>
        {
            var local = WebSecurity.Loopback(h);
            var me = sec.OwnerSession(h);
            if (!local && me is null) throw new ApiException(401, "signed_out", "Sign in with your card first.");
            long id;
            if (cardId is { } asked && asked != 0)
            {
                if (!(local || me?.CardId == asked)) throw new ApiException(403, "not_yours", "That's another card's history.");
                id = asked;
            }
            else if (me is not null) id = me.CardId;
            else throw new ApiException(400, "pick_card", "Pick a card first.");
            if (ctx.Cards.FindById(id) is null) throw new ApiException(404, "not_found", "That card isn't on this Client.");
            var labels = FlairLabels.Load(rt.Config.DataDir);
            var take = Math.Clamp(limit ?? 50, 1, CombatStats.HistoryLimit);
            var report = combat.ForCard(id, take, allHistory: true);
            // [2026-12-06 room data] every suit id gets a name when any source knows it (image folder, labels, learned)
            var suitNames = SuitNames.All(rt);
            string Suit(uint sid) => SuitNames.Label(suitNames, sid);
            // [2026-12-06 room data] Rematch filter: "only" = rematches / return matches, "first" = first matches in a room
            var rematchQ = rematch is "only" or "first" ? rematch : null;
            // [2026-12-06 room data] replay links for this card's matches (operator, or the owner when owner downloads are on)
            var replays = new Dictionary<long, (string Folder, string File)>();
            if (sec.Operator(h) || (rt.Settings.ReplayDownloadsForOwners && me is not null && me.CardId == id))
            {
                try
                {
                    var cands = ReplayLinks.Load(ctx).Where(c => c.CardId == id).ToList();
                    if (cands.Count > 0)
                        foreach (var f in rt.Games.List())
                        {
                            ReplayFolder rf;
                            try { rf = ReplayStore.Read(f.Name, f.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                            foreach (var x in rf.Replays.Where(x => x.OnDisk))
                                foreach (var l in ReplayLinks.For(x, cands))
                                    replays.TryAdd(l.ResultId, (f.Name, x.File));
                        }
                }
                catch (Exception) { }
            }
            var cardName = PlayerListClient.CleanName(ctx.Cards.FindById(id)?.Name) ?? "Card";
            // [2026-11-23] player names for every seat, resolved at read time (nothing stored changes)
            var names = new HistoryNames(ctx, id, cardName, rt.Parity.Hidden.IsHidden, local && me is null, (room, at) => rt.Parity.Room.Snapshots.Find(room, at));
            object? Fx(CombatStats.Fighter? f, CombatStats.HistoryRow r, bool self = false) => F(f, Suit, f is null ? default : names.Of(f, r, self), f is null ? default : names.DropOf(f, r));
            var teamQ = new[] { new MatchTeamFilter.Query(you, youExact == true, youSuit ?? 0), new MatchTeamFilter.Query(teammate, teammateExact == true, teammateSuit ?? 0) };
            var foeQ = new[] { new MatchTeamFilter.Query(opponent1, opponent1Exact == true, opponent1Suit ?? 0), new MatchTeamFilter.Query(opponent2, opponent2Exact == true, opponent2Suit ?? 0) };
            var filtering = mine == true || !string.IsNullOrEmpty(from) || !string.IsNullOrEmpty(to)
                || teamQ.Any(q => q.Filled) || foeQ.Any(q => q.Filled) || stage is > 0 || !string.IsNullOrEmpty(mode) || rematchQ is not null;
            // [2026-11-28] Stage and Game mode filters (AND with the rest). The option lists below show only values that
            // exist in this card's history, each counted with every OTHER filter applied (like the player boxes).
            var stageCounts = new Dictionary<uint, int>();
            var modeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var myName = me is null ? "" : MatchTeamFilter.Norm(PlayerListClient.CleanName(ctx.Cards.FindById(me.CardId)?.Name));
            var teamCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var foeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            void Tally(Dictionary<string, int> d, string? label)
            {
                if (string.IsNullOrEmpty(label)) return;
                d[label] = d.GetValueOrDefault(label) + 1;
            }
            string? Label(HistoryNames.Named n, uint pilot)
            {
                if (n.Cpu || n.Hidden) return null;
                if (!string.IsNullOrEmpty(n.Name)) return n.Name;
                return pilot == 0 ? null : "Pilot #" + pilot.ToString(CultureInfo.InvariantCulture);
            }
            var rows = new List<object>();
            var matched = 0;
            var rematches = 0;
            var eligible = new List<MatchTeamFilter.Sides>();
            foreach (var r in report.History)
            {
                var mateN = r.Teammate is null ? default(HistoryNames.Named) : names.Of(r.Teammate, r, false);
                var foeNamed = r.Opponents.Select(o => (Fighter: o, Name: names.Of(o, r, false))).ToList();

                var team = new List<MatchTeamFilter.Player> { new(cardName, r.Self?.PilotId ?? 0, id, r.Self?.SuitId ?? r.SuitId) };
                if (r.Teammate is not null) team.Add(new(mateN.Name, r.Teammate.PilotId, 0, r.Teammate.SuitId));
                var foes = foeNamed.Select(f => new MatchTeamFilter.Player(f.Name.Name, f.Fighter.PilotId, 0, f.Fighter.SuitId)).ToList();
                if (filtering)
                {
                    if (!MatchTeamFilter.InDates(r.PlayedAt, from, to)) continue;
                    if (mine == true)
                    {
                        var isThisCard = me?.CardId == id;
                        var namedHere = !string.IsNullOrEmpty(myName) && foes.Concat(team.Skip(1)).Any(p => MatchTeamFilter.Norm(p.Name) == myName);
                        if (!isThisCard && !namedHere) continue;
                    }
                }
                var stageOk = stage is not > 0 || r.MapStageId == stage;
                var modeOk = string.IsNullOrEmpty(mode) || string.Equals(r.Mode, mode, StringComparison.Ordinal);
                var playersOk = !filtering || MatchTeamFilter.MatchTeams(team, foes, teamQ, foeQ);
                if (modeOk && playersOk && r.MapStageId > 0) stageCounts[r.MapStageId] = stageCounts.GetValueOrDefault(r.MapStageId) + 1;
                if (stageOk && playersOk && !string.IsNullOrEmpty(r.Mode)) modeCounts[r.Mode] = modeCounts.GetValueOrDefault(r.Mode) + 1;
                if (!stageOk || !modeOk) continue;
                if (r.Rematch) rematches++;
                if (rematchQ == "only" && !r.Rematch || rematchQ == "first" && r.Rematch) continue;
                eligible.Add(new MatchTeamFilter.Sides(team, foes));
                Tally(teamCounts, cardName);
                if (r.Teammate is not null) Tally(teamCounts, Label(mateN, r.Teammate.PilotId));
                foreach (var f in foeNamed) Tally(foeCounts, Label(f.Name, f.Fighter.PilotId));
                if (!playersOk) continue;
                matched++;
                if (rows.Count >= take) continue;
                rows.Add(new
                {
                    r.ResultId,
                    r.Kind,
                    r.Mode,
                    playedAt = r.PlayedAt,
                    r.Win,
                    r.StageId,
                    // [2026-11-24] the map (game stage id) for versus rows; 0 when StageId is a CPU route / scene number
                    r.MapStageId,
                    r.Score,
                    r.BurstType,
                    r.ElapsedSeconds,
                    r.SuitId,
                    suitName = Suit(r.SuitId),
                    r.GivenDamage,
                    r.TakenDamage,
                    r.NoDamage,
                    r.ExBurstDamage,
                    r.ClassTenWin,
                    self = Fx(r.Self, r, true),
                    teammate = Fx(r.Teammate, r),
                    opponents = r.Opponents.Select(o => Fx(o, r)),
                    r.Matchmaker,
                    // [2026-11-20 post-match summary] online rows: is there a network report to open
                    online = r.Kind == "vsm-on",
                    hasNet = r.HasNet,
                    ended = names.EndedDrop(r) ? "drop" : null,
                    // [2026-12-06 room data] a rematch / return match (the game's revenge count in this room)
                    rematch = r.Rematch,
                    revenge = r.Kind == "vsm-on" ? r.Revenge : 0u,
                    replay = replays.TryGetValue(r.ResultId, out var rp) ? new { folder = rp.Folder, file = rp.File } : null,
                });
            }
            IEnumerable<object> Catalog(Dictionary<string, int> d) =>
                d.OrderBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase).Select(kv => new { name = kv.Key, count = kv.Value });
            Dictionary<string, int> Suggest(bool forTeam, int skip) =>
                MatchTeamFilter.SuggestBox(eligible, teamQ, foeQ, forTeam, skip, false)
                    .ToDictionary(s => s.Label, s => s.Count, StringComparer.Ordinal);
            IEnumerable<object> SuitMenu(bool forTeam, int skip) =>
                MatchTeamFilter.SuggestBox(eligible, teamQ, foeQ, forTeam, skip, true, sid => Suit(sid))
                    .Select(o => new { id = o.SuitId, name = o.Label, count = o.Count });
            return Results.Json(new
            {
                totals = report.Totals,
                modes = report.Modes,
                suits = report.Suits.Select(s => new
                {
                    s.SuitId,
                    name = Suit(s.SuitId),
                    cost = (int?)null,
                    s.Battles,
                    s.Wins,
                    s.Losses,
                    s.WinRate,
                    s.Damage,
                    s.Taken,
                    s.AverageDamage,
                    s.AverageTaken,
                    lastPlayedAt = s.LastPlayedAt,
                }),
                history = rows,
                historyTotal = report.HistoryTotal,
                historyMatched = matched,
                rematches,
                teamPlayers = Catalog(teamCounts),
                opponentPlayers = Catalog(foeCounts),
                suggestYou = Catalog(Suggest(true, 0)),
                suggestTeammate = Catalog(Suggest(true, 1)),
                suggestOpponent1 = Catalog(Suggest(false, 0)),
                suggestOpponent2 = Catalog(Suggest(false, 1)),
                suitYou = SuitMenu(true, 0).ToList(),
                suitTeammate = SuitMenu(true, 1).ToList(),
                suitOpponent1 = SuitMenu(false, 0).ToList(),
                suitOpponent2 = SuitMenu(false, 1).ToList(),
                stages = stageCounts.OrderBy(kv => kv.Key).Select(kv => new { id = kv.Key, count = kv.Value }).ToList(),
                gameModes = modeCounts.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new { mode = kv.Key, count = kv.Value }).ToList(),
                cardId = id,
                cardName,
                you = me?.CardId == id,
            }, Json);
        });

        app.MapGet("/api/card/triad", (HttpContext h) =>
        {
            var me = Owner(h);
            return Results.Json(play.Get(me.CardId, Legacy(ctx.Db, me.CardId)), Json);
        });

        app.MapPost("/api/card/triad/partner", async (HttpContext h) =>
        {
            if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI.");
            var me = Owner(h);
            CardPlayData.Partner partner;
            try { partner = await JsonSerializer.DeserializeAsync<CardPlayData.Partner>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            try { return Results.Json(play.SetPartner(me.CardId, partner, Legacy(ctx.Db, me.CardId)), Json); }
            catch (ArgumentException ex) { throw new ApiException(400, "invalid", ex.Message); }
        });
    }

    private static object? F(CombatStats.Fighter? x, Func<uint, string> suit, HistoryNames.Named n, (bool Dropped, bool FirstDrop) drop = default) =>
        x is null ? null : new { x.PilotId, name = n.Name ?? "", nameFrom = n.From, cpu = n.Cpu, hidden = n.Hidden, x.SuitId, suitName = suit(x.SuitId), x.BurstType, x.Downed, x.GivenDamage, x.TakenDamage, dropped = drop.Dropped, firstDrop = drop.FirstDrop };

    /// <summary>
    /// [2026-11-23] Names the players of a history row at read time, so old rows get names too and nothing stored changes.
    /// Order: the game's cpu flag (CPU) · the name the record carries (imported old-server battles) · a card on this
    /// Client with that pilot (its current name; a card hidden from the player list shows as "Hidden player" except to
    /// itself and this PC's operator) · the room view remembered for that online match (other Clients' players) ·
    /// none (the page falls back to the pilot number). Imported rows keep their own names only: their ids are the old
    /// server's card ids, not pilots here.
    /// </summary>
    internal sealed class HistoryNames(ServerContext ctx, long cardId, string cardName, Func<long, bool> hidden, bool operatorView,
        Func<uint, long, RoomSnapshotStore.Entry?> room)
    {
        public readonly record struct Named(string? Name, string? From, bool Cpu, bool Hidden);
        private readonly Dictionary<uint, Named?> _pilots = new();
        private readonly Dictionary<(uint, long), RoomSnapshotStore.Entry?> _rooms = new();

        public Named Of(CombatStats.Fighter f, CombatStats.HistoryRow r, bool self)
        {
            if (self) return new(cardName, "card", false, false);
            if (f.Cpu) return new("CPU", "cpu", true, false);
            var stored = PlayerListClient.CleanName(f.Name);
            if (!string.IsNullOrEmpty(stored)) return new(stored, "record", false, false);
            if (r.Kind == "legacy-battle" || f.PilotId == 0) return default;
            if (Card(f.PilotId) is { } c) return c;
            if (r.RoomId != 0)
            {
                var key = (r.RoomId, r.PlayedAt.ToUnixTimeSeconds());
                if (!_rooms.TryGetValue(key, out var snap)) _rooms[key] = snap = room(r.RoomId, key.Item2);
                var pk = SeatKeys.Pilot(r.RoomId, f.PilotId);
                if (snap?.Seats.FirstOrDefault(s => s.Pk == pk) is { } seat)
                {
                    if (seat.Cpu) return new("CPU", "cpu", true, false);
                    if (seat.Hidden) return new("Hidden player", "room", false, true);
                    if (PlayerListClient.CleanName(seat.Name) is { Length: > 0 } n) return new(n, "room", false, false);
                }
            }
            return default;
        }

        /// <summary>[2026-12-08 profile] The opaque profile key of a player in a match, so a name can open that player's profile: the
        /// key of a card on this Client, else the key the remembered room view shows for that seat. Null for a CPU, a hidden
        /// player, an imported battle or anyone whose key isn't known.</summary>
        public string? KeyOf(CombatStats.Fighter f, CombatStats.HistoryRow r)
        {
            if (f.Cpu || f.PilotId == 0 || r.Kind == "legacy-battle") return null;
            if (Card(f.PilotId) is { } c)
                return c.Hidden ? null : Core.Stats.PlayerProfiles.For(ctx.Db).CardOfPilot(f.PilotId) is { } lc ? Core.Stats.PlayerProfiles.For(ctx.Db).KeyOfCard(lc.CardId) : null;
            var seat = Seat(r, f.PilotId);
            return seat is { Hidden: false, Cpu: false } ? Core.Stats.PlayerProfiles.CleanKey(seat.ProfileKey) : null;
        }

        public (bool Dropped, bool FirstDrop) DropOf(CombatStats.Fighter f, CombatStats.HistoryRow r)
        {
            if (f.Cpu || r.RoomId == 0) return default;
            var seat = Seat(r, f.PilotId);
            if (seat is null) return default;
            var dropped = seat.Dropped;
            var first = seat.FirstDrop || (dropped && SeatSnap(r) is { } snap && snap.Seats.Count(s => s.Dropped && !s.Cpu) == 1);
            return (dropped, first);
        }

        public bool EndedDrop(CombatStats.HistoryRow r) =>
            r.RoomId != 0 && SeatSnap(r) is { } snap && (snap.Seats.Any(s => s.Dropped) || snap.Seats.Any(s => s.FirstDrop));

        private RoomSnapshotStore.Entry? SeatSnap(CombatStats.HistoryRow r)
        {
            var key = (r.RoomId, r.PlayedAt.ToUnixTimeSeconds());
            if (!_rooms.TryGetValue(key, out var snap)) _rooms[key] = snap = room(r.RoomId, key.Item2);
            return snap;
        }

        private RoomSeat? Seat(CombatStats.HistoryRow r, uint pilot) =>
            SeatSnap(r)?.Seats.FirstOrDefault(s => s.Pk == SeatKeys.Pilot(r.RoomId, pilot));

        private Named? Card(uint pilot)
        {
            if (_pilots.TryGetValue(pilot, out var n)) return n;
            // [2026-11-23] the shared card index (PlayerProfiles cache), not one query per pilot
            if (Core.Stats.PlayerProfiles.For(ctx.Db).CardOfPilot(pilot) is not { } c) return _pilots[pilot] = null;
            if (!operatorView && c.CardId != cardId && hidden(c.CardId)) return _pilots[pilot] = new Named("Hidden player", "card", false, true);
            return _pilots[pilot] = new Named(PlayerListClient.CleanName(c.Name) ?? "Card here", "card", false, false);
        }
    }

    internal static JsonObject? Legacy(Database db, long cardId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT extra FROM legacy_cards WHERE card_id = $c";
        cmd.Parameters.AddWithValue("$c", cardId);
        if (cmd.ExecuteScalar() is not string s) return null;
        try { return (JsonNode.Parse(s) as JsonObject)?["tables"] as JsonObject; }
        catch (JsonException) { return null; }
    }
}
