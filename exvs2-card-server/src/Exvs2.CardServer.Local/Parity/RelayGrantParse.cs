using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>[2026-12-09 relay fallback] A relay grant for one card's seat: the room, the seat's per-room serial key
/// (which cab here) and the text for that cab's hook.</summary>
public sealed record RelayGrantInfo(uint RoomId, string Sk, string Grant);

/// <summary>
/// [2026-12-09 relay fallback] The <c>relay</c> part of the matchmaker's room view (GET /tag/room/{pilotId}): the asking
/// card's own grant. Matchmakers without a relay send none, which means direct play, exactly as before.
/// </summary>
public static class RelayGrantParse
{
    /// <summary>{ roomId, sk, grant } -> the grant; missing or malformed -> null.</summary>
    public static RelayGrantInfo? Parse(JsonNode? node)
    {
        try
        {
            if (node is not JsonObject o) return null;
            var roomId = o["roomId"] is JsonValue r ? RoomIdOf(r) : 0;
            var sk = o["sk"] is JsonValue s && s.TryGetValue<string>(out var k) ? k : null;
            var grant = o["grant"] is JsonValue g && g.TryGetValue<string>(out var t) ? t : null;
            if (roomId == 0 || sk is not { Length: 16 } || !sk.All(Uri.IsHexDigit) || !HookRelayGrant.Valid(grant)) return null;
            return new RelayGrantInfo(roomId, sk.ToLowerInvariant(), grant!);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return null; }
    }

    // parsed JSON holds a JsonElement (any integer type works); a built JsonObject holds the CLR type it was given
    private static uint RoomIdOf(JsonValue v) =>
        v.TryGetValue<uint>(out var u) ? u : v.TryGetValue<int>(out var i) && i > 0 ? (uint)i : v.TryGetValue<long>(out var l) && l is > 0 and <= uint.MaxValue ? (uint)l : 0;
}
