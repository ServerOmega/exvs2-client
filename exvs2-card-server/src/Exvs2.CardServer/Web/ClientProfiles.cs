using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-22 profiles] Read-only player profiles: clicking a player name on Players, Leaderboards, Current room, Match
/// history, Friends or Replays opens one. A card on this Client is built from its own data; another player's comes
/// from the matchmaker (GET /tag/profile/{key}) when they share one, else what the public player list says.
///
/// Rules: readable by a signed-in card owner or the operator, like the leaderboards. Nothing here edits a card (only
/// the owner's own editor does). Every profile is always shared (the old "Share my profile with other players" switch
/// is retired), so the extras (level, class rates, suits, win rates, title, gauge, recent results) show to everyone;
/// only the game's own "Show player level" card setting still hides the level from others. No card ids, access codes,
/// chip ids, serials or addresses are ever in a reply; the profile key is an opaque per-card hash. A card that lives
/// on this Client includes its pilot id (the Friend ID). [2026-12-17 friend id] A remote profile includes it too when the
/// matchmaker sends it (with the shared profile or on the player list row); an older matchmaker sends none, and it is left out.
/// </summary>
public static class ClientProfiles
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        var profiles = PlayerProfiles.For(ctx.Db);   // [2026-11-23] shared, cached card index
        profiles.Grades ??= rt.Parity.GradeTable;   // [2026-12-13] grades from the rate, like the leaderboards (the cabs store none)
        long? Viewer(HttpContext h)
        {
            var own = sec.OwnerSession(h);
            if (own is null && !sec.Operator(h)) throw new ApiException(401, "signed_out", "Sign in with your card (or as the operator) to see player profiles.");
            return own?.CardId;
        }
        OwnerSession Me(HttpContext h) => sec.OwnerSession(h) ?? throw new ApiException(401, "signed_out", "Sign in with your card first.");

        app.MapGet("/api/profile", async (HttpContext h, string? key, string? name, string? pilot) =>
        {
            var me = Viewer(h);
            var k = PlayerProfiles.CleanKey(key);
            var shownName = PlayerListClient.CleanName(name);
            // [2026-11-23] pilot: Friends / Teams open by pilot ID (their card here, else the key a remembered room showed
            // for that pilot), so a duplicate name or a friend on another Client still opens the right player. The reply
            // includes that id only when the player is a card on this Client.
            uint byPilot = uint.TryParse(pilot, NumberStyles.None, CultureInfo.InvariantCulture, out var pv) ? pv : 0;
            if (k is null && shownName is null && byPilot == 0) throw new ApiException(400, "no_player", "Pick a player.");
            var labels = FlairLabels.Load(rt.Config.DataDir);
            string? Label(IReadOnlyDictionary<string, string> d, uint id) => id == 0 ? null : d.GetValueOrDefault(id.ToString(CultureInfo.InvariantCulture));

            // 1) one of this Client's cards
            long? local = k is not null ? profiles.CardOfKey(k) : null;
            if (local is null && k is null && byPilot != 0) local = profiles.CardOfPilot(byPilot)?.CardId;
            if (local is null && k is null && byPilot != 0) k = rt.Parity.Room.Snapshots.KeyByPilot(byPilot);
            // a name only picks a card when no pilot was given (with a pilot, a same-named card may be someone else)
            if (local is null && k is null && byPilot == 0 && shownName is not null && profiles.CardsNamed(shownName) is { Count: 1 } named) local = named[0];
            var fullReport = local is { } lid ? new CombatStats(ctx.Db).ForCard(lid, PlayerProfiles.MaxRecent, allHistory: true) : null;
            if (local is { } cardId && profiles.Build(cardId, id => Label(labels.Titles, id), fullReport) is { } built)
            {
                // [2026-12-08 profiles] every profile is always shared: others see the same extras as the owner
                var p = ProfileExtras.Enrich(rt, ctx, cardId, built, fullReport!);
                var mine = me == cardId;
                var card = ctx.Cards.FindById(cardId);
                // "Show player level" off in the game's own settings: others don't see the level either
                if (!mine && card is { User.OpenPlayerLevel: false }) p = p with { Level = 0, Prestige = 0 };
                var region = rt.Parity.ShownRegion(cardId);
                var shownKey = p.Key;
                var vs = mine || me is null ? null : ProfileExtras.Versus(rt, ctx, me.Value, cardId, shownKey, p.Name);
                var pres = await PresenceOf(h, shownKey, p.Name, mine, me is not null);
                return Results.Json(Reply(p, "local", mine, shared: true, region, labels, privateToYou: false, pres, vs, card is { PilotId: > 0 } ? card.PilotId : 0), Json);
            }

            // 2) another player: their shared profile from the matchmaker, else the public list row
            var mm = ctx.Rooms is Core.Matchmaking.LiveMatchmaking live ? live.Settings : ctx.Config.Config.Matchmaking;
            var secret = ConfigLoader.TagSecret(ctx.Config);
            PlayerRow? row = null;
            if (shownName is not null)
            {
                var list = await rt.Parity.Remote.FetchAsync(mm.MatchUrl, h.RequestAborted);
                var same = list.Players.Where(r => r.Name == shownName).ToList();
                if (k is not null) row = same.FirstOrDefault(r => r.ProfileKey == k);
                else if (same.Select(r => r.ProfileKey ?? "").Distinct().Count() == 1) row = same.FirstOrDefault();
                k ??= row?.ProfileKey ?? rt.Parity.Room.Snapshots.KeyByName(shownName);
            }
            // [2026-12-17 friend id] the player's Friend ID (pilot id): what the matchmaker sent with the shared profile, else
            // the player list row's (newer matchmakers send it there too). An older matchmaker sends neither: left out, as before.
            uint listPilot = row?.PilotId ?? 0;
            if (k is not null && await rt.Parity.Remote.FetchProfileWithPilotAsync(mm.MatchUrl, secret, k, shownName ?? "", h.RequestAborted) is { Profile: { } rp } got)
            {
                var vs = me is null ? null : ProfileExtras.Versus(rt, ctx, me.Value, null, k, rp.Name);
                var pres = await PresenceOf(h, k, rp.Name, false, me is not null);
                if (listPilot == 0 && got.PilotId == 0 && shownName is null) listPilot = await ListPilotOf(h, k);
                return Results.Json(Reply(rp, "server", false, true, row?.Region ?? "", labels, false, pres, vs, got.PilotId != 0 ? got.PilotId : listPilot), Json);
            }
            if (row is not null)
            {
                var basic = new PlayerProfile(row.ProfileKey ?? "", row.Name ?? shownName ?? "", 0, 0,
                    row.ClassId > 0 ? new ProfileClass(row.ClassId, row.Grade, 0) : null, null,
                    row.FavMsId > 0 ? new[] { row.FavMsId } : Array.Empty<uint>(), Array.Empty<ProfileSuit>(), Array.Empty<ProfileMode>(),
                    0, "", 0, row.BadgeId, Array.Empty<ProfileResult>());
                var pres = await PresenceOf(h, row.ProfileKey, row.Name, false, me is not null);
                return Results.Json(Reply(basic, "list", false, false, row.Region, labels, false, pres, null, listPilot), Json);
            }
            return Results.Json(new { found = false, source = "none", name = shownName ?? "", mine = false, shared = false }, Json);
        });

        // [2026-12-17 friend id] A profile opened by key only (a leaderboard row, a seat) whose matchmaker profile reply has no
        // Friend ID: the same cached public player list the presence line reads, matched by profile key (only when exactly one row
        // has it). 0 when the list is off, can't be read, or the matchmaker is older and sends no pilot id.
        async Task<uint> ListPilotOf(HttpContext h, string key)
        {
            if (!rt.Parity.Settings.PlayerList) return 0;
            var m = ctx.Rooms is Core.Matchmaking.LiveMatchmaking live ? live.Settings : ctx.Config.Config.Matchmaking;
            RemotePlayers remote;
            try { remote = await rt.Parity.Remote.FetchAsync(m.MatchUrl, h.RequestAborted); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return 0; }
            var hits = remote.Players.Concat(rt.Parity.HereRows(remote.Region)).Where(r => r.ProfileKey == key && r.PilotId != 0).Select(r => r.PilotId).Distinct().Take(2).ToList();
            return hits.Count == 1 ? hits[0] : 0;
        }

        // [2026-12-08 profile] Join from a profile uses the route the Players page adds; no route, no button
        bool CanJoinPublic() => app.Services.GetService<EndpointDataSource>()?.Endpoints.OfType<RouteEndpoint>()
            .Any(e => string.Equals(e.RoutePattern.RawText, "/api/card/rooms/join-public", StringComparison.Ordinal)) == true;

        // [2026-12-08 profile] Where the player is right now, from the same public player list the Players page shows (this Client's
        // own cards first-hand, everyone else from the matchmaker). Null when the list is off or can't be read, so the page says
        // nothing rather than guessing; "offline" only when the list was read and the player is not on it.
        async Task<object?> PresenceOf(HttpContext h, string? key, string? name, bool mine, bool viewerIsOwner)
        {
            if (!rt.Parity.Settings.PlayerList) return null;
            var mm = ctx.Rooms is Core.Matchmaking.LiveMatchmaking live ? live.Settings : ctx.Config.Config.Matchmaking;
            RemotePlayers remote;
            try { remote = await rt.Parity.Remote.FetchAsync(mm.MatchUrl, h.RequestAborted); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
            var here = rt.Parity.HereRows(remote.Region);
            PlayerRow? Pick(IEnumerable<PlayerRow> rows)
            {
                var all = rows.ToList();
                if (key is not null) return all.FirstOrDefault(r => r.ProfileKey == key);
                var named = all.Where(r => r.Name == name).ToList();
                return named.Count == 1 ? named[0] : null;
            }
            var row = Pick(remote.Players) ?? Pick(here);
            if (row is null) return remote.State == "online" ? new { state = "offline" } : null;
            var state = row.State switch { "searching" => "searching", "in_match" => "in_match", _ => "online" };
            object? room = row.Room switch
            {
                null => null,
                { IsPublic: true } r => new { kind = "public", id = r.Id, name = r.Name, members = r.Members, limit = r.Limit, mode = r.Mode, open = r.Open },
                _ => new { kind = "private" },
            };
            var joinable = !mine && viewerIsOwner && state != "in_match" && row.Room is { IsPublic: true, Open: not false } jr
                && (jr.Members is null || jr.Limit is null || jr.Members < jr.Limit) && CanJoinPublic();
            return new { state, mode = state == "searching" ? row.Mode : null, room, joinable };
        }

        // ---- [2026-12-08 profiles] the share switch is gone: every profile is shared. This read-only route stays for the
        // Profile page's "View my profile" button (it needs the owner's profile key) and for older cached pages, which then
        // show sharing on. There is no route that turns sharing off. ----
        app.MapGet("/api/card/profile-share", (HttpContext h) =>
        {
            var me = Me(h);
            return Results.Json(new { share = true, key = profiles.KeyOfCard(me.CardId) }, Json);
        });
    }

    private static object Reply(PlayerProfile p, string source, bool mine, bool shared, string region, FlairLabels.Labels labels, bool privateToYou,
        object? presence = null, ProfileStats.Versus? versus = null, uint pilotId = 0)
    {
        string? L(IReadOnlyDictionary<string, string> d, uint id) => id == 0 ? null : d.GetValueOrDefault(id.ToString(CultureInfo.InvariantCulture));
        string? Suit(uint id) => L(labels.Suits, id);
        object Rec(ProfileStats.Record r) => new { wins = r.Wins, losses = r.Losses, winRate = r.WinRate };
        object? Pl(ProfilePlayer? x) => x is null ? null : new
        {
            name = x.Name, key = x.Key, suitId = x.SuitId > 0 ? (uint?)x.SuitId : null, suitName = x.SuitId > 0 ? Suit(x.SuitId) : null, cpu = x.Cpu,
        };
        var overall = ProfileStats.Overall(p.Modes);
        var node = JsonSerializer.SerializeToNode(new
        {
            found = true, source, mine, shared, privateToYou,
            key = PlayerProfiles.CleanKey(p.Key),
            pilotId = pilotId > 0 ? (uint?)pilotId : null,
            name = p.Name, region = string.IsNullOrEmpty(region) ? null : region,
            level = p.Level > 0 ? (uint?)p.Level : null, prestige = p.Prestige > 0 ? (uint?)p.Prestige : null,
            classSolo = p.Solo is { } s ? new { classId = s.ClassId, grade = s.Grade, rate = shared ? (double?)s.Rate : null, history = shared ? p.SoloRates : Array.Empty<double>() } : null,
            classTeam = p.Team is { } t ? new { classId = t.ClassId, grade = t.Grade, rate = shared ? (double?)t.Rate : null, history = shared ? p.TeamRates : Array.Empty<double>() } : null,
            favorites = p.Favorites.Select(id => new { id, name = Suit(id) }),
            topSuits = p.TopSuits.Select(x => new
            {
                id = x.Id, name = Suit(x.Id), uses = x.Uses, wins = x.Wins, losses = x.Losses,
                winRate = x.Wins is { } w && x.Losses is { } l && w + l > 0 ? (double?)Math.Round(100.0 * w / (w + l), 1) : null,
            }),
            modes = p.Modes.Select(m => new { mode = m.Mode, wins = m.Wins, losses = m.Losses, winRate = m.WinRate }),
            title = p.TitleText.Length > 0 ? p.TitleText : L(labels.Titles, p.TitleId), titleId = p.TitleId > 0 ? (uint?)p.TitleId : null,
            gaugeId = p.GaugeId > 0 ? (uint?)p.GaugeId : null, gaugeName = L(labels.Gauges, p.GaugeId),
            badgeId = p.BadgeId > 0 ? (uint?)p.BadgeId : null, badgeName = L(labels.Badges, p.BadgeId),
            recent = p.Recent.Select(r => new
            {
                mode = r.Mode, win = r.Win, suitId = r.SuitId, suitName = Suit(r.SuitId), playedAt = r.PlayedAt,
                mate = Pl(r.Mate), foes = r.Foes.Select(Pl), server = r.Server,
            }),
            record = overall.Battles > 0 ? Rec(overall) : null,
            streak = p.Streak is { } st ? new { win = st.Win, count = st.Count } : null,
            partner = p.Partner is { } pt ? new { name = pt.Name, key = pt.Key, matches = pt.Matches, wins = pt.Wins } : null,
            versus = versus is { } v ? new { against = Rec(v.Against), together = Rec(v.Together) } : null,
            presence,
        }, Json)!.AsObject();
        // A remote profile has no pilot id. Leave the property out rather than sending null.
        if (pilotId == 0) node.Remove("pilotId");
        return node;
    }
}
