using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-11 room issues] Optional per-seat "what went wrong" words in the matchmaker's room view. Older matchmakers send none and
/// older Clients ignore them.
/// <code>
/// GET /tag/room/{pilotId}, inside "room", on each seat:
///   "issues":   [ "noshow_fetch" | "noshow_relay" | "no_relay_support" | "dead" | "pair" | "port_closed" | "port_remapped" ]
///   "deadKind": "silent" | "unreachable" | "left" (only with "dead")
///   "pairWith": "16 hex"                          (only with "pair": the other seat; neither is blamed)
/// GET /tag/room/{pilotId} when the card is not in a room any more but the matchmaker still remembers why its last room failed:
///   "lastRoom": { "roomId": 123, "seats": [ { "pk": "16 hex", "you": true, "issues": [ ... ], "deadKind": "..." } ] }
/// </code>
/// "dead" is only sent for a seat that two or more other cabs could not hear. [2026-12-13] The two port words say that the Client could
/// not open (or keep) a seat's game port automatically; that alone proves nothing (a manual forward or IPv6 works without it), so a newer
/// matchmaker only sends them on the asking player's own seat, and this Client ignores them on anyone else's seat (older matchmakers).
/// Words only: no ids, no addresses, no port numbers.
/// </summary>
public static class RoomIssueWire
{
    public const string LastRoomField = "lastRoom";
    public const string NoShowFetch = "noshow_fetch";
    public const string NoShowRelay = "noshow_relay";
    public const string NoRelaySupport = "no_relay_support";
    public const string Dead = "dead";
    public const string Pair = "pair";
    public const string PortClosed = "port_closed";
    public const string PortRemapped = "port_remapped";
    public const string DeadSilent = "silent";
    public const string DeadUnreachable = "unreachable";
    public const string DeadLeft = "left";
    public const int MaxCodes = 4;

    public static readonly IReadOnlyList<string> Codes = new[] { NoShowFetch, NoShowRelay, NoRelaySupport, Dead, Pair, PortClosed, PortRemapped };

    /// <summary>The words about a seat's router (shown on that seat for everyone; the fix advice is for the seat's own player only).</summary>
    public static bool IsPort(string code) => code is PortClosed or PortRemapped;

    /// <summary>The known words of a seat's "issues" array, router words included on any seat. Null when there is nothing usable.</summary>
    public static IReadOnlyList<string>? ParseCodes(JsonNode? n)
    {
        if (n is not JsonArray a) return null;
        var list = new List<string>();
        foreach (var x in a.Take(16))
        {
            var c = x is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim().ToLowerInvariant() : null;
            if (c is null || !Codes.Contains(c) || list.Contains(c)) continue;
            list.Add(c);
            if (list.Count >= MaxCodes) break;
        }
        return list.Count == 0 ? null : list;
    }

    public static string? ParseDeadKind(JsonNode? n)
    {
        var s = n is JsonValue v && v.TryGetValue<string>(out var x) ? x.Trim().ToLowerInvariant() : null;
        return s is DeadSilent or DeadUnreachable or DeadLeft ? s : null;
    }

    /// <summary>[2026-12-13] "pairWith": the other seat's per-room key (16 hex), else null.</summary>
    public static string? ParsePairWith(JsonNode? n) =>
        CurrentRoomClient.Key(n is JsonValue v && v.TryGetValue<string>(out var x) ? x : null);

    /// <summary>
    /// "lastRoom" of a "not in a room" answer as a stub room: the room id and, per seat, its per-room key and words. Null when absent
    /// or empty. The stub has no mode, names or ping; it is only merged into a room the Client already holds (same room id).
    /// </summary>
    public static RoomSnap? ParseLastRoom(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var id = o["roomId"] is JsonValue v && v.TryGetValue<uint>(out var u) ? u : 0;
        if (id == 0) return null;
        var seats = new List<RoomSeat>();
        foreach (var s in (o["seats"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Take(CurrentRoomClient.MaxSeats))
        {
            var pk = CurrentRoomClient.Key(s["pk"] is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps : null);
            var you = s["you"] is JsonValue yv && yv.TryGetValue<bool>(out var yb) && yb;
            var codes = ParseCodes(s["issues"]);
            if (pk is null || codes is null) continue;
            seats.Add(new RoomSeat(0, you, false, "unknown", null, null, false, null, 0, "unknown", "unknown", 0, 0, 0, pk, null)
            {
                Issues = codes,
                DeadKind = codes.Contains(Dead) ? ParseDeadKind(s["deadKind"]) : null,
                PairWith = codes.Contains(Pair) ? ParsePairWith(s["pairWith"]) : null,
            });
        }
        return seats.Count == 0 ? null : new RoomSnap(id, "", false, null, 0, seats);
    }

    /// <summary>Puts the words of a stub (<see cref="ParseLastRoom"/>) onto the matching seats (same per-room key) of a room.
    /// Words already there stay. Returns the room unchanged when nothing matches.</summary>
    public static RoomSnap Merge(RoomSnap room, RoomSnap stub)
    {
        if (room.RoomId != stub.RoomId) return room;
        var changed = false;
        var seats = room.Seats.Select(s =>
        {
            var from = s.Pk is null ? null : stub.Seats.FirstOrDefault(x => x.Pk == s.Pk);
            if (from?.Issues is not { Count: > 0 } add) return s;
            var have = s.Issues ?? Array.Empty<string>();
            var all = have.Concat(add.Where(c => !have.Contains(c))).Take(MaxCodes).ToList();
            if (all.Count == have.Count) return s;
            changed = true;
            return s with { Issues = all, DeadKind = s.DeadKind ?? from.DeadKind, PairWith = s.PairWith ?? from.PairWith };
        }).ToList();
        return changed ? room with { Seats = seats } : room;
    }
}
