using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-08 profile] A custom room as the matchmaker's public player list shows it. A public room has its name, id (to join it
/// from a profile), mode, size and the server that keeps it; a private room is the kind only. Never a room code.
/// Older matchmakers send no room, and every row then has none.
/// </summary>
public sealed record PlayerRoom(string Kind, long? Id = null, string? Name = null, string? Mode = null, int? Members = null, int? Limit = null,
    string? Home = null, uint? ClassMin = null, uint? ClassMax = null, bool? Open = null)
{
    public const string Public = "public", Private = "private";
    public bool IsPublic => Kind == Public && Id is > 0;

    /// <summary>Only the known fields, cleaned. Null when the node isn't a room.</summary>
    public static PlayerRoom? Clean(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var kind = (o["kind"] as JsonValue)?.TryGetValue<string>(out var k) == true ? k : null;
        if (kind == Private) return new PlayerRoom(Private);
        if (kind != Public) return null;
        long? id = o["id"] is JsonValue iv && iv.TryGetValue<long>(out var l) && l is > 0 and <= int.MaxValue ? l : null;
        if (id is null) return new PlayerRoom(Private);   // a public room without an id can't be joined: shown like a private one
        static string? S(JsonNode? x, int max)
        {
            var v = (x as JsonValue)?.TryGetValue<string>(out var t) == true ? t : null;
            if (string.IsNullOrWhiteSpace(v)) return null;
            v = new string(v.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (v.Length > max) v = v[..max];
            return v.Length == 0 || Presence.PresenceText.LooksPrivate(v) ? null : v;
        }
        static int? I(JsonNode? x, int max) => x is JsonValue v && v.TryGetValue<int>(out var i) && i >= 0 && i <= max ? i : null;
        var mode = S(o["mode"], 8) is { } m && m is "solo" or "team" or "mix" ? m : null;
        uint? cls(JsonNode? x) => x is JsonValue v && v.TryGetValue<uint>(out var c) && c is >= 1 and <= 4 ? c : null;
        return new PlayerRoom(Public, id, S(o["name"], 36), mode, I(o["members"], 999), I(o["limit"], 999), S(o["home"], 40),
            cls(o["classMin"]), cls(o["classMax"]), o["open"] is JsonValue ov && ov.TryGetValue<bool>(out var op) ? op : null);
    }
}

/// <summary>[2026-12-08 profile] The custom room this player searches or plays in (null = none or not known).</summary>
public sealed partial record PlayerRow
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PlayerRoom? Room { get; init; }
}
