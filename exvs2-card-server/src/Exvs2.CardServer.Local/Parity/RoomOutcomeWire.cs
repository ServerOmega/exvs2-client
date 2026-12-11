using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-10 room outcome] Two optional fields of the matchmaker's replies (older servers send neither; older Clients ignore them):
/// <code>
/// POST /tag/presence reply, top level, only while the card is waiting in a public queue:
///   "queue":    { "humans": 3, "needed": 4 }          // compatible humans waiting, out of the humans a room needs
/// POST /tag/presence reply, top level, once a reason for this card's last room is known (also after it searches again):
///   "lastRoom": { "roomId": 123, "endReason": "played" | "failed" | "noshow" | "drop" }
/// GET /tag/room/{pilotId} reply, inside "room", next to the existing "ended":
///   "endReason": "played" | "failed" | "noshow" | "drop"
/// </code>
/// Counts and words only: never who the other players are, no ids of other cards, no addresses.
/// </summary>
public static class RoomOutcomeWire
{
    public const string QueueField = "queue";
    public const string LastRoomField = "lastRoom";
    public const string EndReasonField = "endReason";
    public const string Played = "played";
    public const string Failed = "failed";
    public const string NoShow = "noshow";
    public const string Drop = "drop";
    public static readonly IReadOnlyList<string> Reasons = new[] { Played, Failed, NoShow, Drop };

    static int? Int(JsonNode? n, int max) => n is JsonValue v && v.TryGetValue<int>(out var i) && i >= 0 && i <= max ? i : null;

    /// <summary>"queue": (humans, needed); null when absent or not sensible.</summary>
    public static (int Humans, int Needed)? ParseQueue(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var h = Int(o["humans"], 64);
        var need = Int(o["needed"], 8);
        if (h is null || need is not (>= 2)) return null;
        return (Math.Min(h.Value, need.Value), need.Value);
    }

    /// <summary>A reason word, or null when unknown.</summary>
    public static string? Reason(JsonNode? n)
    {
        var s = n is JsonValue v && v.TryGetValue<string>(out var x) ? x.Trim().ToLowerInvariant() : null;
        return s is not null && Reasons.Contains(s) ? s : null;
    }

    /// <summary>"lastRoom": (roomId, reason); null when absent or not sensible.</summary>
    public static (uint RoomId, string Reason)? ParseLastRoom(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var id = o["roomId"] is JsonValue v && v.TryGetValue<uint>(out var u) ? u : 0;
        var r = Reason(o[EndReasonField]);
        return id == 0 || r is null ? null : (id, r);
    }
}
