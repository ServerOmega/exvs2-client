using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-22] Replay ↔ match history. A replay file carries no card, pilot or result id, so a link is a best guess:
/// a saved result of a card on this Client whose battle end (result time + battle length) is within
/// <see cref="Window"/> of the replay's save time, and whose suit is one of the replay's human suits (and the same stage
/// when both have one). Only results saved here can match: a player whose result went to another Client has no row to
/// link to. Closest in time wins; ties are left unlinked rather than guessed.
/// [2026-11-24] The replay's m_SaveTimeUTC is real UTC (the official LM names its files from it: a replay written at
/// 10:51:58 PST is 20261124_185151), so it is compared as an instant. It was taken as the cab's local wall clock, which
/// put every replay 8 h away from its result on a PST PC and nothing ever linked. Measured on the PC: the replay arrives
/// 69-86 s after result time + battle length (results screens), so the battle end is the anchor, not the result time
/// (which is 4.5-5.5 min earlier and fell outside the window even with the right clock).
/// </summary>
public static class ReplayLinks
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(4);

    public sealed record Candidate(long CardId, string CardName, long ResultId, DateTimeOffset PlayedAt, uint SuitId, uint StageId, uint ElapsedSeconds = 0, string Mode = "");
    public sealed record Link(long CardId, string CardName, long ResultId, double SecondsApart, string Mode = "");

    /// <summary>When the battle ended: result time + battle length (just the result time when the length is unknown).</summary>
    public static DateTimeOffset BattleEnd(Candidate c) => c.PlayedAt.AddSeconds(Math.Min(c.ElapsedSeconds, 3600u));

    /// <summary>Links per replay (a replay can link several cards here: both teams' players may be local).</summary>
    public static IReadOnlyList<Link> For(ReplayEntry r, IEnumerable<Candidate> results)
    {
        if (r.SavedAt is not { } saved) return Array.Empty<Link>();
        var suits = r.Players.Where(p => p.Human && p.Suit > 0).Select(p => (uint)p.Suit).ToHashSet();
        var links = new List<Link>();
        foreach (var card in results.GroupBy(x => x.CardId))
        {
            var near = card.Select(x => (x, apart: Math.Abs((saved - BattleEnd(x)).TotalSeconds)))
                .Where(t => t.apart <= Window.TotalSeconds && suits.Contains(t.x.SuitId) && (t.x.StageId == 0 || r.Stage <= 0 || t.x.StageId == (uint)r.Stage))
                .OrderBy(t => t.apart).ToList();
            if (near.Count == 0) continue;
            if (near.Count > 1 && Math.Abs(near[0].apart - near[1].apart) < 1) continue;   // ambiguous
            links.Add(new Link(near[0].x.CardId, near[0].x.CardName, near[0].x.ResultId, Math.Round(near[0].apart), near[0].x.Mode));
        }
        return links;
    }

    /// <summary>Every card's recent results on this Client (newest <paramref name="perCard"/> per card).</summary>
    public static List<Candidate> Load(Hosting.ServerContext ctx, int perCard = 300)
    {
        var combat = new CombatStats(ctx.Db);
        var list = new List<Candidate>();
        foreach (var c in ctx.Cards.List(null, 1, 200).Items)
        {
            try
            {
                foreach (var h in combat.ForCard(c.CardId, perCard).History)
                    list.Add(new Candidate(c.CardId, PlayerListClient.CleanName(c.Name) ?? "Card", h.ResultId, h.PlayedAt, h.SuitId, h.StageId, h.ElapsedSeconds, h.Mode));
            }
            catch (Exception) { }
        }
        return list;
    }
}
