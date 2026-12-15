using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-15 player list filter note] The filters another player has on that keep other players from being matched with them,
/// as a newer matchmaker lists them on a player row ("filters": {"wired": "only" | "no-wifi", "minBars": 3-5, "sameRegion": true}),
/// in force right now (after any search widening). Absent = no filter. Words and numbers only, never an address.
/// The Client uses them to decide, for its own players, whether a row can be connected to. The raw values stay inside the Client:
/// the page only gets the yes/no (<see cref="PlayerRow.BlockedByFilter"/>).
/// </summary>
public sealed record PlayerFilters(string Wired, int MinBars, bool SameRegion)
{
    public const string WiredOnly = "only", NoWifi = "no-wifi";

    public bool Any => Wired.Length > 0 || MinBars > 0 || SameRegion;

    /// <summary>Only the known fields, cleaned. Null when the row has no filter (or an older matchmaker sent none).</summary>
    public static PlayerFilters? Clean(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var w = (o["wired"] as JsonValue)?.TryGetValue<string>(out var ws) == true ? ws.Trim().ToLowerInvariant() : "";
        w = w switch { WiredOnly => WiredOnly, NoWifi => NoWifi, _ => "" };
        var bars = o["minBars"] is JsonValue bv && bv.TryGetValue<int>(out var b) ? ConnPrefs.CleanBars(b) : 0;
        var same = o["sameRegion"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && s;
        var f = new PlayerFilters(w, bars, same);
        return f.Any ? f : null;
    }

    /// <summary>
    /// True when this player's filters keep the viewer's card from being matched with them, using the matchmaker's own answer for the
    /// viewer (<paramref name="viewer"/>: its connection word, bars and region as the server filters on them). The same rules the
    /// matchmaker uses for the other player's side of a pair. Anything the server hasn't measured yet, or doesn't use, never counts as a
    /// block: the note is only shown when the Client is sure.
    /// </summary>
    public bool Blocks(ConnReply viewer, string? theirRegion)
    {
        if (viewer is null || !viewer.Enabled || !Any) return false;
        // a wired player whose server check hasn't finished is not "unknown" yet: no verdict, no note
        var pending = viewer.Effective == "unknown" && viewer.Reported == "wired" && viewer.Probe is "none" or "checking";
        if (Wired == WiredOnly && viewer.Effective != "wired" && !pending) return true;
        if (Wired == NoWifi && viewer.Effective == "wifi") return true;
        if (MinBars > 0 && viewer.BarsFilter && viewer.Bars > 0 && viewer.Bars < MinBars) return true;
        if (SameRegion && viewer.RegionFilter)
        {
            var mine = viewer.Region.Length > 0 ? viewer.Region : viewer.PlayerRegion;
            if (mine.Length > 0 && !string.IsNullOrEmpty(theirRegion) && !string.Equals(mine, theirRegion, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Marks each row this Client's players can't connect to because of its filters. <paramref name="viewers"/> are the matchmaker's
    /// answers for the cards this Client has on that server; a row counts only when every one of them is kept apart (one card that can
    /// still meet the player means the Client can). Rows with no filter, rows in a match or a custom room (filters don't apply there)
    /// and the Client's own cards (<paramref name="ownNames"/>) are left alone. No viewers: nothing is marked.
    /// </summary>
    public static IReadOnlyList<PlayerRow> Mark(IReadOnlyList<PlayerRow> rows, IReadOnlyList<ConnReply> viewers, ISet<string> ownNames)
    {
        if (viewers.Count == 0 || rows.Count == 0 || !rows.Any(r => r.Filters is not null)) return rows;
        var result = new List<PlayerRow>(rows.Count);
        foreach (var r in rows)
        {
            var blocked = r.Filters is { } f && r.State != "in_match" && r.Room is null && r.PrivateRoom is null
                && !(r.Name is { } n && ownNames.Contains(n)) && viewers.All(v => f.Blocks(v, r.Region));
            result.Add(blocked ? r with { BlockedByFilter = true } : r);
        }
        return result;
    }
}
