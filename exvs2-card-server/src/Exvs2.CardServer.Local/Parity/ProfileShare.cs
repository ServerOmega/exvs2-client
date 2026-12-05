using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Stats;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-11-22 profiles] "Share my profile with other players", per card (data/profile-share.json: the local card ids
/// that turned it OFF). Default ON: name, class and region were already shared and stay governed by the player-list
/// switch; this switch adds or removes the extras (level, class rates, suits, win rates, title, gauge, recent results)
/// both on this Client's profile pages and in what presence sends to the matchmaker. Only the signed-in card owner's
/// session reaches <see cref="Set"/> (see ClientProfiles).
/// </summary>
public sealed class ProfileShareStore
{
    public const bool Default = true;
    private readonly string _file;
    private readonly object _gate = new();
    public ProfileShareStore(string dataDir) { _file = Path.Combine(dataDir, "profile-share.json"); }

    private HashSet<long>? Load()
    {
        // a damaged file shares nothing (privacy first) until the owner saves again
        try { return File.Exists(_file) ? JsonSerializer.Deserialize<HashSet<long>>(File.ReadAllText(_file)) ?? new() : new(); }
        catch (JsonException) { return null; }
    }

    public bool IsSharing(long cardId)
    {
        lock (_gate) { var s = Load(); return s is not null && !s.Contains(cardId); }
    }

    public void Set(long cardId, bool share)
    {
        lock (_gate)
        {
            var s = Load() ?? new HashSet<long>();
            if (share) s.Remove(cardId); else s.Add(cardId);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s.Order()));
            File.Move(tmp, _file, true);
        }
    }
}

/// <summary>[2026-11-22 profiles] The wire form of a shared profile, both ways. Only the listed fields, in range.</summary>
public static class ProfileWire
{
    public const int MaxTopSuits = 5, MaxFavorites = 5, MaxModes = 10, MaxRecent = 10;

    /// <summary>The summary sent with presence (exvs2-matchmaking ONLINE_MATCHMAKING.md "Shared player profiles").</summary>
    public static object Summary(PlayerProfile p) => new
    {
        key = p.Key,
        level = p.Level is > 0 and <= 9999 ? (int?)p.Level : null,
        prestige = p.Prestige is > 0 and <= 99 ? (int?)p.Prestige : null,
        classSolo = p.Solo is { } s ? new { classId = s.ClassId, grade = s.Grade, rate = s.Rate } : null,
        classTeam = p.Team is { } t ? new { classId = t.ClassId, grade = t.Grade, rate = t.Rate } : null,
        favorites = p.Favorites.Take(MaxFavorites),
        topSuits = p.TopSuits.Take(MaxTopSuits).Select(x => new { id = x.Id, uses = x.Uses }),
        modes = p.Modes.Where(m => PlayerProfiles.SharedModes.Contains(m.Mode)).Take(MaxModes).Select(m => new { mode = m.Mode, wins = m.Wins, losses = m.Losses }),
        title = p.TitleText.Length > 0 ? p.TitleText : null,
        titleId = p.TitleId > 0 ? (uint?)p.TitleId : null,
        gaugeId = p.GaugeId > 0 ? (uint?)p.GaugeId : null,
        recent = p.Recent.Where(r => PlayerProfiles.SharedModes.Contains(r.Mode)).Take(MaxRecent).Select(r => new { mode = r.Mode, win = r.Win, suitId = r.SuitId }),
    };

    private static long N(JsonNode? n, long max) =>
        n is JsonValue v && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d >= 0 && d <= max ? (long)d : 0;
    private static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>A profile from the matchmaker, re-checked: anything unknown or out of range is dropped.</summary>
    public static PlayerProfile? FromRemote(JsonNode? n, string key, string name)
    {
        if (n is not JsonObject o || PlayerProfiles.CleanKey(S(o["key"])) != key) return null;
        ProfileClass? Cls(JsonNode? c)
        {
            if (c is not JsonObject co) return null;
            var id = (uint)N(co["classId"], 4);
            if (id == 0) return null;
            var rate = co["rate"] is JsonValue rv && double.TryParse(rv.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var r) && double.IsFinite(r) && r is >= 0 and <= 100_000 ? Math.Round(r, 2) : 0;
            return new ProfileClass(id, (uint)N(co["grade"], 10), rate);
        }
        var favs = (o["favorites"] as JsonArray ?? new()).Select(x => (uint)N(x, 999_999)).Where(x => x > 0).Distinct().Take(MaxFavorites).ToList();
        var top = (o["topSuits"] as JsonArray ?? new()).OfType<JsonObject>().Select(x => new ProfileSuit((uint)N(x["id"], 999_999), N(x["uses"], 10_000_000)))
            .Where(x => x.Id > 0 && x.Uses > 0).Take(MaxTopSuits).ToList();
        var modes = (o["modes"] as JsonArray ?? new()).OfType<JsonObject>().Select(x => new ProfileMode(S(x["mode"]) ?? "", N(x["wins"], 10_000_000), N(x["losses"], 10_000_000)))
            .Where(m => PlayerProfiles.SharedModes.Contains(m.Mode) && m.Wins + m.Losses > 0).Take(MaxModes).ToList();
        var recent = (o["recent"] as JsonArray ?? new()).OfType<JsonObject>()
            .Select(x => new ProfileResult(S(x["mode"]) ?? "", x["win"] is JsonValue wv && wv.TryGetValue<bool>(out var w) && w, (uint)N(x["suitId"], 999_999)))
            .Where(r => PlayerProfiles.SharedModes.Contains(r.Mode)).Take(MaxRecent).ToList();
        return new PlayerProfile(key, name, (uint)N(o["level"], 9999), (uint)N(o["prestige"], 99), Cls(o["classSolo"]), Cls(o["classTeam"]),
            favs, top, modes, (uint)N(o["titleId"], 999_999), PlayerProfiles.CleanText(S(o["title"])), (uint)N(o["gaugeId"], 999_999), 0, recent);
    }
}
