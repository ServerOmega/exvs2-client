using Exvs2LmStandin.Relay;

namespace Exvs2.CardServer.Local.Lm;

/// <summary>
/// [2026-11-19] One seat on the seat map. State: "free", "here" (a cab on this PC's LM/relay), "hub" (a cab from another
/// home on a shared hub LM: blocks the seat), "held" (the hub keeps the seat for a relay that is reconnecting or
/// reserved it: blocks the seat), "elsewhere" (another home on an isolated hub LM: the same number is fine there).
/// <see cref="CabIp"/> is for this process only (to match a seat with a cab folder or a card); it is never sent to a page.
/// </summary>
public sealed record LmSeatSlot(int? Seat, string State, string? Relay, DateTime? SinceUtc, string? CabIp = null)
{
    public bool Blocks => State is "here" or "hub" or "held";
}

/// <summary>One public LM on a relay hub, with a 16-seat map (no cab IPs or codes).</summary>
public sealed record HubLmView(string Id, string Name, string Description, int Used, int Free, int MaxCabs, bool Shared, bool IsDefault, bool Joined,
    IReadOnlyList<LmSeatSlot> Seats);

/// <summary>The seat map of the LM this PC uses: the built-in LM, or the hub LM in relay mode.</summary>
public sealed record LmSeatMap(LmMode Mode, LmState State, string? LmId, string? LmName, bool Shared, bool? HubOk, string? HubMessage,
    IReadOnlyList<LmSeatSlot> Seats, int MaxCabs, IReadOnlyList<HubLmView>? HubLms = null)
{
    public const int SeatCount = 16;
}

/// <summary>Builds the seat map from the local seat guard and (relay mode) the hub's LM listing. Pure, so it is tested alone.</summary>
public static class LmSeatMapBuilder
{
    /// <param name="local">Seats taken on this PC's LM/relay (seat guard).</param>
    /// <param name="hub">The LM this relay joined, from the hub's listing; null in local mode or when the hub didn't answer.</param>
    /// <param name="ownRelay">This relay's id on the hub (its own seats are already in <paramref name="local"/>).</param>
    public static IReadOnlyList<LmSeatSlot> Build(IReadOnlyList<(int Seat, string CabIp, DateTime SinceUtc)> local, LmListing? hub, string ownRelay)
    {
        var byseat = new Dictionary<int, LmSeatSlot>();
        var extra = new List<LmSeatSlot>();
        foreach (var l in local) byseat[l.Seat] = new LmSeatSlot(l.Seat, "here", null, l.SinceUtc, l.CabIp);
        if (hub?.Seats is { } hs)
            foreach (var s in hs)
            {
                var relay = s.Relay ?? "";
                var held = relay.EndsWith(" (reserved)", StringComparison.Ordinal) || relay.EndsWith(" (reconnecting)", StringComparison.Ordinal);
                var baseName = held ? relay[..relay.LastIndexOf(" (", StringComparison.Ordinal)] : relay;
                if (!held && string.Equals(baseName, ownRelay, StringComparison.OrdinalIgnoreCase)) continue;   // ours: local has it
                var state = !hub.Shared ? (held && string.Equals(baseName, ownRelay, StringComparison.OrdinalIgnoreCase) ? "held" : "elsewhere") : held ? "held" : "hub";
                var slot = new LmSeatSlot(s.Seat, state, relay, s.SinceUtc);
                if (s.Seat is not int n) { extra.Add(slot); continue; }
                if (byseat.TryGetValue(n, out var have) && (have.Blocks || !slot.Blocks)) continue;   // a blocking one wins
                byseat[n] = slot;
            }
        var list = new List<LmSeatSlot>();
        for (var i = 1; i <= LmSeatMap.SeatCount; i++) list.Add(byseat.TryGetValue(i, out var s) ? s : new LmSeatSlot(i, "free", null, null));
        list.AddRange(extra);
        return list;
    }

    /// <summary>The listing for the LM we joined: by id, else the configured one, else the hub's default.</summary>
    public static LmListing? Pick(IReadOnlyList<LmListing> list, string? joined, string? configured) =>
        list.FirstOrDefault(l => joined is { Length: > 0 } && l.Id == joined)
        ?? list.FirstOrDefault(l => configured is { Length: > 0 } && l.Id == configured)
        ?? list.FirstOrDefault(l => l.IsDefault)
        ?? (list.Count == 1 ? list[0] : null);
}
