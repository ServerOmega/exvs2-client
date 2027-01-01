using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Storage;

namespace Exvs2.CardServer.Core.Stats;

public sealed record ProfileClass(uint ClassId, uint Grade, double Rate);
public sealed record ProfileSuit(uint Id, long Uses)
{
    /// <summary>[2026-12-08 profile] Wins and losses with this suit (null: the source didn't say, e.g. an older Client).</summary>
    public long? Wins { get; init; }
    public long? Losses { get; init; }
}
public sealed record ProfileMode(string Mode, long Wins, long Losses)
{
    public double WinRate => Wins + Losses == 0 ? 0 : Math.Round(100.0 * Wins / (Wins + Losses), 1);
}
public sealed record ProfileResult(string Mode, bool Win, uint SuitId, DateTimeOffset? PlayedAt = null)
{
    /// <summary>[2026-12-08 profile] The teammate and opponents of that match (names as the owner's Client knew them), when the source has them.</summary>
    public ProfilePlayer? Mate { get; init; }
    public IReadOnlyList<ProfilePlayer> Foes { get; init; } = Array.Empty<ProfilePlayer>();
    /// <summary>The saved server's name the match was played through (the owner's own label; local profiles only).</summary>
    public string? Server { get; init; }
}

/// <summary>[2026-12-08 profile] Another player in a recent match: a name (a CPU is "CPU"), the suit they flew and, when known, their opaque profile key.</summary>
public sealed record ProfilePlayer(string Name, uint SuitId, bool Cpu = false)
{
    public string? Key { get; init; }
}

/// <summary>[2026-12-08 profile] How many results in a row the player has won (Win) or lost, newest first.</summary>
public sealed record ProfileStreak(bool Win, int Count);

/// <summary>[2026-12-08 profile] The player's most frequent teammate: how many matches together and how many were won.</summary>
public sealed record ProfilePartner(string Name, int Matches, int Wins)
{
    public string? Key { get; init; }
}

/// <summary>
/// [2026-11-22 profiles] A read-only player profile: name, level / prestige, solo and team class (with rate), favorite
/// and most-used suits, win / loss by mode, title, gauge, badge and the last results. Master ids, numbers and the title
/// text only: never card ids, pilot ids, access codes, chip ids, serials or addresses. <see cref="Key"/> is the card's
/// opaque profile key (<see cref="CardKeys.ProfileKey"/>).
/// </summary>
public sealed record PlayerProfile(
    string Key, string Name, uint Level, uint Prestige, ProfileClass? Solo, ProfileClass? Team,
    IReadOnlyList<uint> Favorites, IReadOnlyList<ProfileSuit> TopSuits, IReadOnlyList<ProfileMode> Modes,
    uint TitleId, string TitleText, uint GaugeId, uint BadgeId, IReadOnlyList<ProfileResult> Recent)
{
    /// <summary>[2026-12-08 profile] Current win or loss streak over the player's results (null: none known).</summary>
    public ProfileStreak? Streak { get; init; }
    /// <summary>Class rate after each recent class match, oldest first (empty: not known).</summary>
    public IReadOnlyList<double> SoloRates { get; init; } = Array.Empty<double>();
    public IReadOnlyList<double> TeamRates { get; init; } = Array.Empty<double>();
    public ProfilePartner? Partner { get; init; }

    /// <summary>The fields a player always shows (they were shared before profiles existed): name, class / grade and
    /// favorite suit. Everything else is an "extra" governed by "Share my profile with other players".</summary>
    public PlayerProfile BasicOnly() => this with
    {
        Level = 0, Prestige = 0,
        Solo = Solo is null ? null : Solo with { Rate = 0 }, Team = Team is null ? null : Team with { Rate = 0 },
        Favorites = Favorites.Take(1).ToList(), TopSuits = Array.Empty<ProfileSuit>(), Modes = Array.Empty<ProfileMode>(),
        TitleId = 0, TitleText = "", GaugeId = 0, Recent = Array.Empty<ProfileResult>(),
        Streak = null, SoloRates = Array.Empty<double>(), TeamRates = Array.Empty<double>(), Partner = null,
    };
}

/// <summary>[2026-11-22 profiles] Builds <see cref="PlayerProfile"/>s from this Client's own cards and results.</summary>
public sealed class PlayerProfiles(Database db)
{
    /// <summary>[2026-12-13] The grade bands this Client sends the cabs (LoadClassMatch). The cabs never store a grade on the card (they
    /// report 0), so a profile's grade is the one these bands give for its rate, like the leaderboards show
    /// (<see cref="Cards.ClassRank.Shown"/>). Null: the stored grade is used as is (0 = not known).</summary>
    public Func<IReadOnlyList<Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold>?>? Grades { get; set; }

