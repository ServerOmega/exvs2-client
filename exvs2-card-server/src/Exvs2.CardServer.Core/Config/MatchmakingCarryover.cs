using System.Text.Json;
using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Core.Config;

/// <summary>
/// Shared wording when the Client has saved servers but no active (Client default) matchmaking URL,
/// and the copy-data helper that carries that URL from an earlier install's cardserver.json.
/// Messages never include addresses or secrets.
/// </summary>
public static class MatchmakingCarryover
{
    public const string NoDefaultServer = "No Client default server: open Servers and press Use this server";

    /// <summary>True when this matchmaking section has no usable match address (starter or cleared).</summary>
    public static bool IsEmptyOrStarter(JsonNode? matchmaking) => string.IsNullOrWhiteSpace(UrlOf(matchmaking));

    public static bool IsEmptyOrStarterUrl(string? matchUrl) => string.IsNullOrWhiteSpace(matchUrl);

    /// <summary>
    /// If <paramref name="destPath"/> has no match address and <paramref name="srcPath"/> has one, copy the
    /// matchmaking fields (label, matchUrl and related settings) into the dest file. When dest is missing,
    /// the whole file is copied. Never prints or returns URLs or secrets.
    /// </summary>
    public static string ApplyFile(string destPath, string srcPath)
    {
        if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
            return "Earlier build has no cardserver.json; matchmaking was not changed.";
        if (string.IsNullOrWhiteSpace(destPath) || !File.Exists(destPath))
        {
            if (string.IsNullOrWhiteSpace(destPath)) return "This build's cardserver.json path is missing; matchmaking was not changed.";
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            File.Copy(srcPath, destPath);
            return "Copied cardserver.json from the earlier build (this build did not have one).";
        }

        var dest = Parse(File.ReadAllText(destPath));
        var src = Parse(File.ReadAllText(srcPath));
        if (dest is null) return "This build's cardserver.json could not be read; matchmaking was not changed.";
        if (src is null) return "Earlier build's cardserver.json could not be read; matchmaking was not changed.";

        var destMm = dest["matchmaking"];
        var srcMm = src["matchmaking"];
        if (!IsEmptyOrStarter(destMm))
            return "This build already has a matchmaking address; left cardserver.json as it is.";
        if (IsEmptyOrStarter(srcMm))
            return "Earlier build also has no matchmaking address; left cardserver.json as it is.";

        dest["matchmaking"] = CopyMatchmaking(srcMm!, destMm);
        var json = dest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var had = File.ReadAllText(destPath);
        if (Norm(had) == Norm(json))
            return "This build's cardserver.json already has those matchmaking settings; left it as it is.";
        File.Copy(destPath, destPath + ".bak", overwrite: true);
        var tmp = destPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, destPath, overwrite: true);
        var label = LabelOf(srcMm);
        return string.IsNullOrWhiteSpace(label)
            ? "Carried over the matchmaking server from the earlier build. This build's cardserver.json had no match address set."
            : "Carried over the matchmaking server (" + label + ") from the earlier build. This build's cardserver.json had no match address set.";
    }

    internal static JsonObject CopyMatchmaking(JsonNode src, JsonNode? dest)
    {
        var into = new JsonObject();
        if (dest is JsonObject have)
            foreach (var kv in have)
                into[kv.Key] = kv.Value is null ? null : JsonNode.Parse(kv.Value.ToJsonString());
        if (src is not JsonObject from) return into;
        foreach (var kv in from)
        {
            if (string.Equals(kv.Key, "tagSecret", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kv.Key, "secret", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kv.Key, "tagSecretValue", StringComparison.OrdinalIgnoreCase))
                continue; // never copy a secret if one was wrongly stored here
            into[kv.Key] = kv.Value is null ? null : JsonNode.Parse(kv.Value.ToJsonString());
        }
        return into;
    }

    static JsonObject? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        }
        catch (JsonException) { return null; }
    }

    static string UrlOf(JsonNode? mm)
    {
        if (mm is not JsonObject o) return "";
        foreach (var key in new[] { "matchUrl", "MatchUrl" })
            if (o[key] is JsonValue v && v.TryGetValue<string>(out var s)) return s ?? "";
        return "";
    }

    static string Norm(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');

    static string LabelOf(JsonNode? mm)
    {
        if (mm is not JsonObject o) return "";
        foreach (var key in new[] { "label", "Label" })
            if (o[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)) return s.Trim();
        return "";
    }
}
