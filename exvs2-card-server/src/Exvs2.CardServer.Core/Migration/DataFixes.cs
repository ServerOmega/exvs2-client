using System.Globalization;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Core.Migration;

/// <summary>
/// [2026-12-08] One-time fixes to cards that earlier builds saved. Each runs once when the server starts (a marker in the
/// meta table, written in the same transaction as the fix), backs the database up first when it has something to change,
/// and logs one plain line. None of them touches card ids, pilot ids, card keys, leaderboard keys or the result ledger.
/// </summary>
public static class DataFixes
{
    public const string RecountMarker = "fix.win-loss-recount.v1";
    public const string NavigatorMarker = "fix.battle-navigator.v1";
    public const string BackupPrefix = "before-fix-";

    /// <summary>Runs every fix that has not run yet. Never throws: a failed fix logs and tries again at the next start.</summary>
    public static void RunAll(CardStore store, string backupDir, Action<string> log)
    {
        foreach (var (name, run) in new (string, Func<string>)[]
        {
            ("win/loss recount", () => RecountWinLoss(store, backupDir).Line),
            ("battle navigator", () => BattleNavigator(store, backupDir).Line),
        })
        {
            try { if (run() is { Length: > 0 } line) log(line); }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or ConcurrencyException or InvalidOperationException)
            { log($"Card data fix ({name}) could not run and will be tried again at the next start: {ex.GetType().Name}."); }
        }
    }

    public sealed record FixReport(bool Ran, int Cards, int Results, string Line);

    // ------------------------------------------------------------------ win/loss recount

    private sealed class Delta
    {
        public int TotalWin, TotalLose, ShuffleWin, ShuffleLose, FreeWin, FreeLose, TeamWin, TeamLose;
        public bool Any => (TotalWin | TotalLose | ShuffleWin | ShuffleLose | FreeWin | FreeLose | TeamWin | TeamLose) != 0;
    }

    /// <summary>
    /// Results that earlier builds applied with the older win/loss mapping are brought to the current mapping, once:
    /// local versus results (never counted) now count in the totals and in Shuffle or Team; an online Mix result sent by a
    /// solo player (counted in Shuffle) moves to Free; an online result of any other mode that was counted in Shuffle
    /// leaves it (it counts in the totals only). Class and Fes counts, and everything else about a card, are unchanged.
    /// The per-result difference is added to the card's counters (never below zero), so nothing is recounted from scratch.
    /// </summary>
    public static FixReport RecountWinLoss(CardStore store, string backupDir)
    {
        if (store.Database.GetMeta(RecountMarker) is not null) return new(false, 0, 0, "");
        var deltas = new Dictionary<long, Delta>();
        int results = 0;
        using (var c = store.Database.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT card_id, kind, payload FROM results WHERE applied = 1 AND kind IN ('vsm-on','vsm') ORDER BY result_id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long id = r.GetInt64(0);
                var kind = r.GetString(1);
                var payload = (byte[])r[2];
                Delta d;
                try
                {
                    d = kind == "vsm" ? OfflineDelta(Request.Types.SaveVsmResult.Parser.ParseFrom(payload))
                                      : OnlineDelta(Request.Types.SaveVsmOnResult.Parser.ParseFrom(payload));
                }
                catch (Google.Protobuf.InvalidProtocolBufferException) { continue; }
                if (!d.Any) continue;
                results++;
                if (!deltas.TryGetValue(id, out var sum)) deltas[id] = sum = new Delta();
                sum.TotalWin += d.TotalWin; sum.TotalLose += d.TotalLose; sum.ShuffleWin += d.ShuffleWin; sum.ShuffleLose += d.ShuffleLose;
                sum.FreeWin += d.FreeWin; sum.FreeLose += d.FreeLose; sum.TeamWin += d.TeamWin; sum.TeamLose += d.TeamLose;
            }
        }
        string? backup = null;
        var changes = new Dictionary<long, Func<CardRecord, bool>>();
        foreach (var (id, d) in deltas.Where(x => x.Value.Any))
            changes[id] = card => Apply(card.Profile, d);
        if (changes.Count > 0) backup = Backup(store, backupDir);
        int n = store.ApplyOnce(RecountMarker, changes, cards => $"{cards} cards, {results} results, backup {backup ?? "none"}");
        if (n < 0) return new(false, 0, 0, "");
        return new(true, n, results, n == 0
            ? "Win/loss recount: nothing to recount."
            : $"Win/loss recount: {results} earlier match(es) counted correctly on {n} card(s). A backup was saved first ({backup}).");
    }

    private static Delta OfflineDelta(Request.Types.SaveVsmResult save)
    {
        var d = new Delta();
        if (save.Result is not { } r) return d;
        // the older build counted nothing for a local result; now: totals plus Shuffle (shuffle_flag) or Team
        if (r.WinFlag) { d.TotalWin++; if (save.ShuffleFlag) d.ShuffleWin++; else d.TeamWin++; }
        else { d.TotalLose++; if (save.ShuffleFlag) d.ShuffleLose++; else d.TeamLose++; }
        return d;
    }

    private static Delta OnlineDelta(Request.Types.SaveVsmOnResult save)
    {
        var d = new Delta();
        if (save.Result is not { } r || !save.ShuffleFlag) return d;       // only a result sent with shuffle_flag was filed differently
        switch (r.OnlineMatchingMode)
        {
            case OnlineMatchingMode.OmmClass:
            case OnlineMatchingMode.OmmFes:
                return d;                                                   // counted the same before and now
            case OnlineMatchingMode.OmmFree:                                // was Shuffle, is Free
                if (r.WinFlag) { d.ShuffleWin--; d.FreeWin++; } else { d.ShuffleLose--; d.FreeLose++; }
                return d;
            default:                                                        // was Shuffle, is totals only
                if (r.WinFlag) d.ShuffleWin--; else d.ShuffleLose--;
                return d;
        }
    }

    private static bool Apply(Response.Types.PreLoadCard.Types.LoadPlayer p, Delta d)
    {
        p.TotalWin = Add(p.TotalWin, d.TotalWin); p.TotalLose = Add(p.TotalLose, d.TotalLose);
        p.ShuffleWin = Add(p.ShuffleWin, d.ShuffleWin); p.ShuffleLose = Add(p.ShuffleLose, d.ShuffleLose);
        p.FreeWin = Add(p.FreeWin, d.FreeWin); p.FreeLose = Add(p.FreeLose, d.FreeLose);
        p.TeamWin = Add(p.TeamWin, d.TeamWin); p.TeamLose = Add(p.TeamLose, d.TeamLose);
        return true;
    }

    private static uint Add(uint value, int delta) =>
        delta >= 0 ? (uint)Math.Min((ulong)uint.MaxValue, (ulong)value + (uint)delta) : (uint)Math.Max(0L, (long)value + delta);

    // ------------------------------------------------------------------ battle navigator

    /// <summary>
    /// A card that has a menu (UI) navigator but no battle navigator gets the battle flag on that same navigator, once, so the
    /// navigator talks in battle without a visit to the card editor. A card with a battle navigator, or with no navigator
    /// picked, is left as it is. After this, the editor's In Battle Navigator picker (including "none") decides.
    /// </summary>
    public static FixReport BattleNavigator(CardStore store, string backupDir)
    {
        if (store.Database.GetMeta(NavigatorMarker) is not null) return new(false, 0, 0, "");
        var ids = new List<long>();
        using (var c = store.Database.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT card_id, user_data FROM cards";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                try { if (Needs(Response.Types.PreLoadCard.Types.MobileUserGroup.Parser.ParseFrom((byte[])r[1]))) ids.Add(r.GetInt64(0)); }
                catch (Google.Protobuf.InvalidProtocolBufferException) { }
            }
        }
        string? backup = ids.Count > 0 ? Backup(store, backupDir) : null;
        var changes = ids.ToDictionary(id => id, id => (Func<CardRecord, bool>)(card =>
        {
            if (!Needs(card.User)) return false;
            card.User.GuestNavs.Last(n => n.GuestNavSettingFlag).BattleNavSettingFlag = true;
            return true;
        }));
        int n = store.ApplyOnce(NavigatorMarker, changes, cards => $"{cards} cards, backup {backup ?? "none"}");
        if (n < 0) return new(false, 0, 0, "");
        return new(true, n, 0, n == 0 ? "Battle navigator: nothing to change." : $"Battle navigator: turned on for {n} card(s) that had a menu navigator only. A backup was saved first ({backup}).");
    }

    private static bool Needs(Response.Types.PreLoadCard.Types.MobileUserGroup u) =>
        u.GuestNavs.Any(n => n.GuestNavSettingFlag) && !u.GuestNavs.Any(n => n.BattleNavSettingFlag);

    private static string Backup(CardStore store, string dir)
    {
        Directory.CreateDirectory(dir);
        var name = $"{BackupPrefix}{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("n")[..6]}.db";
        var path = Path.Combine(dir, name);
        store.Database.BackupTo(path);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return name;
    }
}