    internal PlayerProfiles(Database db, TimeProvider time) : this(db) => _time = time;
    public const int MaxTopSuits = 8, MaxFavorites = 5, MaxRecent = 10, MaxTitleChars = 40, MaxRates = 20;
    /// <summary>Modes a shared profile may carry (the matchmaker accepts the same list).</summary>
    public static readonly string[] SharedModes = { "class-solo", "class-team", "free", "fes", "shuffle", "private", "online", "tournament", "offline", "cpu" };

    public static bool ValidKey(string? key) => key is { Length: 32 } && key.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static string? CleanKey(string? key) => (key ?? "").Trim().ToLowerInvariant() is var k && ValidKey(k) ? k : null;

    // ---- [2026-11-23] card index cache: profile key -> card, name -> cards, card -> key, pilot -> card ----
    // Built from one pass over the cards table (and one HMAC per card) instead of on every /api/profile call. Valid while
    // CardStore.Version (bumped after every committed card insert / update in this process) is unchanged, and at most
    // CacheTtl old, which covers changes another process makes (the offline import CLI). The version is read BEFORE the
    // table, so a change that commits during a rebuild leaves the cache marked old and the next call rebuilds again.
    public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);
    private sealed record Index(long Version, long BuiltAt, Dictionary<string, long> ByKey, Dictionary<string, List<long>> ByName,
        Dictionary<long, string> KeyOf, Dictionary<uint, (long Id, string Name)> ByPilot);
    private Index? _index;
    private readonly object _gate = new();
    private readonly TimeProvider _time = TimeProvider.System;
    /// <summary>How many times the index was built (tests).</summary>
    public int Rebuilds { get; private set; }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Database, PlayerProfiles> Shared = new();
    /// <summary>One instance (and one cache) per database, shared by every page that looks cards up.</summary>
    public static PlayerProfiles For(Database db) => Shared.GetValue(db, d => new PlayerProfiles(d));

    /// <summary>The local card with this profile key (null = not one of this Client's cards).</summary>
    public long? CardOfKey(string? key)
    {
        var k = CleanKey(key);
        if (k is null) return null;
        return Current().ByKey.TryGetValue(k, out var id) ? id : null;
    }

    /// <summary>Local cards whose name is exactly <paramref name="name"/> (ordinal, trimmed).</summary>
    public IReadOnlyList<long> CardsNamed(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Array.Empty<long>();
        return Current().ByName.TryGetValue(name.Trim(), out var ids) ? ids.ToList() : Array.Empty<long>();
    }

    public string? KeyOfCard(long cardId) => Current().KeyOf.GetValueOrDefault(cardId);

    /// <summary>The local card flying this pilot, with its stored name (null = no card here).</summary>
    public (long CardId, string Name)? CardOfPilot(uint pilot) =>
        pilot != 0 && Current().ByPilot.TryGetValue(pilot, out var x) ? x : null;

    /// <summary>Drops the cache (the next lookup rebuilds it).</summary>
    public void Invalidate() { lock (_gate) _index = null; }

    private Index Current()
    {
        var v = Cards.CardStore.Version(db.Path);
        var now = _time.GetTimestamp();
        var cur = Volatile.Read(ref _index);
        if (cur is not null && cur.Version == v && _time.GetElapsedTime(cur.BuiltAt, now) < CacheTtl) return cur;
        lock (_gate)
        {
            cur = _index;
            v = Cards.CardStore.Version(db.Path);
            if (cur is not null && cur.Version == v && _time.GetElapsedTime(cur.BuiltAt, _time.GetTimestamp()) < CacheTtl) return cur;
            var built = _time.GetTimestamp();
            var byKey = new Dictionary<string, long>(StringComparer.Ordinal);
            var byName = new Dictionary<string, List<long>>(StringComparer.Ordinal);
            var keyOf = new Dictionary<long, string>();
            var byPilot = new Dictionary<uint, (long, string)>();
            using (var c = db.Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT card_id, name, card_key, pilot_id FROM cards";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var id = r.GetInt64(0); var name = r.GetString(1); var pilot = r.GetInt64(3);
                    if (pilot is > 0 and <= uint.MaxValue) byPilot[(uint)pilot] = (id, name);
                    byte[] key;
                    try { key = CardKeyAtRest.Unprotect(Path.GetDirectoryName(Path.GetFullPath(db.Path)) ?? ".", (byte[])r[2]); }
                    catch (Exception) { continue; }
                    if (key.Length != 32) continue;
                    var pk = CardKeys.FromKey(key).ProfileKey;
                    byKey[pk] = id; keyOf[id] = pk;
                    var n = name.Trim();
                    if (!byName.TryGetValue(n, out var list)) byName[n] = list = new List<long>();
                    list.Add(id);
                }
            }
            Rebuilds++;
            var idx = new Index(v, built, byKey, byName, keyOf, byPilot);
            Volatile.Write(ref _index, idx);
            return idx;
        }
    }

    public static string CleanText(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var t = new string(s.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(t);
        var sb = new System.Text.StringBuilder(); var n = 0;
        while (e.MoveNext() && n++ < MaxTitleChars) sb.Append(e.GetTextElement());
        return sb.ToString().Trim();
    }

    /// <summary>The full profile of one local card (null = no such card).</summary>
    /// <param name="titleName">The operator's label for a title id (data/playerlist-labels.json), when there is one.</param>
    /// <param name="full">[2026-12-08 profile] The card's whole combat report, when the caller already has it (saves reading the results twice).</param>
    public PlayerProfile? Build(long cardId, Func<uint, string?>? titleName = null, CombatStats.Report? full = null)
    {
        var card = new Cards.CardStore(db).FindById(cardId);
        if (card is null) return null;
        var p = card.Profile; var u = card.User;
        IReadOnlyList<Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold>? table = null;
        try { table = Grades?.Invoke(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        ProfileClass? Cls(uint id, uint grade, float rate, bool team) =>
            id is > 0 and <= 4 ? new ProfileClass(id, Cards.ClassRank.Shown(grade, table, team, id, rate) is > 0 and <= 10 and var g ? g : 0, float.IsFinite(rate) && rate >= 0 ? Math.Round(rate, 2) : 0) : null;
        var report = full ?? new CombatStats(db).ForCard(cardId, MaxRecent, allHistory: true);
        var favs = u.FavoriteMobileSuits.Select(f => f.MstMobileSuitId).Where(x => x is > 0 and <= 999_999).Distinct().Take(MaxFavorites).ToList();
        var top = report.Suits.Where(s => s.SuitId is > 0 and <= 999_999 && s.Battles > 0).Take(MaxTopSuits).Select(s => new ProfileSuit(s.SuitId, s.Battles) { Wins = s.Wins, Losses = s.Losses }).ToList();
        var modes = report.Modes.Where(m => m.Battles > 0).Select(m => new ProfileMode(m.Mode, m.Wins, m.Losses)).ToList();
        var recent = report.History.Where(h => h.Win is not null).Take(MaxRecent)
            .Select(h => new ProfileResult(h.Mode, h.Win == true, h.SuitId is > 0 and <= 999_999 ? h.SuitId : 0, h.PlayedAt)).ToList();
        // [2026-12-08 profile] streak and rate history from the whole history (the report above carries all of it)
        var streak = ProfileStats.Streak(report.History.Where(h => h.Win is not null && SharedModes.Contains(h.Mode)).Select(h => h.Win == true));
        var rateRows = report.History.Where(h => h.AfterRate is not null).Select(h => (h.Mode, h.PlayedAt, h.AfterRate)).ToList();
        var title = u.CustomizeGroup?.DefaultTitleCustomize;
        var titleId = title?.TitleTextId ?? 0;
        var titleText = CleanText(title is { HasCustomText: true } && !string.IsNullOrWhiteSpace(title.CustomText) ? title.CustomText : titleId != 0 ? titleName?.Invoke(titleId) : null);
        var gauge = card.LoadCard.MobileUserGroup?.Customize?.DefaultGaugeDesignId ?? 0;
        return new PlayerProfile(CardKeys.FromKey(card.Key).ProfileKey, card.Name, p.PlayerLevelId, Prestige(cardId),
            Cls(p.ClassIdSolo, p.GradeSolo, p.RateSolo, false), Cls(p.ClassIdTeam, p.GradeTeam, p.RateTeam, true),
            favs, top, modes, titleId is <= 999_999 ? titleId : 0, titleText, gauge is <= 999_999 ? gauge : 0, u.BadgeId is <= 65_535 ? u.BadgeId : 0, recent)
        {
            Streak = streak,
            SoloRates = ProfileStats.RateSeries(rateRows, "class-solo", MaxRates),
            TeamRates = ProfileStats.RateSeries(rateRows, "class-team", MaxRates),
        };
    }

    private uint Prestige(long cardId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT extra FROM legacy_cards WHERE card_id = $c";
        cmd.Parameters.AddWithValue("$c", cardId);
        if (cmd.ExecuteScalar() is not string s) return 0;
        try
        {
            var rows = ((JsonNode.Parse(s) as JsonObject)?["tables"] as JsonObject)?["exvs2ob_battle_player_level"] as JsonArray;
            long max = 0;
            foreach (var row in rows?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
                if (row["PrestigeId"] is JsonValue v && (v.TryGetValue<long>(out var l) || (v.TryGetValue<string>(out var t) && long.TryParse(t, out l))) && l > max) max = l;
            return (uint)Math.Clamp(max, 0, 99);
        }
        catch (JsonException) { return 0; }
    }
}
