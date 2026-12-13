using Exvs2.CardServer.Core.Cards;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Core.Stats;

public sealed record UsageRow(uint Id, long Battles, long Wins)
{
    public double WinRate => Battles == 0 ? 0 : Math.Round(100.0 * Wins / Battles, 1);
}
public sealed record UsageReport(IReadOnlyList<UsageRow> Suits, IReadOnlyList<UsageRow> Bursts, long Battles, int Cards);

public sealed record LeaderRow(int Rank, string Name, bool Hidden, bool Mine, uint Prestige, uint Level, uint Exp, uint Wins, uint Losses)
{
    /// <summary>[2026-11-22] Favorite suit: the suit this card played most (online PvP), else its first favorite slot; 0 = none.</summary>
    public uint FavMsId { get; init; }
    /// <summary>[2026-11-22] Solo class (team when solo is unset) and grade, like the player list flair.</summary>
    public uint ClassId { get; init; }
    public uint Grade { get; init; }
    /// <summary>[2026-11-22] This pilot's rank among this Client's cards by battles on <see cref="FavMsId"/> (0 = none).</summary>
    public int SuitRank { get; init; }
}
public sealed record ClassRow(int Rank, string Name, bool Hidden, bool Mine, uint ClassId, double Rate)
{
    /// <summary>[2026-11-25 class-rank] Grade 1–10 (the card's, else the one its rate gives; 0 = unknown) and this
    /// board's class-match record.</summary>
    public uint Grade { get; init; }
    public uint Wins { get; init; }
    public uint Losses { get; init; }
    public uint Matches => Wins + Losses;
    public double WinRate => Matches == 0 ? 0 : Math.Round(100.0 * Wins / Matches, 1);
}
public sealed record Leaderboards(IReadOnlyList<LeaderRow> Level, IReadOnlyList<ClassRow> Solo, IReadOnlyList<ClassRow> Team, int Cards);

/// <summary>
/// [2026-11-19] Suit usage and leaderboards, the old server's numbers worked out from this Client's own data.
///
/// Suit and burst usage (old "Mobile suit usage" page): online PvP battles and wins per suit / burst type. A card
/// imported from the old server brings its per-suit PvP and burst totals (kept in legacy_cards.extra); battles played
/// here are the card's "vsm-on" results (the import never writes those, and each is in the ledger once by its
/// idempotency key). Old battle-history rows ("legacy-battle") are never counted again, and a re-import replaces the
/// imported totals instead of adding to them, so nothing doubles.
///
/// Leaderboards (old "Player level ranks"): dense rank by player level, experience, then total wins / fewer losses, top 100, with
/// total wins / losses; plus the solo and team class boards (every class, by class then rate; see Boards). A card whose owner turned off
/// "Show player level" is still ranked (the order stays the old server's) and, since [2026-12-13 show names], shows its
/// real name like every other card ("Hidden pilot" only for a card with no name). No card ids,
/// pilot ids or access data leave this class; <c>Mine</c> marks the signed-in card's own row.
/// </summary>
public sealed class PlayStats(Database db, Func<IReadOnlyList<Response.Types.LoadClassMatch.Types.ClassGradeThreshold>>? grades = null)
{
    public const int Top = 100;
    /// <summary>The highest class (Extreme). The class boards used to list only this class.</summary>
    public const uint TopClass = 4;

    private sealed record CardRow(long Id, string Name, Response.Types.PreLoadCard.Types.LoadPlayer Profile, Response.Types.PreLoadCard.Types.MobileUserGroup User, long? ImportedAt, JsonObject? Tables);

