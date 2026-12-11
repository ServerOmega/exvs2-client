using System.Text.Json;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Protocol.Game;
using LcTracker = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup.Types.PlayerSticker.Types.Tracker;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// [2026-12-07 sticker trackers] The live numbers a sticker's stat trackers show (battles, wins, damage, win rate, level,
/// class rate, per-suit numbers), filled into the LoadCard reply copy each time a cab loads the card, as the previous card
/// server did. The saved card is never changed. Ids are the tracker text ids the card editor stores; the frame rarity uses the
/// thresholds of the tracker list in the operator's image folder when one is there. Trackers this server has no number for
/// keep what the card holds.
/// </summary>
public static class StickerStatValues
{
    /// <summary>Tracker slot types that carry no number: an empty slot and the title slot.</summary>
    public const uint EmptyType = 8, TitleType = 9;

    /// <summary>Tracker ids shown as a percentage (float); every other id is a whole number.</summary>
    public static bool IsRate(uint id) => id is 8 or 19;

    /// <summary>Ids this server can fill: player totals 1-11 and the sticker suit's numbers 12-19.</summary>
    public static bool Supported(uint id) => id is >= 1 and <= 19;

    public sealed record SuitNumbers(long Battles, long Wins, long Damage, long Defeated, long TenWins, long NoDamage, long ExBurstDamage);

    public sealed record Numbers(long Battles, long Wins, long Damage, long Defeated, long TenWins, long NoDamage, long ExBurstDamage,
        uint Level, float RateSolo, float RateTeam, IReadOnlyDictionary<uint, SuitNumbers> Suits, IReadOnlyDictionary<uint, uint> SuitUses);

    public sealed record Definition(uint Id, uint Type, IReadOnlyList<double>? Threshold);

    /// <summary>Tracker list and mastery ranks from the image folder (null when the folder has none).</summary>
    public sealed record Catalog(IReadOnlyDictionary<uint, Definition> Trackers, IReadOnlyList<(uint Id, long MinimumPoint)> MasteryRanks);

    /// <summary>True when the reply has at least one stat tracker (worth reading the card's numbers for).</summary>
    public static bool NeedsNumbers(Response.Types.LoadCard lc) =>
        lc.MobileUserGroup?.PlayerSticker.Any(p => p.Tracker.Any(t => t.Type != EmptyType && t.Type != TitleType && Supported(t.TextId))) == true;

    /// <summary>The card's versus numbers: lifetime totals from its profile and versus results (imported lifetime tables included).</summary>
    public static Numbers For(CardRecord card, CombatStats stats)
    {
        var rep = stats.ForCard(card.CardId, allHistory: true, pvpOnly: true);
        var p = card.Profile;
        var suits = new Dictionary<uint, SuitNumbers>();
        foreach (var line in rep.Suits)
            suits[line.SuitId] = new SuitNumbers(line.Battles, line.Wins, line.Damage, 0, 0, 0, 0);
        foreach (var g in rep.History.Where(h => CombatStats.IsVersusKind(h.Kind) && h.SuitId != 0).GroupBy(h => h.SuitId))
        {
            var x = suits.GetValueOrDefault(g.Key) ?? new SuitNumbers(0, 0, 0, 0, 0, 0, 0);
            suits[g.Key] = x with
            {
                Defeated = g.Sum(h => (long)(h.Self?.Downed ?? 0)),
                TenWins = g.Count(h => h.ClassTenWin),
                NoDamage = g.Count(h => h.NoDamage),
                ExBurstDamage = g.Sum(h => (long)h.ExBurstDamage),
            };
        }
        var uses = new Dictionary<uint, uint>();
        foreach (var m in card.LoadCard.PilotDataGroup?.MsSkills ?? Enumerable.Empty<Response.Types.LoadCard.Types.PilotDataGroup.Types.MSSkillGroup>())
            uses[m.MstMobileSuitId] = m.MsUsedNum;
        long battles = (long)p.TotalWin + p.TotalLose;
        return new Numbers(battles, p.TotalWin, rep.Totals.GivenDamage, rep.Totals.EnemyDefeated, rep.Totals.ClassTenWinStreaks,
            rep.Totals.NoDamageBattles, rep.Totals.ExBurstDamage, p.PlayerLevelId, p.RateSolo, p.RateTeam, suits, uses);
    }

    /// <summary>Fills every supported stat tracker of every sticker in the reply. Returns how many were filled.</summary>
    public static int Fill(Response.Types.LoadCard lc, Numbers n, Catalog? catalog)
    {
        if (lc.MobileUserGroup is not { } mu) return 0;
        int filled = 0;
        foreach (var st in mu.PlayerSticker)
            foreach (var t in st.Tracker)
                if (FillOne(t, st.MstMobileSuitId, n, catalog)) filled++;
        return filled;
    }

