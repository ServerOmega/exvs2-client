using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Core.Play;

/// <summary>
/// Per-card combat totals and a full battle history. New matches come from the result ledger (applied versus, CPU,
/// practice, stage and tournament saves). Imported old-server battle rows (kind legacy-battle) fill the history and
/// are not counted again in the totals when the import also brought lifetime tables (ms_pvp_stat /
/// player_battle_statistic). Nothing is double-counted: the ledger is unique by idempotency key.
/// </summary>
public sealed class CombatStats(Database db)
{
    public const int HistoryLimit = 200;

    public sealed record ModeLine(string Mode, long Wins, long Losses, long Battles)
    {
        public double WinRate => Battles == 0 ? 0 : Math.Round(100.0 * Wins / Battles, 1);
    }

    public sealed record SuitLine(uint SuitId, long Battles, long Wins, long Losses, long Damage, long Taken, long? LastPlayedAt)
    {
        public double WinRate => Battles == 0 ? 0 : Math.Round(100.0 * Wins / Battles, 1);
        public long AverageDamage => Battles == 0 ? 0 : Damage / Battles;
        public long AverageTaken => Battles == 0 ? 0 : Taken / Battles;
    }

    public sealed record Totals(long GivenDamage, long TakenDamage, long EnemyDefeated, long NoDamageBattles, long ExBurstDamage, long ClassTenWinStreaks, long Battles);

    /// <summary>[2026-11-23] Cpu: the game's own cpu_flag for that seat (read-only; history shows the seat as CPU).</summary>
    public sealed record Fighter(uint PilotId, string Name, uint SuitId, uint BurstType, uint Downed, uint GivenDamage, uint TakenDamage, bool Cpu = false);

    public sealed record HistoryRow(long ResultId, string Kind, string Mode, DateTimeOffset PlayedAt, bool? Win, uint StageId, uint Score, uint BurstType, uint ElapsedSeconds,
        uint SuitId, uint GivenDamage, uint TakenDamage, Fighter? Self, Fighter? Teammate, IReadOnlyList<Fighter> Opponents, string Matchmaker,
        bool NoDamage = false, uint ExBurstDamage = 0, bool ClassTenWin = false, bool HasNet = false, uint RoomId = 0, uint Revenge = 0,
        float? AfterRate = null)
    {
        /// <summary>[2026-12-08 profile] The class rate the cab reported after this class match (null: not a class match, or no plausible rate).</summary>
        /// <summary>[2026-12-06 room data] A rematch / return match in the same room (the game's revenge_num is above 0).</summary>
        public bool Rematch => Kind == "vsm-on" && Revenge > 0;
        /// <summary>[2026-11-24] The battle stage (the game's stage_id, same ids as the replay header) for versus results
        /// (online, offline, tournament and imported battles). 0 for CPU / practice / stage-mode / training rows: their
        /// StageId is a route or scene number, not a map.</summary>
        public uint MapStageId => IsMapStageKind(Kind) ? StageId : 0;
        public static bool IsMapStageKind(string kind) => kind is "vsm-on" or "vsm" or "vsm-to" or "legacy-battle";
    }
    // [2026-11-23] RoomId (online rows only): lets Match history name other Clients' players from the remembered room view.

    public sealed record Report(Totals Totals, IReadOnlyList<ModeLine> Modes, IReadOnlyList<SuitLine> Suits, IReadOnlyList<HistoryRow> History, int HistoryTotal);

