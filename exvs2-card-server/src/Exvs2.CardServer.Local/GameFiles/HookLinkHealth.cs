using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>Versioned, additive local hook diagnostics. Endpoint hashes never leave the local reader/tracker.</summary>
public static class HookLinkHealth
{
    public sealed record Waits(uint Pad, string Mapping, long Frames, long Rescued, long Unrescued,
        long Late1, long Late2, long Late3);
    public sealed record Peer(string Hash, string Identity, string? Serial, int? Seat, string Path,
        int? Rtt, int? RecentRtt, double? Jitter, double? Loss, Waits? Waiting);
    public sealed record Snapshot(int Pid, int Battle, DateTimeOffset Started, string? Room, IReadOnlyList<Peer> Peers);

    public static Snapshot? Parse(JsonObject? root)
    {
        if (root?["lh"] is not JsonObject block || Int(block["lv"]) != 1
            || Int(root["pid"]) is not int pid || pid <= 0
            || Int(block["bat"]) is not int battle || battle <= 0
            || Long(block["bst"]) is not long started || started is <= 0 or > 253402300799999) return null;
        var room = Text(block["room"]);
        if (block.ContainsKey("room") && !Hex(room, 16)) return null;
        var peers = new List<Peer>();
        foreach (var p in (block["peers"] as JsonArray ?? new()).OfType<JsonObject>().Take(8))
        {
            var hash = Text(p["h"]);
            var identity = Text(p["idq"]);
            if (!Hex(hash, 8) || identity is not ("serial" or "seat" or "none")) continue;
            var serial = identity == "serial" ? CleanSerial(Text(p["s"])) : null;
            var seat = Int(p["seat"]) is >= 1 and <= 8 ? Int(p["seat"]) : null;
            if (identity == "serial" && serial is null || identity == "seat" && seat is null) continue;
            var samples = Long(p["n"]);
            var waiting = ParseWaits(p, Long(block["fr"]));
            peers.Add(new(hash!, identity!, serial, seat,
                Text(p["path"]) is "direct" or "punched" or "ipv6" or "relay" or "pending" ? Text(p["path"])! : "unknown",
                samples > 0 ? Rtt(p["rtt"]) : null, samples > 0 ? Rtt(p["rtt3"]) : null,
                samples > 0 ? Number(p["jit"], 5000) : null, Number(p["loss"], 100), waiting));
        }
        return new(pid, battle, DateTimeOffset.FromUnixTimeMilliseconds(started), room?.ToLowerInvariant(), peers);
    }

    private static Waits? ParseWaits(JsonObject p, long? frames)
    {
        var pad = Long(p["pad"]);
        var mapping = Text(p["pm"]);
        var w = Count(p["w"]); var wr = Count(p["wr"]); var wu = Count(p["wu"]);
        var l1 = Count(p["l1"]); var l2 = Count(p["l2"]); var l3 = Count(p["l3"]);
        if (pad is null or < 0 or >= uint.MaxValue || mapping is not ("exact" or "corr")
            || w is null || wr is null || wu is null || l1 is null || l2 is null || l3 is null
            || frames is null or < 0 or > uint.MaxValue || w > frames
            || w != wr + wu || w != l1 + l2 + l3) return null;
        return new((uint)pad.Value, mapping!, w.Value, wr.Value, wu.Value, l1.Value, l2.Value, l3.Value);
    }

    private static string? CleanSerial(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var t = value.Trim();
        return t.Length is >= 3 and <= 64 && t.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? t : null;
    }
    private static bool Hex(string? value, int length) => value?.Length == length && value.All(Uri.IsHexDigit);
    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;
    private static long? Long(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : null;
    private static long? Count(JsonNode? n) => Long(n) is long x and >= 0 and <= uint.MaxValue ? x : null;
    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var x) ? x : null;
    private static int? Rtt(JsonNode? n) => Int(n) is int x and >= 0 and <= 5000 ? x : null;
    private static double? Number(JsonNode? n, double max) =>
        n is JsonValue v && v.TryGetValue<double>(out var x) && double.IsFinite(x) && x >= 0 && x <= max ? x : null;
}