    internal static bool FillOne(LcTracker t, uint suitId, Numbers n, Catalog? catalog)
    {
        if (t.Type is EmptyType or TitleType || !Supported(t.TextId)) return false;
        var s = n.Suits.GetValueOrDefault(suitId) ?? new SuitNumbers(0, 0, 0, 0, 0, 0, 0);
        double v = t.TextId switch
        {
            1 => n.Battles,
            2 => n.Wins,
            3 => n.Damage,
            4 => n.Defeated,
            5 => n.TenWins,
            6 => n.NoDamage,
            7 => n.ExBurstDamage,
            8 => Rate(n.Wins, n.Battles),
            9 => n.Level,
            10 => n.RateSolo,
            11 => n.RateTeam,
            12 => s.Battles,
            13 => s.Wins,
            14 => s.Damage,
            15 => s.Defeated,
            16 => s.TenWins,
            17 => s.NoDamage,
            18 => s.ExBurstDamage,
            19 => Rate(s.Wins, s.Battles),
            _ => 0,
        };
        if (!double.IsFinite(v) || v < 0) v = 0;
        if (IsRate(t.TextId)) { t.ClearIntgerTrackerValue(); t.FloatTrackerValue = (float)Math.Min(v, float.MaxValue); }
        else { t.ClearFloatTrackerValue(); t.IntgerTrackerValue = (uint)Math.Min(Math.Floor(v), uint.MaxValue); }
        if (catalog?.Trackers.GetValueOrDefault(t.TextId) is { Threshold: { Count: > 0 } th, Type: var type } && type is 0 or 1 or 2 or 3 or 7)
        {
            // the frame follows the player level, or for a suit number the suit's mastery rank (its use count)
            double level = type is 2 or 3 ? MasteryRank(catalog, n.SuitUses.GetValueOrDefault(suitId)) : n.Level;
            t.Rarity = RarityOf(level, th);
        }
        return true;
    }

    internal static uint MasteryRank(Catalog c, uint uses) =>
        c.MasteryRanks.Where(r => r.MinimumPoint <= uses).OrderByDescending(r => r.MinimumPoint).Select(r => r.Id).FirstOrDefault();

    /// <summary>The highest step whose threshold the value reaches (0 = the first frame).</summary>
    internal static uint RarityOf(double value, IReadOnlyList<double> thresholds)
    {
        if (!double.IsFinite(value) || value < 0) return 0;
        for (var i = thresholds.Count - 1; i >= 0; i--)
            if (value >= thresholds[i]) return (uint)i;
        return 0;
    }

    private static double Rate(long wins, long battles) => battles <= 0 ? 0 : 100d * wins / battles;

    /// <summary>
    /// The cut-in pool the cab needs: with the pilot image and cut-in both on and no costume picked, one default costume (0), so
    /// the cut-in shows; with either off, cut-in is off. Applied to the reply copy and when the editor saves.
    /// </summary>
    public static void CutIn(Response.Types.LoadCard.Types.MobileUserGroup.Types.PlayerSticker p)
    {
        bool on = p.PilotImageDispFlag && p.HasCutinImageUseFlag && p.CutinImageUseFlag;
        if (p.HasCutinImageUseFlag && p.CutinImageUseFlag && !p.PilotImageDispFlag) p.CutinImageUseFlag = false;
        if (on && p.CostumeId.Count == 0) p.CostumeId.Add(0);
    }

    // ------------------------------------------------------------------ image folder catalog

    /// <summary>Parses the tracker list (sticker/TrackerTypes.json) and the mastery ranks (mastery/MobileSuitFamiliarity.json).
    /// Bad or missing files give an empty part, never an exception.</summary>
    public static Catalog? ParseCatalog(string? trackersJson, string? masteryJson)
    {
        var defs = new Dictionary<uint, Definition>();
        var ranks = new List<(uint, long)>();
        try
        {
            if (trackersJson is { Length: > 0 } && JsonDocument.Parse(trackersJson).RootElement is { ValueKind: JsonValueKind.Array } arr)
                foreach (var e in arr.EnumerateArray())
                {
                    if (U(e, "Id") is not { } id) continue;
                    List<double>? th = null;
                    if (Prop(e, "Threshold") is { ValueKind: JsonValueKind.Array } ta)
                        th = ta.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetDouble()).ToList();
                    defs[id] = new Definition(id, U(e, "Type") ?? 0, th);
                }
        }
        catch (JsonException) { }
        try
        {
            if (masteryJson is { Length: > 0 } && JsonDocument.Parse(masteryJson).RootElement is { ValueKind: JsonValueKind.Array } arr)
                foreach (var e in arr.EnumerateArray())
                    if (U(e, "Id") is { } id && Prop(e, "MinimumPoint") is { ValueKind: JsonValueKind.Number } mp)
                        ranks.Add((id, mp.GetInt64()));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { }
        return defs.Count == 0 && ranks.Count == 0 ? null : new Catalog(defs, ranks);
    }

    private static JsonElement? Prop(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in e.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    private static uint? U(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetUInt32(out var u) ? u : null;
}