    /// <param name="allHistory">When true, return every history row so a later filter can search the full list (the 200-row cap still applies to the page the API sends back).</param>
    /// <summary>[2026-11-25 server package] The most played suit per leaderboard board (class solo, class team, mix =
    /// free + shuffle), over all of the card's battles: most battles first, then the lowest suit id (the same rule the
    /// old card server's board snapshot used). 0 = none.</summary>
    public (uint ClassSolo, uint ClassTeam, uint Mix) TopSuitsByBoard(long cardId)
    {
        var rows = ForCard(cardId, allHistory: true).History;
        uint Top(Func<string, bool> board) => rows
            .Where(h => h.SuitId is > 0 and <= 100_000_000 && board(h.Mode))
            .GroupBy(h => h.SuitId)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => g.Key).FirstOrDefault();
        return (Top(m => m == "class-solo"), Top(m => m == "class-team"), Top(m => m is "free" or "shuffle"));
    }

    /// <param name="pvpOnly">[2026-12-07 sticker trackers] Count only versus results (online and local) in the totals and suit
    /// lines; the history still lists every row. Imported lifetime tables are versus-only and always count.</param>
    public Report ForCard(long cardId, int historyLimit = 50, bool allHistory = false, bool pvpOnly = false)
    {
        historyLimit = allHistory ? int.MaxValue : Math.Clamp(historyLimit, 1, HistoryLimit);
        using var c = db.Open();
        JsonObject? tables = null;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT extra FROM legacy_cards WHERE card_id = $c";
            cmd.Parameters.AddWithValue("$c", cardId);
            if (cmd.ExecuteScalar() is string s)
                try { tables = (JsonNode.Parse(s) as JsonObject)?["tables"] as JsonObject; } catch (JsonException) { }
        }

        long dmg = 0, taken = 0, defeated = 0, noDmg = 0, burstDmg = 0, tenStreaks = ImportedLong(tables, "exvs2ob_player_battle_statistic", "ClassTenWinStreaks", "TenWinStreaks");
        var modes = new Dictionary<string, (long W, long L)>(StringComparer.Ordinal);
        var suits = new Dictionary<uint, (long B, long W, long L, long D, long T, long? Last)>();
        void AddMode(string mode, bool? win)
        {
            if (win is null) return;
            var x = modes.GetValueOrDefault(mode);
            modes[mode] = (x.W + (win == true ? 1 : 0), x.L + (win == true ? 0 : 1));
        }
        void AddSuit(uint id, bool? win, uint given, uint took, long at)
        {
            if (id == 0) return;
            var x = suits.GetValueOrDefault(id);
            long w = win == true ? 1 : 0, l = win == false ? 1 : 0;
            suits[id] = (x.B + 1, x.W + w, x.L + l, x.D + given, x.T + took, x.Last is { } p && p > at ? p : at);
        }

        foreach (var row in Rows(tables, "exvs2ob_player_battle_statistic").Take(1))
        {
            dmg += L(row, "TotalGivenDamage", "GivenDamage");
            taken += L(row, "TotalTakenDamage", "TakenDamage");
            defeated += L(row, "EnemyDefeatedCount", "EnemyDefeated", "TotalEnemyDefeated");
            noDmg += L(row, "NoDamageBattleCount", "NoDamageBattles");
            burstDmg += L(row, "TotalExBurstDamage", "ExBurstDamage");
        }
        foreach (var row in Rows(tables, "exvs2ob_ms_pvp_stat"))
        {
            var id = (uint)Math.Clamp(L(row, "MstMobileSuitId"), 0, uint.MaxValue);
            if (id == 0) continue;
            var b = L(row, "TotalBattleCount", "TotalBattle");
            var w = L(row, "TotalWinCount", "TotalWin");
            var x = suits.GetValueOrDefault(id);
            suits[id] = (x.B + b, x.W + w, x.L + Math.Max(0, b - w), x.D + L(row, "TotalGivenDamage", "GivenDamage"), x.T + L(row, "TotalTakenDamage", "TakenDamage"), x.Last);
        }

        var history = new List<HistoryRow>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT result_id, kind, played_at, mode, win, matchmaker, payload FROM results WHERE card_id = $c ORDER BY played_at DESC, result_id DESC";
            cmd.Parameters.AddWithValue("$c", cardId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var kind = r.GetString(1);
                var at = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2));
                var payload = (byte[])r[6];
                HistoryRow? row = kind switch
                {
                    "legacy-battle" => FromLegacy(r.GetInt64(0), kind, at, r.IsDBNull(4) ? null : r.GetInt32(4) == 1, r.GetString(5), payload),
                    "vsm-on" => FromOnline(r.GetInt64(0), at, r.GetString(5), payload),
                    "vsm" => FromOffline(r.GetInt64(0), at, r.GetString(5), payload),
                    "vsm-to" => FromTo(r.GetInt64(0), at, r.GetString(5), payload),
                    "vsc" => FromVsc(r.GetInt64(0), at, r.GetString(5), payload),
                    "practice" => FromPractice(r.GetInt64(0), at, r.GetString(5), payload),
                    "stage" => FromStage(r.GetInt64(0), at, r.GetString(5), payload),
                    "vst" => FromVst(r.GetInt64(0), at, r.GetString(5), payload),
                    _ => null,
                };
                if (row is null) continue;
                history.Add(row);
                if (kind != "legacy-battle" && (!pvpOnly || IsVersusKind(kind)))
                {
                    if (row.Win is { } w) AddMode(row.Mode, w);
                    dmg += row.GivenDamage;
                    taken += row.TakenDamage;
                    defeated += row.Self?.Downed ?? 0;
                    if (row.NoDamage) noDmg++;
                    burstDmg += row.ExBurstDamage;
                    if (row.ClassTenWin) tenStreaks++;
                    AddSuit(row.SuitId, row.Win, row.GivenDamage, row.TakenDamage, at.ToUnixTimeSeconds());
                }
            }
        }

        var modeLines = modes.Select(kv => new ModeLine(kv.Key, kv.Value.W, kv.Value.L, kv.Value.W + kv.Value.L)).OrderBy(m => ModeOrder(m.Mode)).ToList();
        var suitLines = suits.Where(x => x.Value.B > 0).Select(x => new SuitLine(x.Key, x.Value.B, x.Value.W, x.Value.L, x.Value.D, x.Value.T, x.Value.Last))
            .OrderByDescending(x => x.Battles).ThenBy(x => x.SuitId).ToList();
        long battles = modeLines.Sum(m => m.Battles);
        if (battles == 0) battles = history.Count(h => h.Win is not null);
        var totals = new Totals(dmg, taken, defeated, noDmg, burstDmg, tenStreaks, battles);
        return new Report(totals, modeLines, suitLines, history.Take(historyLimit).ToList(), history.Count);
    }


    /// <summary>Versus results: online (vsm-on) and local (vsm).</summary>
    public static bool IsVersusKind(string kind) => kind is "vsm-on" or "vsm";

    private static int ModeOrder(string m) => m switch { "class-solo" => 0, "class-team" => 1, "free" => 2, "fes" => 3, "shuffle" => 4, "offline" => 5, "cpu" => 6, "practice" => 7, "stage" => 8, "tournament" => 9, "training" => 10, _ => 20 };

    private static HistoryRow? FromOnline(long id, DateTimeOffset at, string mm, byte[] payload)
    {
        Request.Types.SaveVsmOnResult m;
        try { m = Request.Types.SaveVsmOnResult.Parser.ParseFrom(payload); } catch (InvalidProtocolBufferException) { return null; }
        if (m.Result is not { } r) return null;
        string mode = r.OnlineMatchingMode switch
        {
            OnlineMatchingMode.OmmClass => Exvs2.CardServer.Core.Cards.ClassRank.IsTeam(m) ? "class-team" : "class-solo",
            OnlineMatchingMode.OmmFes => "fes",
            OnlineMatchingMode.OmmFree => m.ShuffleFlag ? "shuffle" : "free",
            OnlineMatchingMode.OmmPrivate => "private",
            _ => m.ShuffleFlag ? "shuffle" : "online",
        };
        var self = new Fighter(0, "", r.MstMobileSuitId, r.BurstType, r.DownedNum, r.GivenDamage, r.TakenDamage);
        var mate = r.Partner is { } p ? Man(p) : null;
        var foes = r.Foes.Select(Man).ToList();
        // [2026-11-20 post-match summary] the game's network report came with it (older saves / other servers may not have one)
        var n = m.NetworkReport;
        var hasNet = n is not null && (n.PcbData.Count > 0 || n.BattlePadInputDelayFrame != 0 || n.BattleStartDelayFrame != 0 || n.TotalPosedFrame != 0 || n.TotalPosedNum != 0);
        return new HistoryRow(id, "vsm-on", mode, at, r.WinFlag, r.StageId, r.ResultScore, r.BurstType, r.VsElapsedTime, r.MstMobileSuitId, r.GivenDamage, r.TakenDamage, self, mate, foes, mm, r.NoDamageFlag, r.BurstGivenDamage, r.TenConsecutiveWinFlag, hasNet, r.RoomId, r.RevengeNum,
            mode is "class-solo" or "class-team" && r.ClassMatchResult is { } cm && Exvs2.CardServer.Core.Cards.ClassRank.PlausibleRate(cm.AfterRate) ? cm.AfterRate : null);
    }

    private static HistoryRow? FromOffline(long id, DateTimeOffset at, string mm, byte[] payload)
    {
        Request.Types.SaveVsmResult m;
        try { m = Request.Types.SaveVsmResult.Parser.ParseFrom(payload); } catch (InvalidProtocolBufferException) { return null; }
        if (m.Result is not { } r) return null;
        var self = new Fighter(0, "", r.MstMobileSuitId, r.BurstType, r.DownedNum, r.GivenDamage, r.TakenDamage);
        var mate = r.Partner is { } p ? Man(p) : null;
        return new HistoryRow(id, "vsm", "offline", at, r.WinFlag, r.StageId, r.ResultScore, r.BurstType, r.VsElapsedTime, r.MstMobileSuitId, r.GivenDamage, r.TakenDamage, self, mate, r.Foes.Select(Man).ToList(), mm, r.NoDamageFlag, r.BurstGivenDamage);
    }

    private static HistoryRow? FromTo(long id, DateTimeOffset at, string mm, byte[] payload)
    {
        Request.Types.SaveVsmToResult m;
        try { m = Request.Types.SaveVsmToResult.Parser.ParseFrom(payload); } catch (InvalidProtocolBufferException) { return null; }
        if (m.Result is not { } r) return null;
        var self = new Fighter(0, "", r.MstMobileSuitId, r.BurstType, r.DownedNum, r.GivenDamage, r.TakenDamage);
        Fighter ToF(Request.Types.SaveVsmToResult.Types.PlayResultGroup.Types.AdversaryToManGroup x) =>
            new(x.PilotId, "", x.MstMobileSuitId, x.BurstType, x.DownNum, 0, 0);
        var mate = ToF(r.Partner);
        return new HistoryRow(id, "vsm-to", "tournament", at, r.WinFlag, r.StageId, r.ResultScore, r.BurstType, r.VsElapsedTime, r.MstMobileSuitId, r.GivenDamage, r.TakenDamage, self, mate, r.Foes.Select(ToF).ToList(), mm, r.NoDamageFlag, r.BurstGivenDamage);
    }

    private static HistoryRow? FromVsc(long id, DateTimeOffset at, string mm, byte[] payload)
    {
        Request.Types.SaveVscResult m;
        try { m = Request.Types.SaveVscResult.Parser.ParseFrom(payload); } catch (InvalidProtocolBufferException) { return null; }
        if (m.Result is not { } r) return null;
        var self = new Fighter(0, "", r.MstMobileSuitId, r.BurstType, 0, 0, 0);
        Fighter? mate = r.Partner is { } p ? new Fighter(p.PilotId, "", p.MstMobileSuitId, 0, 0, 0, 0, p.CpuFlag) : null;
        return new HistoryRow(id, "vsc", "cpu", at, r.WinFlag, r.StageNum, r.SceneScore, r.BurstType, r.VsElapsedTime, r.MstMobileSuitId, 0, 0, self, mate, Array.Empty<Fighter>(), mm);
    }

    private static HistoryRow? FromPractice(long id, DateTimeOffset at, string mm, byte[] payload)
    {
        Request.Types.SavePracticeResult m;
        try { m = Request.Types.SavePracticeResult.Parser.ParseFrom(payload); } catch (InvalidProtocolBufferException) { return null; }
        if (m.Result is not { } r) return null;
        var given = r.HasTotalGivenDamage ? r.TotalGivenDamage : 0;
        var took = r.HasTotalTakenDamage ? r.TotalTakenDamage : 0;
        var self = new Fighter(0, "", r.MstMobileSuitId, r.BurstType, r.HasTotalDefeatNum ? r.TotalDefeatNum : 0, given, took);
        return new HistoryRow(id, "practice", "practice", at, r.WinFlag, r.SceneSeq, r.HasCourseScore ? r.CourseScore : r.SceneScore, r.BurstType, r.VsElapsedTime, r.MstMobileSuitId, given, took, self, null, Array.Empty<Fighter>(), mm);
    }

    private static HistoryRow? FromStage(long id, DateTimeOffset at, string mm, byte[] payload)
    {
        Request.Types.SaveStageResult m;
        try { m = Request.Types.SaveStageResult.Parser.ParseFrom(payload); } catch (InvalidProtocolBufferException) { return null; }
        if (m.Result is not { } r) return null;
        var self = new Fighter(0, "", r.MstMobileSuitId, 0, 0, 0, 0);
        var mate = r.PartnerMobileSuitId != 0 ? new Fighter(r.PartnerPilotId, "", r.PartnerMobileSuitId, 0, 0, 0, 0) : null;
        return new HistoryRow(id, "stage", "stage", at, r.StageClearFlag, r.StageNum, r.Score, 0, r.HasStageClearTime ? r.StageClearTime : 0, r.MstMobileSuitId, 0, 0, self, mate, Array.Empty<Fighter>(), mm);
    }

    private static HistoryRow? FromVst(long id, DateTimeOffset at, string mm, byte[] payload)
    {
        Request.Types.SaveVstResult m;
        try { m = Request.Types.SaveVstResult.Parser.ParseFrom(payload); } catch (InvalidProtocolBufferException) { return null; }
        uint suit = m.HasLastMobileSuitId ? m.LastMobileSuitId : m.Result?.MyMobileSuitId ?? 0;
        uint burst = m.HasLastBurstType ? m.LastBurstType : m.Result?.MyBurstType ?? 0;
        var self = new Fighter(0, "", suit, burst, 0, 0, 0);
        return new HistoryRow(id, "vst", "training", at, null, 0, m.Result?.MaxDamage ?? 0, burst, 0, suit, 0, 0, self, null, Array.Empty<Fighter>(), mm);
    }

    private static HistoryRow? FromLegacy(long id, string kind, DateTimeOffset at, bool? win, string mm, byte[] payload)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(payload)) as JsonObject; } catch (JsonException) { return null; }
        if (o is null) return null;
        string mode = ModeOf(S(o, "BattleMode", "Mode"));
        uint stage = U(o, "StageId", "StageID");
        uint score = U(o, "Score", "ResultScore");
        uint burst = U(o, "BurstType");
        uint elapsed = U(o, "ElapsedSeconds", "VsElapsedTime");
        var self = FirstFighter(o["self"] as JsonArray) ?? new Fighter(0, S(o, "PlayerName"), U(o, "MstMobileSuitId", "MobileSuitId"), burst, 0, U(o, "GivenDamage"), U(o, "TakenDamage"));
        var mate = FirstFighter(o["allies"] as JsonArray);
        var foes = Fighters(o["targets"] as JsonArray);
        return new HistoryRow(id, kind, mode, at, win, stage, score, burst != 0 ? burst : self.BurstType, elapsed, self.SuitId, self.GivenDamage, self.TakenDamage, self, mate, foes, mm);
    }

    private static Fighter Man(AdversaryManGroup x) => new(x.PilotId, "", x.MstMobileSuitId, x.BurstType, x.DownNum, 0, 0, x.CpuFlag != 0);

    private static Fighter? FirstFighter(JsonArray? a) => Fighters(a).FirstOrDefault();
    private static List<Fighter> Fighters(JsonArray? a)
    {
        var list = new List<Fighter>();
        if (a is null) return list;
        foreach (var n in a.OfType<JsonObject>())
            list.Add(new Fighter(U(n, "PilotId"), S(n, "PlayerName", "Name"), U(n, "MstMobileSuitId", "MobileSuitId", "SuitId"), U(n, "BurstType"), U(n, "DownedNum", "DownNum"), U(n, "GivenDamage"), U(n, "TakenDamage")));
        return list;
    }

    private static string ModeOf(string label)
    {
        var l = label.ToLowerInvariant();
        if (l.StartsWith("class") && l.Contains("team")) return "class-team";
        if (l.StartsWith("class")) return "class-solo";
        if (l.StartsWith("fes")) return "fes";
        if (l.StartsWith("shuffle")) return "shuffle";
        if (l.StartsWith("free")) return "free";
        if (l.StartsWith("private")) return "private";
        return string.IsNullOrEmpty(label) ? "online" : label;
    }

    private static IEnumerable<JsonObject> Rows(JsonObject? tables, string t) =>
        (tables?[t] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>();

    private static long ImportedLong(JsonObject? tables, string table, params string[] keys)
    {
        foreach (var row in Rows(tables, table).Take(1))
            foreach (var k in keys)
                if (L(row, k) is not 0 and var n) return n;
        return 0;
    }

    private static long L(JsonObject o, params string[] keys)
    {
        foreach (var k in keys)
            if (o[k] is JsonValue v && (v.TryGetValue<long>(out var l) || (v.TryGetValue<double>(out var d) && (l = (long)d) == l) || (v.TryGetValue<string>(out var s) && long.TryParse(s, out l))))
                return l;
        return 0;
    }
    private static uint U(JsonObject o, params string[] keys) => (uint)Math.Clamp(L(o, keys), 0, uint.MaxValue);
    private static string S(JsonObject o, params string[] keys)
    {
        foreach (var k in keys)
            if (o[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0) return s;
        return "";
    }
}
