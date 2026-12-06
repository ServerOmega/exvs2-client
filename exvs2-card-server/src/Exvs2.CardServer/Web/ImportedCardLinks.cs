using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// After an import (or a "link again" repair) moved an old card onto a new identity, give that card to the cab that still
/// holds the old card file. A cab qualifies only when ALL of these hold: its card.ini access code is the old code of an imported
/// card; its game is not running; and its current Client card (if any) has never been played. The swap is the same one
/// Cabs › Swap makes (reversible with Undo); card.ini is never written; a running game process is never touched.
/// </summary>
public static class ImportedCardLinks
{
    /// <summary>Cab names that got the imported card, how many matching cabs were open (left alone), and how many were kept
    /// on a card that has already been played.</summary>
    public sealed record Outcome(List<string> Swapped, int Open, int Kept);

    /// <param name="links">(old access code, uid of the card it now belongs to). In memory only: never stored or logged.</param>
    public static Outcome AutoSwap(ClientRuntime rt, ServerContext ctx, IReadOnlyCollection<(string OldAccess, string Uid)> links)
    {
        var swapped = new List<string>();
        int open = 0, kept = 0;
        if (links.Count == 0) return new(swapped, open, kept);
        var running = rt.CabRunning;
        var swapper = new CardSwapper(rt.Config.DataDir, () => rt.Games.List(), running, c => ClientMultiCab.OnServer(ctx, c), store: rt.Games.CabCards, endSessions: c => ClientMultiCab.EndSessionsOf(ctx, c));
        List<SavedCard> saved;
        try { saved = swapper.Load(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return new(swapped, open, kept); }

        foreach (var f in rt.Games.List())
        {
            try
            {
                var folderCard = CardIdentity.ReadFolder(f.Path);
                if (folderCard is null) continue;
                var link = links.FirstOrDefault(l => CardIdentity.Norm(l.OldAccess) == CardIdentity.Norm(folderCard.AccessCode));
                if (link.Uid is null) continue;
                if (running.RunningIn(f.Path) is not null) { open++; continue; }   // never while that game runs
                if (rt.Games.CabCards.Get(f.Id) is { UseClientCard: true } && rt.Games.CabCards.Identity(f.Id) is { Valid: true } mine)
                {
                    var myUid = CardKeys.Derive(CardIdentity.Norm(mine.AccessCode), CardIdentity.Norm(mine.ChipId)).Uid;
                    if (myUid == link.Uid) continue;   // already has it
                    if (ctx.Cards.FindByUid(myUid) is { LastPlayedAt: not null }) { kept++; continue; }   // never replace a card that has played
                }
                var target = saved.FirstOrDefault(s => s.Card.Valid && CardKeys.Derive(CardIdentity.Norm(s.AccessCode), CardIdentity.Norm(s.ChipId)).Uid == link.Uid);
                if (target is null) continue;
                CabSessions.EndForFolder(rt, f.Path, ctx);
                var r = swapper.Swap(f.Id, target.Id);
                rt.Log.Info("cards", r.Message);
                swapped.Add(f.Name);
            }
            catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException or ArgumentException) { /* leave this cab as it is */ }
        }
        return new(swapped, open, kept);
    }
}
