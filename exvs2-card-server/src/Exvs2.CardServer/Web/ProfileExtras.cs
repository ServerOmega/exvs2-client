using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Local.Presence;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-08 profile] What the wide player profile adds for a card on this Client: who the teammates and opponents of its recent
/// matches were (names resolved the way Match history resolves them), which saved server each match went through, its most
/// frequent teammate, and "you versus them" for the signed-in card. Everything comes from results this Client already saved;
/// nothing is guessed. No card ids, pilot ids or addresses leave here: only names, suit numbers and opaque profile keys.
/// </summary>
internal static class ProfileExtras
{
    /// <summary>A server name worth showing: one of the user's own labels, never an address and never the offline placeholder.</summary>
    internal static string? ServerLabel(string? label)
    {
        var t = PlayerListClient.CleanName(label);
        if (t is null || PresenceText.LooksPrivate(t)) return null;
        return t.Equals("local", StringComparison.OrdinalIgnoreCase) || t.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : t;
    }

    private static ClientCardPlay.HistoryNames NamesFor(ClientRuntime rt, ServerContext ctx, long cardId, bool operatorView)
    {
        var cardName = PlayerListClient.CleanName(ctx.Cards.FindById(cardId)?.Name) ?? "Card";
        return new ClientCardPlay.HistoryNames(ctx, cardId, cardName, rt.Parity.Hidden.IsHidden, operatorView, (room, at) => rt.Parity.Room.Snapshots.Find(room, at));
    }

    private static ProfilePlayer PlayerOf(ClientCardPlay.HistoryNames names, CombatStats.Fighter f, CombatStats.HistoryRow r)
    {
        var n = names.Of(f, r, false);
        var name = n.Cpu ? "CPU" : n.Hidden ? "Hidden player" : n.Name ?? "";
        return new ProfilePlayer(name, f.SuitId is > 0 and <= 999_999 ? f.SuitId : 0, n.Cpu) { Key = n.Cpu || n.Hidden ? null : names.KeyOf(f, r) };
    }

    /// <summary>The local card's profile with its recent matches' players and server names, and its frequent teammate.</summary>
    public static PlayerProfile Enrich(ClientRuntime rt, ServerContext ctx, long cardId, PlayerProfile p, CombatStats.Report full)
    {
        var names = NamesFor(rt, ctx, cardId, operatorView: false);
        var recent = new List<ProfileResult>();
        foreach (var h in full.History.Where(h => h.Win is not null).Take(PlayerProfiles.MaxRecent))
        {
            var online = h.Kind is "vsm-on" or "vsm-to";
            recent.Add(new ProfileResult(h.Mode, h.Win == true, h.SuitId is > 0 and <= 999_999 ? h.SuitId : 0, h.PlayedAt)
            {
                Mate = h.Teammate is { } m ? PlayerOf(names, m, h) : null,
                Foes = h.Opponents.Take(3).Select(o => PlayerOf(names, o, h)).ToList(),
                Server = online ? ServerLabel(h.Matchmaker) : null,
            });
        }
        var mates = full.History.Where(h => h.Win is not null && h.Teammate is { Cpu: false })
            .Select(h => (Pl: PlayerOf(names, h.Teammate!, h), Win: h.Win == true))
            .Where(x => x.Pl.Name.Length > 0 && x.Pl.Name != "Hidden player" && !x.Pl.Cpu)
            .Select(x => (x.Pl.Key, (string?)x.Pl.Name, x.Win));
        return p with { Recent = recent, Partner = ProfileStats.FrequentPartner(mates) };
    }

    /// <summary>
    /// The viewer's record against this player (they were an opponent) and with them (their teammate), from the viewer's own saved
    /// matches. A local card is matched by its pilot; anyone else by profile key, else by name. Null for your own profile.
    /// </summary>
    public static ProfileStats.Versus? Versus(ClientRuntime rt, ServerContext ctx, long viewerCardId, long? targetCardId, string? targetKey, string? targetName)
    {
        if (targetCardId == viewerCardId) return null;
        var full = new CombatStats(ctx.Db).ForCard(viewerCardId, allHistory: true);
        var names = NamesFor(rt, ctx, viewerCardId, operatorView: false);
        uint targetPilot = targetCardId is { } tc && ctx.Cards.FindById(tc) is { } tcard && tcard.PilotId > 0 ? (uint)tcard.PilotId : 0;
        var key = PlayerProfiles.CleanKey(targetKey);
        bool Is(CombatStats.Fighter f, CombatStats.HistoryRow r)
        {
            if (f.Cpu) return false;
            if (targetPilot != 0 && r.Kind != "legacy-battle" && f.PilotId == targetPilot) return true;
            if (targetCardId is not null && targetPilot != 0) return false;   // a local card is found by its pilot only
            var theirs = names.KeyOf(f, r);
            if (key is not null && theirs is not null) return theirs == key;
            var n = names.Of(f, r, false);
            return !n.Cpu && !n.Hidden && !string.IsNullOrEmpty(n.Name) && !string.IsNullOrEmpty(targetName) && string.Equals(n.Name, targetName, StringComparison.Ordinal);
        }
        var rows = full.History.Where(h => h.Win is not null && (h.Teammate is not null || h.Opponents.Count > 0))
            .Select(h => new ProfileStats.VsRow(h.Win == true, h.Teammate is { } m && Is(m, h), h.Opponents.Any(o => Is(o, h))));
        return ProfileStats.VersusOf(rows);
    }
}
