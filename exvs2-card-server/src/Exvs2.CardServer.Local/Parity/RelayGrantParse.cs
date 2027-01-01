using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>[2026-12-09 relay fallback] A relay grant for one card's seat: the room, the seat's per-room serial key
/// (which cab here) and the text for that cab's hook.</summary>
public sealed record RelayGrantInfo(uint RoomId, string Sk, string Grant)
{
    /// <summary>Present only on explicit queued-pair authorization, never inferred from an ended room.</summary>
    public PairTransportLease? PairTransport { get; init; }
}

/// <summary>Server authorization for the original human pair's transport while it is queued. Memory only.</summary>
public sealed record PairTransportLease(string LeaseId, string SelfPk, string PartnerPk, long ExpiresAtUnixMs);

/// <summary>
/// [2026-12-09 relay fallback] The <c>relay</c> part of the matchmaker's room view (GET /tag/room/{pilotId}): the asking
/// card's own grant. Matchmakers without a relay send none, which means direct play, exactly as before.
/// </summary>
public static class RelayGrantParse
{
    /// <summary>Optional v1 queued-pair authorization. Never inferred from NotInRoom or presence.</summary>
    public static RelayGrantInfo? ParsePairTransport(JsonNode? node)
    {
        try
        {
            if (node is not JsonObject o || o["v"] is not JsonValue v || !v.TryGetValue<int>(out var version) || version != 1 ||
                o["state"] is not JsonValue s || !s.TryGetValue<string>(out var state) || state != "queued" ||
                Parse(o["relay"]) is not { } relay ||
                o["roomId"] is not JsonValue r || RoomIdOf(r) != relay.RoomId) return null;
            string? Key(string name) => o[name] is JsonValue value && value.TryGetValue<string>(out var key) &&
                key.Length == 16 && key.All(Uri.IsHexDigit) ? key.ToLowerInvariant() : null;
            var sk = Key("selfSk"); var self = Key("selfPk"); var partner = Key("partnerPk");
            if (sk != relay.Sk || self is null || partner is null || self == partner ||
                o["leaseId"] is not JsonValue l || !l.TryGetValue<string>(out var leaseId) ||
                leaseId.Length is < 16 or > 64 || !leaseId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                o["expiresAtUnixMs"] is not JsonValue e || !e.TryGetValue<long>(out var expires) ||
                expires is <= 0 or > 253402300799999) return null;
            return relay with { PairTransport = new(leaseId, self, partner, expires) };
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return null; }
    }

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
            var text = WithSideKey(grant!, SideKeyFrom(o));
            if (!HookRelayGrant.Valid(text)) return null;
            return new RelayGrantInfo(roomId, sk.ToLowerInvariant(), text);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return null; }
    }

    /// <summary>Optional per-room side key. The hook wants <c>sidekey=</c> plus exactly 32 lowercase hex characters.
    /// A missing field leaves the grant unchanged. A malformed value is dropped so the rest of the grant still works.
    /// Never logged.</summary>
    static string? SideKeyFrom(JsonObject o)
    {
        foreach (var name in new[] { "sidekey", "sideChannelKey", "side_channel_key" })
        {
            if (o[name] is JsonValue v && v.TryGetValue<string>(out var s) && ValidSideKey(s))
                return s.ToLowerInvariant();
        }
        return null;
    }

    static bool ValidSideKey(string? s) =>
        s is { Length: 32 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    static string WithSideKey(string grant, string? fromJson)
    {
        var lines = grant.Replace("\r\n", "\n").Split('\n');
        var kept = new List<string>();
        string? existing = null;
        foreach (var line in lines)
        {
            if (line.StartsWith("sidekey=", StringComparison.Ordinal))
            {
                var value = line["sidekey=".Length..];
                if (ValidSideKey(value)) existing = value.ToLowerInvariant();
                continue;
            }
            if (line.StartsWith("sideChannelKey=", StringComparison.Ordinal) || line.StartsWith("side_channel_key=", StringComparison.Ordinal))
                continue;
            if (line.Length > 0) kept.Add(line);
        }
        var key = existing ?? fromJson;
        var text = string.Join("\n", kept) + "\n";
        if (key is not null) text += "sidekey=" + key + "\n";
        return text;
    }

    // parsed JSON holds a JsonElement (any integer type works); a built JsonObject holds the CLR type it was given
    private static uint RoomIdOf(JsonValue v) =>
        v.TryGetValue<uint>(out var u) ? u : v.TryGetValue<int>(out var i) && i > 0 ? (uint)i : v.TryGetValue<long>(out var l) && l is > 0 and <= uint.MaxValue ? (uint)l : 0;
}