    private IEnumerable<CardRow> Cards(SqliteConnection c, long? only)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT c.card_id, c.name, c.profile, c.user_data, l.imported_at, l.extra FROM cards c LEFT JOIN legacy_cards l ON l.card_id = c.card_id"
            + (only is null ? "" : " WHERE c.card_id = $c");
        if (only is { } o) cmd.Parameters.AddWithValue("$c", o);
        using var r = cmd.ExecuteReader();
        var list = new List<CardRow>();
        while (r.Read())
        {
            JsonObject? tables = null;
            if (!r.IsDBNull(5)) try { tables = (JsonNode.Parse(r.GetString(5)) as JsonObject)?["tables"] as JsonObject; } catch (System.Text.Json.JsonException) { }
            list.Add(new CardRow(r.GetInt64(0), r.GetString(1),
                Response.Types.PreLoadCard.Types.LoadPlayer.Parser.ParseFrom((byte[])r[2]),
                Response.Types.PreLoadCard.Types.MobileUserGroup.Parser.ParseFrom((byte[])r[3]),
                r.IsDBNull(4) ? null : r.GetInt64(4), tables));
        }
        return list;
    }

    private static long L(JsonNode? n) => n is JsonValue v && (v.TryGetValue<long>(out var l) || (v.TryGetValue<double>(out var d) && (l = (long)d) == l) || (v.TryGetValue<string>(out var s) && long.TryParse(s, out l))) ? l : 0;
    private static IEnumerable<JsonObject> Rows(JsonObject? tables, string t) => (tables?[t] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>();

    /// <summary>[2026-11-22] Online PvP battles per suit for every card: imported totals plus live "vsm-on" results.</summary>
    private Dictionary<long, Dictionary<uint, long>> SuitBattles(SqliteConnection c)
    {
        var d = new Dictionary<long, Dictionary<uint, long>>();
        void Add(long card, uint ms, long b) { if (ms == 0 || b <= 0) return; if (!d.TryGetValue(card, out var m)) d[card] = m = new(); m[ms] = m.GetValueOrDefault(ms) + b; }
        foreach (var card in Cards(c, null))
            foreach (var row in Rows(card.Tables, "exvs2ob_ms_pvp_stat"))
                if (L(row["MstMobileSuitId"]) is > 0 and <= uint.MaxValue and var id) Add(card.Id, (uint)id, L(row["TotalBattleCount"]));
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT r.card_id, r.payload FROM results r WHERE r.kind = 'vsm-on'";
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            Request.Types.SaveVsmOnResult m;
            try { m = Request.Types.SaveVsmOnResult.Parser.ParseFrom((byte[])rd[1]); } catch (InvalidProtocolBufferException) { continue; }
            if (m.Result is { } res) Add(rd.GetInt64(0), res.MstMobileSuitId, 1);
        }
        return d;
    }

    private sealed class UsageAcc
    {
        public readonly Dictionary<uint, (long B, long W)> Suits = new(), Bursts = new();
        public long Battles;
        public bool Real;   // a card that exists (a result of a removed card still counts in the total, as before)
        public void Add(Dictionary<uint, (long B, long W)> d, uint k, long b, long w) { var x = d.GetValueOrDefault(k); d[k] = (x.B + b, x.W + w); }
        public void Merge(UsageAcc o)
        {
            foreach (var (k, v) in o.Suits) Add(Suits, k, v.B, v.W);
            foreach (var (k, v) in o.Bursts) Add(Bursts, k, v.B, v.W);
            Battles += o.Battles;
        }
        public UsageReport Report(int cards)
        {
            static List<UsageRow> Sorted(Dictionary<uint, (long B, long W)> d) =>
                d.Where(x => x.Value.B > 0).Select(x => new UsageRow(x.Key, x.Value.B, x.Value.W)).OrderByDescending(x => x.Battles).ThenBy(x => x.Id).ToList();
            return new UsageReport(Sorted(Suits), Sorted(Bursts), Battles, cards);
        }
    }

    /// <summary>One pass over the cards (imported totals) and the saved online results, kept per card.</summary>
    private Dictionary<long, UsageAcc> CollectUsage(SqliteConnection c, long? cardId)
    {
        var per = new Dictionary<long, UsageAcc>();
        UsageAcc Of(long id) { if (!per.TryGetValue(id, out var a)) per[id] = a = new UsageAcc(); return a; }
        foreach (var card in Cards(c, cardId))
        {
            var a = Of(card.Id); a.Real = true;
            foreach (var row in Rows(card.Tables, "exvs2ob_ms_pvp_stat"))
                if (L(row["MstMobileSuitId"]) is > 0 and <= uint.MaxValue and var id) a.Add(a.Suits, (uint)id, L(row["TotalBattleCount"]), L(row["TotalWinCount"]));
            foreach (var row in Rows(card.Tables, "exvs2ob_player_burst_statistic"))
                a.Add(a.Bursts, (uint)Math.Clamp(L(row["BurstType"]), 0, uint.MaxValue), L(row["TotalBattle"]), L(row["TotalWin"]));
        }
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT r.card_id, r.payload FROM results r WHERE r.kind = 'vsm-on'
            """ + (cardId is null ? "" : " AND r.card_id = $c");
        if (cardId is { } cid) cmd.Parameters.AddWithValue("$c", cid);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            Request.Types.SaveVsmOnResult m;
            try { m = Request.Types.SaveVsmOnResult.Parser.ParseFrom((byte[])r[1]); } catch (InvalidProtocolBufferException) { continue; }
            if (m.Result is not { } res) continue;
            var a = Of(r.GetInt64(0));
            a.Battles++;
            long w = res.WinFlag ? 1 : 0;
            if (res.MstMobileSuitId != 0) a.Add(a.Suits, res.MstMobileSuitId, 1, w);
            a.Add(a.Bursts, res.BurstType, 1, w);
        }
        return per;
    }

    /// <summary>Per-suit and per-burst usage, server-wide (<paramref name="cardId"/> null) or for one card.</summary>
    public UsageReport Usage(long? cardId = null)
    {
        using var c = db.Open();
        var per = CollectUsage(c, cardId);
        var total = new UsageAcc();
        foreach (var a in per.Values) total.Merge(a);
        return total.Report(per.Values.Count(a => a.Real));
    }

    /// <summary>[2026-12-13 suit usage] Every card's own usage in one pass (the card's imported totals plus its saved online results),
    /// for the leaderboard snapshot that lets a matchmaker add up suit usage. Cards with no battles are left out.</summary>
    public Dictionary<long, UsageReport> UsageByCard()
    {
        using var c = db.Open();
        return CollectUsage(c, null).Where(kv => kv.Value.Real).Select(kv => (kv.Key, R: kv.Value.Report(1))).Where(x => x.R.Suits.Count > 0 || x.R.Bursts.Count > 0).ToDictionary(x => x.Key, x => x.R);
    }

    /// <summary>[2026-11-28] Every card's favorite suit, the one the Leaderboards page shows for local cards: the suit with the
    /// most online battles, else the first favourite suit on the card, else absent. The community board snapshot sends this
    /// as topSuitId (it always sent 0, so "Favorite suit" was blank on every community board).</summary>
    public Dictionary<long, uint> FavoriteSuits()
    {
        using var c = db.Open();
        var bySuit = SuitBattles(c);
        var d = new Dictionary<long, uint>();
        foreach (var r in Cards(c, null))
        {
            uint fav = 0;
            if (bySuit.TryGetValue(r.Id, out var m) && m.Count > 0) fav = m.OrderByDescending(x => x.Value).ThenBy(x => x.Key).First().Key;
            else foreach (var f in r.User.FavoriteMobileSuits) if (f.MstMobileSuitId != 0) { fav = f.MstMobileSuitId; break; }
            if (fav != 0) d[r.Id] = fav;
        }
        return d;
    }

    public Leaderboards Boards(long? mine = null)
    {
        using var c = db.Open();
        var cards = Cards(c, null).ToList();
        uint Prestige(CardRow r) => (uint)Math.Clamp(Rows(r.Tables, "exvs2ob_battle_player_level").Select(x => L(x["PrestigeId"])).DefaultIfEmpty(0).Max(), 0, uint.MaxValue);
        // [2026-12-13 show names] Every card shows its real name, also one whose owner turned off "Show player level" (that
        // in-game setting still works in the game). "Hidden pilot" is only the fallback for a card with no name at all.
        string Shown(CardRow r) => string.IsNullOrWhiteSpace(r.Name) ? "Hidden pilot" : r.Name;
        bool Unnamed(CardRow r) => string.IsNullOrWhiteSpace(r.Name);

        // [2026-11-22] favorite suit, class and suit rank columns (only missing for a card with no name)
        var bySuit = SuitBattles(c);
        uint Fav(CardRow r)
        {
            if (bySuit.TryGetValue(r.Id, out var m) && m.Count > 0) return m.OrderByDescending(x => x.Value).ThenBy(x => x.Key).First().Key;
            foreach (var f in r.User.FavoriteMobileSuits) if (f.MstMobileSuitId != 0) return f.MstMobileSuitId;
            return 0;
        }
        int SuitRank(long id, uint ms)
        {
            var mine = bySuit.TryGetValue(id, out var m) ? m.GetValueOrDefault(ms) : 0;
            if (ms == 0 || mine <= 0) return 0;
            return 1 + bySuit.Values.Select(x => x.GetValueOrDefault(ms)).Distinct().Count(b => b > mine);   // dense rank
        }
        LeaderRow Flair(LeaderRow row, CardRow r)
        {
            if (row.Hidden) return row;
            var fav = Fav(r);
            uint cls = r.Profile.ClassIdSolo, grade = SoloGrade(r);
            if (cls == 0) { cls = r.Profile.ClassIdTeam; grade = TeamGrade(r); }
            return row with { FavMsId = fav, ClassId = cls, Grade = cls == 0 ? 0 : grade, SuitRank = SuitRank(r.Id, fav) };
        }
        // [2026-11-25 class-rank] the cabs never report a grade (always 0): show the one the LoadClassMatch bands give
        IReadOnlyList<Response.Types.LoadClassMatch.Types.ClassGradeThreshold>? table = null;
        try { table = grades?.Invoke(); } catch (Exception) { table = null; }
        uint SoloGrade(CardRow r) => ClassRank.Shown(r.Profile.GradeSolo, table, false, r.Profile.ClassIdSolo, r.Profile.RateSolo);
        uint TeamGrade(CardRow r) => ClassRank.Shown(r.Profile.GradeTeam, table, true, r.Profile.ClassIdTeam, r.Profile.RateTeam);
        // [2026-11-24 leaderboard-ranks] Order like the Server-Infinite 1.2.0 (Infinite Boost) rank view: player level, then
        // exp; 1.2.0 dropped prestige from it (UpgradeToVersion120). That view stops there, so pilots with the same level
        // and exp all shared rank 1 (live on the PC: four cards at level 1 / exp 30). Ties now go to more total wins, then
        // fewer losses; only cards equal on all four share a rank. Prestige stays in its column.
        var level = cards.Select(r => (r, p: Prestige(r)))
            .OrderByDescending(x => x.r.Profile.PlayerLevelId).ThenByDescending(x => x.r.Profile.PlayerExp)
            .ThenByDescending(x => x.r.Profile.TotalWin).ThenBy(x => x.r.Profile.TotalLose)
            .ThenBy(x => x.r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var levelRows = new List<LeaderRow>();
        int rank = 0; (uint, uint, uint, uint)? prev = null;
        foreach (var (r, p) in level)
        {
            var key = (r.Profile.PlayerLevelId, r.Profile.PlayerExp, r.Profile.TotalWin, r.Profile.TotalLose);
            if (prev != key) { rank++; prev = key; }   // DENSE_RANK
            if (rank > Top) break;
            levelRows.Add(Flair(new LeaderRow(rank, Shown(r), Unnamed(r), r.Id == mine, p, r.Profile.PlayerLevelId, r.Profile.PlayerExp, r.Profile.TotalWin, r.Profile.TotalLose), r));
        }
        // [2026-11-25 class-rank] Every card with a class match on that board (it used to list only class 4, which no
        // card reaches: neither server promotes, so both boards stayed empty). Ordered like the matchmaker's community
        // board (LeaderboardStore): class, then rate, then the Wilson lower bound of the win rate, then matches; cards
        // equal on all of those share a rank (dense, like the level board).
        List<ClassRow> Class(Func<CardRow, uint> cls, Func<CardRow, float> rate, Func<CardRow, uint> grade, Func<CardRow, (uint W, uint L)> wl)
        {
            var ordered = cards
                .Where(x => cls(x) is >= ClassRank.MinClass and <= ClassRank.MaxClass && wl(x) is var m && m.W + m.L > 0)
                .Select(x => (r: x, c: cls(x), rate: Math.Round(rate(x), 2), wl: wl(x)))
                .OrderByDescending(x => x.c).ThenByDescending(x => x.rate)
                .ThenByDescending(x => Wilson(x.wl.W, x.wl.W + x.wl.L)).ThenByDescending(x => x.wl.W + x.wl.L)
                .ThenBy(x => x.r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.r.Id).ToList();
            var rows = new List<ClassRow>(); int k = 0; (uint, double, uint, uint)? last = null;
            foreach (var x in ordered)
            {
                var key = (x.c, x.rate, x.wl.W, x.wl.L);
                if (last != key) { k++; last = key; }
                if (k > Top) break;
                rows.Add(new ClassRow(k, Shown(x.r), Unnamed(x.r), x.r.Id == mine, x.c, x.rate)
                    { Grade = grade(x.r), Wins = x.wl.W, Losses = x.wl.L });
            }
            return rows;
        }
        return new Leaderboards(levelRows,
            Class(r => r.Profile.ClassIdSolo, r => r.Profile.RateSolo, SoloGrade, r => (r.Profile.ClassSoloWin, r.Profile.ClassSoloLose)),
            Class(r => r.Profile.ClassIdTeam, r => r.Profile.RateTeam, TeamGrade, r => (r.Profile.ClassTeamWin, r.Profile.ClassTeamLose)), cards.Count);
    }

    /// <summary>Lower bound of the 95% Wilson score interval (the matchmaker's LeaderboardStore.Wilson): 9-1 ranks below 45-5.</summary>
    public static double Wilson(uint wins, uint matches)
    {
        if (matches == 0) return 0;
        const double z = 1.96;
        double n = matches, p = wins / n;
        return (p + z * z / (2 * n) - z * Math.Sqrt((p * (1 - p) + z * z / (4 * n)) / n)) / (1 + z * z / n);
    }
}
