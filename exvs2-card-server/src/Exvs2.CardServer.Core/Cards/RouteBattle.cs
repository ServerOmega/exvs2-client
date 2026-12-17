using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.Data.Sqlite;
using LcUser = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// VS. Route Battle CPU partner and sortie options, as the cabinet reads them from LoadCard
/// (game_server_nue.proto, X-Nue-Protobuf-Revision 141).
/// <list type="bullet">
/// <item><description>CPU partner unit: <c>LoadCard.mobile_user_group.mst_mobile_suit_id</c> (field 8). This is the
/// suit the cabinet already receives as the CPU partner (not the player's favorite suit).</description></item>
/// <item><description>Partner EX burst: <c>burst_type</c> on the same message (field 18). 0 Extend, 1 Fighting, 2 Shooting.</description></item>
/// <item><description>Equipped sortie options: <c>battle_option_1</c>, <c>battle_option_2</c>, <c>battle_option_3</c>
/// (fields 44–46, optional int32). Three slots, matching the three options a run can carry. Absent means that slot is empty.</description></item>
/// </list>
/// The same proto has no field for the sortie-option point balance or for the "use sortie options" switch.
/// Those two live in <c>card_route_battle</c>. When the switch is off, or the equipped cost is above the balance,
/// the LoadCard reply leaves the three slots empty so the cabinet does not apply them. The saved card still keeps
/// the chosen slots. A card with no row is served exactly as it was stored.
/// Option ids are the order of the sortie-option table published for VS. Mobile (19 Dec 2025): the schema names the
/// slots, not the ids. Point awards are that same table (final clear is 10 × difficulty; a lost game over is 10 / 20 / 30
/// by difficulty band). Both need a cabinet check.
/// </summary>
public static class RouteBattle
{
    public const int MaxOptions = 3;
    public const int MaxPoints = 999_999;

    /// <summary>One sortie option. <see cref="WithGoodLuck"/> is the extra the official table prints in brackets; empty when Good Luck does not change it.</summary>
    public sealed record Option(int Id, string Name, int Cost, string Effect, string WithGoodLuck);

    /// <summary>Published order. Ids are this order; the game schema does not number them.</summary>
    public static readonly IReadOnlyList<Option> Options = new Option[]
    {
        new(1, "AI Level Up", 20, "Raises the ally AI level by 1", "2"),
        new(2, "Reserve Gauge", 40, "When the power gauge hits 0, recover 1000–3000 once", "2000–4000"),
        new(3, "Class Down", 20, "1/3 chance an elite battle's enemy class drops", "1/2"),
        new(4, "Nega Cancel", 20, "1/3 chance to avoid a negative event", "1/2"),
        new(5, "Bonus Up", 20, "1/3 chance the bonus you earn is better", "1/2"),
        new(6, "Good Luck", 30, "Improves the other sortie options", ""),
        new(7, "Stage Shuffle", 10, "Shuffles the order of the stages", ""),
    };

    public sealed record Meta(int Points, bool Enabled, long UpdatedAt);

    public static Option? Find(int id) => Options.FirstOrDefault(o => o.Id == id);

    /// <summary>Sum of the known options. Unknown ids make the loadout unusable (returns a cost no balance can cover).</summary>
    public static int Cost(IReadOnlyList<int> ids)
    {
        var sum = 0;
        foreach (var id in ids)
        {
            var o = Find(id);
            if (o is null) return MaxPoints + 1;
            sum += o.Cost;
        }
        return sum;
    }

    public static int ClearAward(uint difficulty) => difficulty is >= 1 and <= 20 ? 10 * (int)difficulty : 0;

    public static int LossAward(uint difficulty) => difficulty switch
    {
        >= 1 and <= 3 => 10,
        >= 4 and <= 6 => 20,
        >= 7 and <= 20 => 30,
        _ => 0,
    };

    public static IReadOnlyList<int> Equipped(LcUser? mu)
    {
        if (mu is null) return Array.Empty<int>();
        var list = new List<int>(MaxOptions);
        if (mu.HasBattleOption1 && mu.BattleOption1 != 0) list.Add(mu.BattleOption1);
        if (mu.HasBattleOption2 && mu.BattleOption2 != 0) list.Add(mu.BattleOption2);
        if (mu.HasBattleOption3 && mu.BattleOption3 != 0) list.Add(mu.BattleOption3);
        return list;
    }

    public static void WriteSlots(LcUser mu, IReadOnlyList<int> ids)
    {
        mu.ClearBattleOption1();
        mu.ClearBattleOption2();
        mu.ClearBattleOption3();
        if (ids.Count > 0) mu.BattleOption1 = ids[0];
        if (ids.Count > 1) mu.BattleOption2 = ids[1];
        if (ids.Count > 2) mu.BattleOption3 = ids[2];
    }

