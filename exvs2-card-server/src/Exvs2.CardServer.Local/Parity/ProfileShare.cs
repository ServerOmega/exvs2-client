using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Stats;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-08 profiles] The old per-card "Share my profile with other players" switch is retired: every profile is
/// always shared. The old file (data/profile-share.json, the local card ids that turned sharing off) is backed up as
/// profile-share.json.bak-web-… and removed on first load, so a card that had sharing off becomes shared.
/// <see cref="IsSharing"/> is always true; <see cref="Set"/> is ignored.
/// </summary>
public sealed class ProfileShareStore
{
    public const bool Default = true;
    public const string FileName = "profile-share.json";
    private readonly string _file;

    /// <summary>Path of the backup written when a leftover file was retired; null if there was none.</summary>
    public string? BackupPath { get; private set; }

    public ProfileShareStore(string dataDir)
    {
        _file = Path.Combine(dataDir, FileName);
        Retire();
    }

    /// <summary>Always true. The share switch is gone.</summary>
    public bool IsSharing(long cardId) => true;

    /// <summary>Ignored: nobody can stop sharing their profile.</summary>
    public void Set(long cardId, bool share) { }

    void Retire()
    {
        try
        {
            if (!File.Exists(_file)) return;
            var bak = Exvs2.CardServer.Local.GameFiles.BackupNames.Unique(_file + ".bak-web-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            File.Copy(_file, bak);
            File.Delete(_file);
            BackupPath = bak;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>[2026-11-22 profiles] The wire form of a shared profile, both ways. Only the listed fields, in range.</summary>
public static class ProfileWire
{
    public const int MaxTopSuits = 8, MaxFavorites = 5, MaxModes = 10, MaxRecent = 10, MaxFoes = 3, MaxRates = 20;

    /// <summary>The summary sent with presence (exvs2-matchmaking ONLINE_MATCHMAKING.md "Shared player profiles").</summary>
    public static object Summary(PlayerProfile p) => new
    {
        key = p.Key,
        level = p.Level is > 0 and <= 9999 ? (int?)p.Level : null,
        prestige = p.Prestige is > 0 and <= 99 ? (int?)p.Prestige : null,
        classSolo = p.Solo is { } s ? new { classId = s.ClassId, grade = s.Grade, rate = s.Rate } : null,
        classTeam = p.Team is { } t ? new { classId = t.ClassId, grade = t.Grade, rate = t.Rate } : null,
        favorites = p.Favorites.Take(MaxFavorites),
        topSuits = p.TopSuits.Take(MaxTopSuits).Select(x => new { id = x.Id, uses = x.Uses, wins = x.Wins, losses = x.Losses }),
        modes = p.Modes.Where(m => PlayerProfiles.SharedModes.Contains(m.Mode)).Take(MaxModes).Select(m => new { mode = m.Mode, wins = m.Wins, losses = m.Losses }),
        title = p.TitleText.Length > 0 ? p.TitleText : null,
        titleId = p.TitleId > 0 ? (uint?)p.TitleId : null,
        gaugeId = p.GaugeId > 0 ? (uint?)p.GaugeId : null,
        recent = p.Recent.Where(r => PlayerProfiles.SharedModes.Contains(r.Mode)).Take(MaxRecent).Select(r => new
        {
            mode = r.Mode, win = r.Win, suitId = r.SuitId,
            at = r.PlayedAt is { } t && t.ToUnixTimeSeconds() > 0 ? (long?)t.ToUnixTimeSeconds() : null,
            mate = r.Mate is { } m ? Player(m) : null,
            foes = r.Foes.Take(MaxFoes).Select(Player).ToList(),
        }),
        // [2026-12-08 profile] optional extras; a matchmaker that doesn't know them drops them
        streak = p.Streak is { } st ? new { win = st.Win, count = st.Count } : null,
        rateHistory = p.SoloRates.Count >= 3 || p.TeamRates.Count >= 3
            ? new { solo = p.SoloRates.TakeLast(MaxRates).ToList(), team = p.TeamRates.TakeLast(MaxRates).ToList() } : null,
        partner = p.Partner is { } pt ? new { name = pt.Name, matches = pt.Matches, wins = pt.Wins, key = pt.Key } : null,
    };

    private static object Player(ProfilePlayer x) => new { name = x.Name, suitId = x.SuitId, cpu = x.Cpu ? true : (bool?)null, key = x.Key };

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
        var top = (o["topSuits"] as JsonArray ?? new()).OfType<JsonObject>().Select(x =>
            {
                var uses = N(x["uses"], 10_000_000);
                // wins and losses are optional (older Clients don't send them) and must add up to the battles
                var hasWl = x["wins"] is JsonValue && x["losses"] is JsonValue;
                long w = N(x["wins"], 10_000_000), l = N(x["losses"], 10_000_000);
                return new ProfileSuit((uint)N(x["id"], 999_999), uses) { Wins = hasWl && w + l == uses ? w : null, Losses = hasWl && w + l == uses ? l : null };
            })
            .Where(x => x.Id > 0 && x.Uses > 0).Take(MaxTopSuits).ToList();
        var modes = (o["modes"] as JsonArray ?? new()).OfType<JsonObject>().Select(x => new ProfileMode(S(x["mode"]) ?? "", N(x["wins"], 10_000_000), N(x["losses"], 10_000_000)))
            .Where(m => PlayerProfiles.SharedModes.Contains(m.Mode) && m.Wins + m.Losses > 0).Take(MaxModes).ToList();
        var now = DateTimeOffset.UtcNow;
        ProfilePlayer? Who(JsonNode? n)
        {
            if (n is not JsonObject po) return null;
            var nm = PlayerProfiles.CleanText(S(po["name"]));
            var pk = PlayerProfiles.CleanKey(S(po["key"]));
            return new ProfilePlayer(nm, (uint)N(po["suitId"], 999_999), po["cpu"] is JsonValue cv && cv.TryGetValue<bool>(out var c) && c) { Key = pk };
        }
        var recent = (o["recent"] as JsonArray ?? new()).OfType<JsonObject>()
            .Select(x =>
            {
                var at = N(x["at"], 4_102_444_800);   // unix seconds up to 2100; a time in the future is dropped
                return new ProfileResult(S(x["mode"]) ?? "", x["win"] is JsonValue wv && wv.TryGetValue<bool>(out var w) && w, (uint)N(x["suitId"], 999_999),
                    at > 0 && at <= now.ToUnixTimeSeconds() + 3600 ? DateTimeOffset.FromUnixTimeSeconds(at) : null)
                {
                    Mate = Who(x["mate"]),
                    Foes = (x["foes"] as JsonArray ?? new()).Select(Who).Where(f => f is not null).Select(f => f!).Take(MaxFoes).ToList(),
                };
            })
            .Where(r => PlayerProfiles.SharedModes.Contains(r.Mode)).Take(MaxRecent).ToList();
        IReadOnlyList<double> Rates(JsonNode? a)
        {
            var pts = (a as JsonArray ?? new()).Select(x => x is JsonValue v && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d is >= 0 and <= 100_000 ? (double?)Math.Round(d, 1) : null)
                .Where(d => d is not null).Select(d => d!.Value).TakeLast(MaxRates).ToList();
            return pts.Count >= 3 ? pts : Array.Empty<double>();
        }
        ProfileStreak? streak = o["streak"] is JsonObject so && N(so["count"], 100_000) is > 0 and var sc ? new ProfileStreak(so["win"] is JsonValue sw && sw.TryGetValue<bool>(out var swv) && swv, (int)sc) : null;
        ProfilePartner? partner = null;
        if (o["partner"] is JsonObject po2 && PlayerProfiles.CleanText(S(po2["name"])) is { Length: > 0 } pn && N(po2["matches"], 100_000) is > 0 and var pm)
            partner = new ProfilePartner(pn, (int)pm, (int)Math.Min(N(po2["wins"], 100_000), pm)) { Key = PlayerProfiles.CleanKey(S(po2["key"])) };
        var rh = o["rateHistory"] as JsonObject;
        return new PlayerProfile(key, name, (uint)N(o["level"], 9999), (uint)N(o["prestige"], 99), Cls(o["classSolo"]), Cls(o["classTeam"]),
            favs, top, modes, (uint)N(o["titleId"], 999_999), PlayerProfiles.CleanText(S(o["title"])), (uint)N(o["gaugeId"], 999_999), 0, recent)
        {
            Streak = streak, SoloRates = Rates(rh?["solo"]), TeamRates = Rates(rh?["team"]), Partner = partner,
        };
    }
}
