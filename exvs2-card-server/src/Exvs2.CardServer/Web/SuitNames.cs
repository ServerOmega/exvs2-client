using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-06 room data] Suit names for every suit id, whatever this PC has. In order (later wins): names learned from
/// the matchmakers this Client uses (GET /tag/room/suit-names) and from other players' shared reports
/// (data/suit-names-learned.json), the image folder's data/MobileSuits.json, and the operator's own labels
/// (data/playerlist-labels.json). The list built into the Client (wwwroot/suit-names.json, id and English name only) is
/// the last fallback under all of those. "MS #id" only when nobody knows it.
/// </summary>
public static class SuitNames
{
    public const string LearnedFile = "suit-names-learned.json";
    public const int MaxEntries = 5000, MaxLabel = 40;
    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<string, (DateTime Stamp, long Len, Dictionary<string, string> Names)> CatalogCache = new(StringComparer.Ordinal);

    private static Dictionary<string, string>? _bundled;

    /// <summary>The names built into this Client (id → name).</summary>
    public static IReadOnlyDictionary<string, string> Bundled()
    {
        if (_bundled is not null) return _bundled;
        try
        {
            if (ClientWeb.Asset("suit-names.json") is { } b)
                return _bundled = FlairLabels.Parse(System.Text.Encoding.UTF8.GetString(b)).Suits.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        }
        catch (Exception) { }
        return _bundled = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>Every known name (id → name).</summary>
    public static Dictionary<string, string> All(ClientRuntime rt)
    {
        var d = new Dictionary<string, string>(Bundled(), StringComparer.Ordinal);
        foreach (var kv in Learned(rt.Config.DataDir)) d[kv.Key] = kv.Value;
        try
        {
            if (CardImages.ResolveServed(rt, "data", "MobileSuits.json", new[] { ".json" }) is { } file)
                foreach (var kv in Catalog(file)) d[kv.Key] = kv.Value;
        }
        catch (Exception) { }
        foreach (var kv in FlairLabels.Load(rt.Config.DataDir).Suits) d[kv.Key] = kv.Value;
        return d;
    }

    /// <summary>The name of one suit (null = unknown).</summary>
    public static string? Of(IReadOnlyDictionary<string, string> names, uint id) =>
        id == 0 ? null : names.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out var n) ? n : null;

    /// <summary>The page label of one suit: its name, else "MS #id"; "" for no suit.</summary>
    public static string Label(IReadOnlyDictionary<string, string> names, uint id) => id == 0 ? "" : Of(names, id) ?? $"MS #{id}";

    /// <summary>A labels set whose suit list holds every known name (for code that takes <see cref="FlairLabels.Labels"/>).</summary>
    public static FlairLabels.Labels WithAllSuits(ClientRuntime rt, FlairLabels.Labels labels) => labels with { Suits = All(rt) };

    internal static Dictionary<string, string> Catalog(string file)
    {
        var fi = new FileInfo(file);
        if (!fi.Exists || fi.Length > CardImages.MaxJsonBytes) return new();
        if (CatalogCache.TryGetValue(file, out var c) && c.Stamp == fi.LastWriteTimeUtc && c.Len == fi.Length) return c.Names;
        var names = ParseCatalog(File.ReadAllText(file));
        CatalogCache[file] = (fi.LastWriteTimeUtc, fi.Length, names);
        return names;
    }

    /// <summary>MobileSuits.json rows ({"Id":334,"Value":"name"}) → id → name. Bad rows are skipped.</summary>
    public static Dictionary<string, string> ParseCatalog(string json)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        JsonNode? root;
        try { root = JsonNode.Parse(json.TrimStart('\uFEFF')); } catch (JsonException) { return d; }
        if (root is not JsonArray a) return d;
        foreach (var x in a.OfType<JsonObject>())
        {
            if (d.Count >= MaxEntries) break;
            var idNode = x["Id"] ?? x["ID"];
            if (idNode is not JsonValue iv || !long.TryParse(iv.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0 || id > 99_999) continue;
            if (Clean(x["Value"] is JsonValue vv && vv.TryGetValue<string>(out var s) ? s : null) is not { } name || name == "-") continue;
            d[id.ToString(CultureInfo.InvariantCulture)] = name;
        }
        return d;
    }

    private static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = new string(s.Where(c => !char.IsControl(c) && c != '<' && c != '>').ToArray()).Trim();
        return t.Length == 0 ? null : t.Length > MaxLabel ? t[..MaxLabel] : t;
    }

    public static Dictionary<string, string> Learned(string dataDir)
    {
        var file = Path.Combine(dataDir, LearnedFile);
        lock (Gate)
        {
            try
            {
                if (!File.Exists(file) || new FileInfo(file).Length > 1024 * 1024) return new(StringComparer.Ordinal);
                return FlairLabels.Parse(File.ReadAllText(file)).Suits.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(StringComparer.Ordinal); }
        }
    }

    /// <summary>Adds names this Client didn't know yet (existing names stay). Returns how many were added.</summary>
    public static int Learn(string dataDir, IEnumerable<KeyValuePair<string, string>> names)
    {
        lock (Gate)
        {
            var cur = Learned(dataDir);
            var added = 0;
            foreach (var kv in names)
            {
                if (cur.Count >= MaxEntries) break;
                if (!uint.TryParse(kv.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0 || id > 99_999) continue;
                if (Clean(kv.Value) is not { } n || n.StartsWith("MS #", StringComparison.Ordinal)) continue;
                var k = id.ToString(CultureInfo.InvariantCulture);
                if (cur.ContainsKey(k)) continue;
                cur[k] = n; added++;
            }
            if (added == 0) return 0;
            try
            {
                Directory.CreateDirectory(dataDir);
                var file = Path.Combine(dataDir, LearnedFile);
                var o = new JsonObject { ["_about"] = "Suit names this Client learned from its servers and other players. Text only.", ["suits"] = new JsonObject(cur.OrderBy(kv => int.Parse(kv.Key, CultureInfo.InvariantCulture)).Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value)))) };
                File.WriteAllText(file + ".tmp", o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                File.Move(file + ".tmp", file, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
            return added;
        }
    }
}