    /// <summary>What the editor shows. A card with no row reads as 0 points and sortie options off; the LoadCard suit and burst are unchanged.</summary>
    public static object View(Database db, CardRecord card)
    {
        var mu = card.LoadCard.MobileUserGroup;
        var meta = Load(db, card.CardId);
        var ids = Equipped(mu);
        return new
        {
            cpuSuitId = mu?.MstMobileSuitId ?? 0,
            burstType = mu?.BurstType ?? 0,
            points = meta?.Points ?? 0,
            optionsEnabled = meta?.Enabled ?? false,
            options = ids,
            total = ids.All(id => Find(id) is not null) ? Cost(ids) : 0,
            maxOptions = MaxOptions,
            catalog = Options.Select(o => new { id = o.Id, name = o.Name, cost = o.Cost, effect = o.Effect, withGoodLuck = o.WithGoodLuck }).ToList(),
        };
    }

    /// <summary>
    /// Checks a save. <paramref name="current"/> is what the card has equipped when the body leaves the list out.
    /// The cost is checked only while sortie options will be on: an off switch keeps a loadout the balance cannot cover.
    /// </summary>
    public static void Validate(int? points, bool? enabled, IReadOnlyList<int>? options, Meta? previous, IReadOnlyList<int> current)
    {
        var pts = points ?? previous?.Points ?? 0;
        if (pts is < 0 or > MaxPoints) throw new ArgumentOutOfRangeException(nameof(points), $"Points must be 0 to {MaxPoints}.");
        var ids = options ?? current;
        if (ids.Count > MaxOptions) throw new ArgumentException($"Equip up to {MaxOptions} sortie options.");
        if (ids.Distinct().Count() != ids.Count) throw new ArgumentException("Each sortie option can only be equipped once.");
        if (ids.Any(id => Find(id) is null)) throw new ArgumentException("Unknown sortie option.");
        var on = enabled ?? previous?.Enabled ?? false;
        var cost = Cost(ids);
        if (on && cost > pts) throw new ArgumentException($"That loadout uses {cost} points and this card has {pts}.");
    }

    public static Meta? Load(Database db, long cardId)
    {
        using var c = db.Open();
        return Read(c, null, cardId);
    }

    public static void SaveMeta(Database db, long cardId, int points, bool enabled, long? updatedAt = null)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        Write(c, tx, cardId, points, enabled, updatedAt ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        tx.Commit();
    }

    public static void SaveMeta(SqliteConnection c, SqliteTransaction tx, long cardId, int points, bool enabled, long updatedAt) =>
        Write(c, tx, cardId, points, enabled, updatedAt);

    /// <summary>
    /// Leaves the three option slots off the reply when this card has turned sortie options off, or the saved loadout
    /// costs more than the balance. Suit and burst are always the stored values. No row: the reply is not touched.
    /// </summary>
    public static void MaskReply(Database db, long cardId, Response.Types.LoadCard reply)
    {
        var meta = Load(db, cardId);
        if (meta is null || reply.MobileUserGroup is not { } mu) return;
        var ids = Equipped(mu);
        if (!meta.Enabled || Cost(ids) > meta.Points) WriteSlots(mu, Array.Empty<int>());
    }

    /// <summary>
    /// After a route ends: add the published award and, once, subtract the loadout cost when sortie options were on,
    /// the ally was a CPU (a human partner does not use them) and the balance covered the cost. A route that is still
    /// continuing is left alone. A cleared stage that is not the final stage and has no continue data has no published award.
    /// </summary>
    public static void Settle(CardStore cards, long cardId, Request.Types.SaveStageResult save)
    {
        var r = save.Result;
        if (r is null) return;
        var final = r.HasFinalStageClearFlag && r.FinalStageClearFlag;
        if (!final && r.SaveDataInfo is not null) return;
        if (!final && r.StageClearFlag) return;
        var earned = final ? ClearAward(r.Difficulty) : LossAward(r.Difficulty);
        var card = cards.FindById(cardId);
        if (card is null) return;
        var meta = Load(cards.Database, cardId);
        var ids = Equipped(card.LoadCard.MobileUserGroup);
        var cost = Cost(ids);
        var points = meta?.Points ?? 0;
        var charge = meta is { Enabled: true } && r.CpuFlag && cost > 0 && cost <= points ? cost : 0;
        if (earned == 0 && charge == 0) return;
        var next = Math.Clamp(points - charge + earned, 0, MaxPoints);
        if (meta is not null && next == points) return;
        SaveMeta(cards.Database, cardId, next, meta?.Enabled ?? false);
    }

    private static Meta? Read(SqliteConnection c, SqliteTransaction? tx, long cardId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT points, options_enabled, updated_at FROM card_route_battle WHERE card_id = $c";
        cmd.Parameters.AddWithValue("$c", cardId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new Meta(r.GetInt32(0), r.GetInt32(1) != 0, r.GetInt64(2));
    }

    private static void Write(SqliteConnection c, SqliteTransaction? tx, long cardId, int points, bool enabled, long updatedAt)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO card_route_battle(card_id, points, options_enabled, updated_at) VALUES($c, $p, $e, $u)
            ON CONFLICT(card_id) DO UPDATE SET points = excluded.points, options_enabled = excluded.options_enabled, updated_at = excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$p", points);
        cmd.Parameters.AddWithValue("$e", enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$u", updatedAt);
        cmd.ExecuteNonQuery();
    }
}
