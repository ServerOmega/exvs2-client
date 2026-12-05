using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Exvs2.CardServer.AdminProto.Json;

public static class AdminJson
{
    /// <summary>camelCase, enums as camelCase strings, unknown members rejected (a typo in a patch must not be silently dropped).</summary>
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            WriteIndented = false,
            // Not HTML: keep quotes and kana readable in diffs and the audit log.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        return o;
    }

    public static JsonNode ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Options)!;

    public static string Text(JsonNode node) => node.ToJsonString(Options);
}

/// <summary>JSON Merge Patch, RFC 7386: objects merge, everything else replaces, null removes the member.</summary>
public static class MergePatch
{
    public static JsonNode? Apply(JsonNode? target, JsonNode? patch)
    {
        if (patch is not JsonObject po) return patch?.DeepClone();
        var result = target is JsonObject to ? (JsonObject)to.DeepClone() : new JsonObject();
        foreach (var (key, value) in po)
        {
            if (value is null) { result.Remove(key); continue; }
            var merged = Apply(result[key], value);
            result[key] = merged;
        }
        return result;
    }
}

public sealed record FieldChange(string Path, string? Before, string? After);

/// <summary>Leaf-by-leaf diff of two JSON trees. Paths look like <c>profile.playerName</c> or <c>favouriteSuits[0].suitId</c>.</summary>
public static class JsonDiff
{
    public static List<FieldChange> Diff(JsonNode? before, JsonNode? after)
    {
        var a = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var b = new SortedDictionary<string, string>(StringComparer.Ordinal);
        Flatten(before, "", a);
        Flatten(after, "", b);
        var list = new List<FieldChange>();
        foreach (var key in a.Keys.Union(b.Keys).OrderBy(k => k, StringComparer.Ordinal))
        {
            a.TryGetValue(key, out var x);
            b.TryGetValue(key, out var y);
            if (!string.Equals(x, y, StringComparison.Ordinal)) list.Add(new FieldChange(key, x, y));
        }
        return list;
    }

    private static void Flatten(JsonNode? node, string path, IDictionary<string, string> into)
    {
        switch (node)
        {
            case JsonObject o:
                if (o.Count == 0 && path.Length > 0) { into[path] = "{}"; return; }
                foreach (var (k, v) in o) Flatten(v, path.Length == 0 ? k : path + "." + k, into);
                return;
            case JsonArray arr:
                if (arr.Count == 0) { into[path] = "[]"; return; }
                for (int i = 0; i < arr.Count; i++) Flatten(arr[i], $"{path}[{i}]", into);
                return;
            case null:
                if (path.Length > 0) into[path] = "null";
                return;
            default:
                into[path] = AdminJson.Text(node);
                return;
        }
    }
}
