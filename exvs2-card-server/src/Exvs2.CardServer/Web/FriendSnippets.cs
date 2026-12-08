using System.Globalization;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-24] Public profile fields shown on Friends and Teams cards: favorite suit, class / grade, and (when the
/// friend shares a profile) level, win rate and match counts. Read-only; never edits another card. Local cards use this
/// Client's data with the same share rules as <see cref="ClientProfiles"/>. Friends on other card servers use a
/// remembered room's public flair, the public player list, a shared profile, or a favorite the matchmaker sent on the
/// friends row; otherwise the page shows initials. A local card with no favorite slot falls back to the most-used suit.
/// </summary>
public static class FriendSnippets
{
    /// <param name="Source">local-shared, local-basic, room, list, profile, or friends-row.</param>
    public sealed record Public(
        uint FavMsId, string? FavName, uint ClassId, uint Grade,
        uint? Level, uint? Prestige, double? WinRate, long? Wins, long? Losses, long? Matches,
        uint BadgeId, string? Title, string Source);

    public static IReadOnlyDictionary<uint, Public> Collect(ClientRuntime rt, ServerContext ctx, IEnumerable<uint> pilots)
    {
        var ids = pilots.Where(x => x != 0).Distinct().ToList();
        var map = new Dictionary<uint, Public>();
        if (ids.Count == 0) return map;
        var labels = FlairLabels.Load(rt.Config.DataDir);
        var profiles = PlayerProfiles.For(ctx.Cards.Database);
        foreach (var id in ids)
        {
            var s = ForPilot(rt, ctx, profiles, labels, id);
            if (s is not null) map[id] = s;
        }
        return map;
    }

    /// <summary>
    /// Local card and room flair first, then fill a missing favorite from the matchmaker friend row, the public player
    /// list, or a shared profile. A slow or down matchmaker must not fail the friends list: this stops after a short wait.
    /// </summary>
    public static async Task<IReadOnlyDictionary<uint, Public>> CollectAsync(
        ClientRuntime rt, ServerContext ctx, IReadOnlyList<FriendEntry> items, CancellationToken ct)
    {
        var map = Collect(rt, ctx, items.Select(e => e.PilotId)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var labels = FlairLabels.Load(rt.Config.DataDir);
        FillFromRows(map, items, labels);
        if (!NeedsFav(map, items)) return map;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(2.5));
        var wait = linked.Token;
        try
        {
            var mm = ctx.Rooms is LiveMatchmaking live ? live.Settings : ctx.Config.Config.Matchmaking;
            var remote = await rt.Parity.Remote.FetchAsync(mm.MatchUrl, wait).ConfigureAwait(false);
            FillFromPlayers(map, items, remote.Players, labels);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* a missed list must not fail the friends list */ }
        if (!NeedsFav(map, items)) return map;
        try
        {
            var mm = ctx.Rooms is LiveMatchmaking live ? live.Settings : ctx.Config.Config.Matchmaking;
            var secret = ConfigLoader.TagSecret(ctx.Config);
            var need = items.Where(e => e.PilotId != 0 && !string.IsNullOrEmpty(e.ProfileKey) && MissingFav(map, e.PilotId)).Take(12).ToList();
            if (need.Count == 0) return map;
            var found = new Dictionary<uint, PlayerProfile>();
            await Task.WhenAll(need.Select(async e =>
            {
                try
                {
                    var p = await rt.Parity.Remote.FetchProfileAsync(mm.MatchUrl, secret, e.ProfileKey, e.Name ?? "", wait).ConfigureAwait(false);
                    if (p is not null) { lock (found) found[e.PilotId] = p; }
                }
                catch (Exception) when (!ct.IsCancellationRequested) { }
            })).ConfigureAwait(false);
            FillFromProfiles(map, found, labels);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        return map;
    }

    public static Public? ForPilot(ClientRuntime rt, ServerContext ctx, uint pilotId)
        => ForPilot(rt, ctx, PlayerProfiles.For(ctx.Cards.Database), FlairLabels.Load(rt.Config.DataDir), pilotId);

    internal static Public? ForPilot(ClientRuntime rt, ServerContext ctx, PlayerProfiles profiles, FlairLabels.Labels labels, uint pilotId)
    {
        if (pilotId == 0) return null;
        if (profiles.CardOfPilot(pilotId) is { } local && ctx.Cards.FindById(local.CardId) is { } card)
            return FromLocalCard(card, profiles, sharing: true, card.User.OpenPlayerLevel == false, labels);   // [2026-12-08 profiles] always shared
        return FromRoom(rt.Parity.Room.Snapshots.FlairByPilot(pilotId), labels);
    }

    /// <summary>Local card: favorite suit and class always (the public list fields). Level, rates and title only when sharing.
    /// A card with no favorite slot uses the most-used suit from its battle report.</summary>
    public static Public? FromLocalCard(CardRecord card, PlayerProfiles profiles, bool sharing, bool hideLevel, FlairLabels.Labels labels)
    {
        var flair = CardFlair.From(card).Clean();
        var built = profiles.Build(card.CardId, id => Label(labels.Titles, id));
        var p = built is null ? null : sharing ? built : built.BasicOnly();
        uint fav = p?.Favorites.FirstOrDefault(x => x != 0) ?? 0;
        if (fav == 0) fav = flair.FavMsId;
        if (fav == 0) fav = built?.TopSuits.FirstOrDefault(s => s.Id != 0)?.Id ?? 0;
        var solo = p?.Solo;
        uint classId = solo is { ClassId: > 0 } ? solo.ClassId : flair.ClassId;
        uint grade = solo is { ClassId: > 0 } ? solo.Grade : flair.Grade;
        uint? level = null, prestige = null;
        double? winRate = null;
        long? wins = null, losses = null, matches = null;
        string? title = null;
        if (sharing && p is not null)
        {
            if (!hideLevel && p.Level > 0) { level = p.Level; prestige = p.Prestige > 0 ? p.Prestige : null; }
            var w = p.Modes.Sum(m => m.Wins);
            var l = p.Modes.Sum(m => m.Losses);
            if (w + l > 0) { wins = w; losses = l; matches = w + l; winRate = Math.Round(100.0 * w / (w + l), 1); }
            title = p.TitleText.Length > 0 ? p.TitleText : Label(labels.Titles, p.TitleId);
        }
        var badge = p is not null && p.BadgeId > 0 ? p.BadgeId : flair.BadgeId;
        if (fav == 0 && classId == 0 && level is null && matches is null && badge == 0 && string.IsNullOrEmpty(title))
            return null;
        return new Public(fav, SuitName(labels, fav), classId, grade, level, prestige, winRate, wins, losses, matches,
            badge, title, sharing ? "local-shared" : "local-basic");
    }

    public static Public? FromRoom((uint FavMsId, uint ClassId, uint Grade)? flair, FlairLabels.Labels labels)
    {
        if (flair is not { } f || (f.FavMsId == 0 && f.ClassId == 0)) return null;
        return new Public(f.FavMsId, SuitName(labels, f.FavMsId), f.ClassId, f.Grade, null, null, null, null, null, null, 0, null, "room");
    }

    public static Public? FromFriendRow(FriendEntry e, FlairLabels.Labels labels)
    {
        var fav = CardFlair.Ms(e.FavMsId);
        var classId = CardFlair.Class(e.ClassId);
        var grade = classId == 0 ? 0 : CardFlair.GradeOf(e.Grade);
        if (fav == 0 && classId == 0) return null;
        var name = fav == 0 ? null : (!string.IsNullOrWhiteSpace(e.FavName) ? e.FavName.Trim() : SuitName(labels, fav));
        return new Public(fav, name, classId, grade, null, null, null, null, null, null, 0, null, "friends-row");
    }

    public static Public? FromPlayerList(PlayerRow row, FlairLabels.Labels labels)
    {
        var fav = CardFlair.Ms(row.FavMsId);
        var classId = row.ClassId;
        if (fav == 0 && classId == 0 && row.BadgeId == 0) return null;
        return new Public(fav, SuitName(labels, fav), classId, classId == 0 ? 0 : row.Grade, null, null, null, null, null, null,
            row.BadgeId, null, "list");
    }

    public static Public? FromProfile(PlayerProfile p, FlairLabels.Labels labels)
    {
        uint fav = p.Favorites.FirstOrDefault(x => x != 0);
        if (fav == 0) fav = p.TopSuits.FirstOrDefault(s => s.Id != 0)?.Id ?? 0;
        var solo = p.Solo;
        uint classId = solo is { ClassId: > 0 } ? solo.ClassId : 0;
        uint grade = solo is { ClassId: > 0 } ? solo.Grade : 0;
        if (fav == 0 && classId == 0 && p.BadgeId == 0) return null;
        return new Public(fav, SuitName(labels, fav), classId, grade, null, null, null, null, null, null, p.BadgeId, null, "profile");
    }

    /// <summary>Fill a missing favorite or class from friend-row fields, the public player list, or a shared profile.
    /// Existing local or room values win.</summary>
    public static void FillFromRows(IDictionary<uint, Public> map, IEnumerable<FriendEntry> items, FlairLabels.Labels labels)
    {
        foreach (var e in items)
        {
            if (e.PilotId == 0) continue;
            var add = FromFriendRow(e, labels);
            if (add is not null) Apply(map, e.PilotId, add);
        }
    }

    public static void FillFromPlayers(IDictionary<uint, Public> map, IEnumerable<FriendEntry> items, IReadOnlyList<PlayerRow> players, FlairLabels.Labels labels)
    {
        if (players.Count == 0) return;
        foreach (var e in items)
        {
            if (e.PilotId == 0 || !MissingFav(map, e.PilotId)) continue;
            PlayerRow? row = null;
            if (!string.IsNullOrEmpty(e.ProfileKey))
                row = players.FirstOrDefault(r => r.ProfileKey == e.ProfileKey);
            if (row is null && !string.IsNullOrWhiteSpace(e.Name))
            {
                var same = players.Where(r => string.Equals(r.Name, e.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (same.Count == 1) row = same[0];
            }
            if (row is not null && FromPlayerList(row, labels) is { } add) Apply(map, e.PilotId, add);
        }
    }

    public static void FillFromProfiles(IDictionary<uint, Public> map, IReadOnlyDictionary<uint, PlayerProfile> profiles, FlairLabels.Labels labels)
    {
        foreach (var (id, p) in profiles)
        {
            if (id == 0 || !MissingFav(map, id)) continue;
            if (FromProfile(p, labels) is { } add) Apply(map, id, add);
        }
    }

    internal static void Apply(IDictionary<uint, Public> map, uint id, Public add)
    {
        if (!map.TryGetValue(id, out var have)) { map[id] = add; return; }
        if (have.FavMsId != 0 && have.ClassId != 0) return;
        map[id] = have with
        {
            FavMsId = have.FavMsId != 0 ? have.FavMsId : add.FavMsId,
            FavName = have.FavMsId != 0 ? have.FavName : add.FavName,
            ClassId = have.ClassId != 0 ? have.ClassId : add.ClassId,
            Grade = have.ClassId != 0 ? have.Grade : add.Grade,
            BadgeId = have.BadgeId != 0 ? have.BadgeId : add.BadgeId,
        };
    }

    private static bool MissingFav(IDictionary<uint, Public> map, uint id)
        => !map.TryGetValue(id, out var p) || p.FavMsId == 0;

    private static bool NeedsFav(IDictionary<uint, Public> map, IEnumerable<FriendEntry> items)
        => items.Any(e => e.PilotId != 0 && MissingFav(map, e.PilotId));

    private static string? SuitName(FlairLabels.Labels labels, uint id) => id == 0 ? null : Label(labels.Suits, id) ?? ("MS #" + id);
    private static string? Label(IReadOnlyDictionary<string, string> d, uint id)
        => id == 0 ? null : d.GetValueOrDefault(id.ToString(CultureInfo.InvariantCulture));
}
