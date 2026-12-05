using LcUser = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// [2026-11-19] The card's block (NG) list as the game reads it: LoadCard MobileUserGroup.partner_recruit_am_id_nglist,
/// wire pilot ids, newest first, at most <see cref="Max"/>. The cab copies it into its matching entry, so blocked
/// players are never matched with this card.
/// </summary>
public static class CardNgList
{
    public const int Max = 100;

    public static IReadOnlyList<uint> Get(CardRecord c) => c.LoadCard.MobileUserGroup?.PartnerRecruitAmIdNglist.ToList() ?? new List<uint>();

    /// <summary>Puts <paramref name="pilot"/> first. False when nothing changed (Update callbacks).</summary>
    public static bool Add(CardRecord c, uint pilot)
    {
        if (pilot == 0 || pilot == c.PilotId) return false;
        c.LoadCard.MobileUserGroup ??= new LcUser();
        var l = c.LoadCard.MobileUserGroup.PartnerRecruitAmIdNglist;
        if (l.Count > 0 && l[0] == pilot) return false;
        l.Remove(pilot);
        l.Insert(0, pilot);
        while (l.Count > Max) l.RemoveAt(l.Count - 1);
        return true;
    }

    public static bool Remove(CardRecord c, uint pilot)
    {
        var l = c.LoadCard.MobileUserGroup?.PartnerRecruitAmIdNglist;
        return l is not null && l.Remove(pilot);
    }

    /// <summary>Replaces the list with the registry's (newest first). False when it's the same.</summary>
    public static bool Set(CardRecord c, IEnumerable<uint> ids)
    {
        var want = ids.Where(x => x != 0 && x != c.PilotId).Distinct().Take(Max).ToList();
        c.LoadCard.MobileUserGroup ??= new LcUser();
        var l = c.LoadCard.MobileUserGroup.PartnerRecruitAmIdNglist;
        if (l.SequenceEqual(want)) return false;
        l.Clear(); l.AddRange(want);
        return true;
    }
}
