using System.Text.Json;
using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>Strict-serial battle p50s only. A recent average proves sample recency but is never substituted for p50.</summary>
public static class HookP2PRtt
{
    public sealed record Peer(string Serial, int P50Ms, int Samples);
    public sealed record Snapshot(int Pid, int Battle, DateTimeOffset At, DateTimeOffset BattleStarted, string Serial, string? Session,
        IReadOnlyList<Peer> Peers);

    public static Snapshot? Read(string folder, DateTimeOffset now)
    {
        var path = Path.Combine(folder, HookLiveStats.FileName);
        if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024) return null;
        return Parse(File.ReadAllText(path), HookLiveStats.FolderSerial(folder), now);
    }

    public static Snapshot? Parse(string text, string? configuredSerial, DateTimeOffset now)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
        if (root is null || Long(root["ts"]) is not long timestamp || timestamp is <= 0 or > 253402300799999) return null;
        var live = HookLiveStats.Parse(text, now);
        if (Int(root["v"]) != 1 || live is null || live.Phase != 4 || live.At > now
            || root["lh"] is not JsonObject lh || Int(lh["lv"]) != 1
            || Int(root["pid"]) is not int pid || pid <= 0 || Int(lh["bat"]) is not int battle || battle <= 0
            || Long(lh["bst"]) is not long started || started is <= 0 or > 253402300799999
            || lh["peers"] is not JsonArray entries || entries.Count > 8) return null;
        var began = DateTimeOffset.FromUnixTimeMilliseconds(started);
        if (began > live.At || HookLiveStats.OwnSerial(live.Serial, configuredSerial) is not { } own) return null;
        var session = Text(lh["room"]);
        if (lh.ContainsKey("room") && (session?.Length != 16 || !session.All(Uri.IsHexDigit))) return null;
        var peers = new List<Peer>();
        foreach (var p in entries.OfType<JsonObject>())
        {
            if (Text(p["idq"]) != "serial" || HookLiveStats.CleanSerial(Text(p["s"])) is not { } serial || serial == own
                || Int(p["rtt"]) is not int p50 || p50 is < 1 or > 1000
                || Int(p["n"]) is not int samples || samples < 1
                || Int(p["rtt3"]) is not int recent || recent is < 0 or > 5000) continue;
            peers.Add(new(serial, p50, samples));
        }
        return new(pid, battle, live.At, began, own, session?.ToLowerInvariant(),
            peers.GroupBy(p => p.Serial, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray());
    }

    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;
    private static long? Long(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : null;
    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var x) ? x : null;
}
