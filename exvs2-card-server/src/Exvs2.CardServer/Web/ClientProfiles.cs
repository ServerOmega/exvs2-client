using System.Globalization;
using System.Text.Json;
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
/// the owner's own editor does). The extras (level, class rates, suits, win rates, title, gauge, recent results) show
/// only when the card's owner left "Share my profile with other players" on, or to that owner. No card ids, pilot ids,
/// access codes, chip ids, serials or addresses are ever in a reply; the profile key is an opaque per-card hash.
/// </summary>
public static class ClientProfiles
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public sealed class ShareBody { public bool Share { get; set; } = ProfileShareStore.Default; }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        var profiles = PlayerProfiles.For(ctx.Db);   // [2026-11-23] shared, cached card index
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
            // for that pilot), so a duplicate name or a friend on another Client still opens the right player. The pilot
            // is only a lookup; the reply never carries it.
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
            if (local is { } cardId && profiles.Build(cardId, id => Label(labels.Titles, id)) is { } lp)
            {
                var mine = me == cardId;
                var card = ctx.Cards.FindById(cardId);
                var sharing = rt.Parity.Share.IsSharing(cardId);
                var p = mine || sharing ? lp : lp.BasicOnly();
                // "Show player level" off in the game's own settings: others don't see the level either
                if (!mine && card is { User.OpenPlayerLevel: false }) p = p with { Level = 0, Prestige = 0 };
                var region = rt.Parity.ShownRegion(cardId);
                return Results.Json(Reply(p, "local", mine, mine || sharing, region, labels, mine && !sharing), Json);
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
            if (k is not null && await rt.Parity.Remote.FetchProfileAsync(mm.MatchUrl, secret, k, shownName ?? "", h.RequestAborted) is { } rp)
                return Results.Json(Reply(rp, "server", false, true, row?.Region ?? "", labels, false), Json);
            if (row is not null)
            {
                var basic = new PlayerProfile(row.ProfileKey ?? "", row.Name ?? shownName ?? "", 0, 0,
                    row.ClassId > 0 ? new ProfileClass(row.ClassId, row.Grade, 0) : null, null,
                    row.FavMsId > 0 ? new[] { row.FavMsId } : Array.Empty<uint>(), Array.Empty<ProfileSuit>(), Array.Empty<ProfileMode>(),
                    0, "", 0, row.BadgeId, Array.Empty<ProfileResult>());
                return Results.Json(Reply(basic, "list", false, false, row.Region, labels, false), Json);
            }
            return Results.Json(new { found = false, source = "none", name = shownName ?? "", mine = false, shared = false }, Json);
        });

        // ---- the share switch: the signed-in card owner only (the operator has no route that changes it) ----
        app.MapGet("/api/card/profile-share", (HttpContext h) =>
        {
            var me = Me(h);
            return Results.Json(new { share = rt.Parity.Share.IsSharing(me.CardId),
                key = profiles.KeyOfCard(me.CardId) }, Json);
        });
        app.MapPost("/api/card/profile-share", async (HttpContext h) =>
        {
            if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI.");
            var me = Me(h);
            ShareBody b;
            try { b = await JsonSerializer.DeserializeAsync<ShareBody>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            rt.Parity.Share.Set(me.CardId, b.Share);
            rt.Log.Info("players", b.Share ? "A player shares their profile with other players." : "A player stopped sharing their profile.");
            rt.Parity.ResendSoon(me.CardId);
            return Results.Json(new { share = b.Share }, Json);
        });
        app.MapGet("/api/card/public-name", (HttpContext h) =>
        {
            var me = Me(h);
            return Results.Json(new { visible = !rt.Parity.Hidden.IsHidden(me.CardId) }, Json);
        });
        app.MapPost("/api/card/public-name", async (HttpContext h) =>
        {
            if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI.");
            var me = Me(h);
            PublicNameEdit b;
            try { b = await JsonSerializer.DeserializeAsync<PublicNameEdit>(h.Request.Body, Json, h.RequestAborted) ?? throw new JsonException(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            if (b.Visible is not bool visible) throw new ApiException(400, "public_name", "Choose whether to show your public display name.");
            var updated = await rt.Parity.SetPublicNameAsync(me.CardId, visible, h.RequestAborted);
            rt.Log.Info("players", visible ? "A player enabled public-name visibility." : "A player hid their public name.");
            return Results.Json(new { visible = !rt.Parity.Hidden.IsHidden(me.CardId), presenceUpdated = updated }, Json);
        });
    }
    public sealed class PublicNameEdit { public bool? Visible { get; set; } }

    private static object Reply(PlayerProfile p, string source, bool mine, bool shared, string region, FlairLabels.Labels labels, bool privateToYou)
    {
        string? L(IReadOnlyDictionary<string, string> d, uint id) => id == 0 ? null : d.GetValueOrDefault(id.ToString(CultureInfo.InvariantCulture));
        string? Suit(uint id) => L(labels.Suits, id);
        return new
        {
            found = true, source, mine, shared, privateToYou,
            key = PlayerProfiles.CleanKey(p.Key),
            name = p.Name, region = string.IsNullOrEmpty(region) ? null : region,
            level = p.Level > 0 ? (uint?)p.Level : null, prestige = p.Prestige > 0 ? (uint?)p.Prestige : null,
            classSolo = p.Solo is { } s ? new { classId = s.ClassId, grade = s.Grade, rate = shared ? (double?)s.Rate : null } : null,
            classTeam = p.Team is { } t ? new { classId = t.ClassId, grade = t.Grade, rate = shared ? (double?)t.Rate : null } : null,
            favorites = p.Favorites.Select(id => new { id, name = Suit(id) }),
            topSuits = p.TopSuits.Select(x => new { id = x.Id, name = Suit(x.Id), uses = x.Uses }),
            modes = p.Modes.Select(m => new { mode = m.Mode, wins = m.Wins, losses = m.Losses, winRate = m.WinRate }),
            title = p.TitleText.Length > 0 ? p.TitleText : L(labels.Titles, p.TitleId), titleId = p.TitleId > 0 ? (uint?)p.TitleId : null,
            gaugeId = p.GaugeId > 0 ? (uint?)p.GaugeId : null, gaugeName = L(labels.Gauges, p.GaugeId),
            badgeId = p.BadgeId > 0 ? (uint?)p.BadgeId : null, badgeName = L(labels.Badges, p.BadgeId),
            recent = p.Recent.Select(r => new { mode = r.Mode, win = r.Win, suitId = r.SuitId, suitName = Suit(r.SuitId), playedAt = source == "local" ? r.PlayedAt : null }),
        };
    }
}
