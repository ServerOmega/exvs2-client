using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Exvs2.CardServer.Local.Parity;

public sealed record P2PPingCapability(bool Enabled, bool PeerRtt, int MinSamples, int MaxAgeSeconds,
    IReadOnlyList<int> ChoicesMs, IReadOnlyList<double> WidenSteps)
{
    public LagAvoidCapability? AvoidLag { get; init; }
    /// <summary>[2026-12-20] Cab-to-cab limits (ms) the server applies for 5 only / 4+ / 3+ / 2+, when it says the limit follows bars.</summary>
    public int[]? BarsMs { get; init; }
    public static bool ValidChoice(int value) => value is 0 or 80 or 120 or 160 or 200;
    /// <summary>[2026-12-20] The separate max P2P ping a server from the earlier proposal gets for a minimum-bars choice:
    /// 5 only = 80, 4+ = 160, 3+ = 200 ms (its loosest choice), Any = 0. Servers that follow bars ignore the field.</summary>
    public static int FromMinBars(int minBars) => ConnPrefs.CleanBars(minBars) switch { 5 => 80, 4 => 160, 3 => 200, _ => 0 };

    public static P2PPingCapability? Parse(JsonNode? node)
    {
        if (node is not JsonObject o || Int(o["v"]) != 1
            || Bool(o["enabled"]) is not bool enabled || Bool(o["peerRtt"]) is not bool peerRtt
            || Int(o["minSamples"]) is not int samples || samples is < 1 or > 1_000_000
            || Int(o["maxAgeSeconds"]) is not int age || age is < 1 or > 86400
            || o["choicesMs"] is not JsonArray choices || choices.Count is < 1 or > 4
            || choices.Any(c => Int(c) is not int n || n == 0 || !ValidChoice(n))
            || o["widenSteps"] is not JsonArray steps || steps.Count > 8) return null;
        var limits = choices.Select(c => Int(c)!.Value).Distinct().OrderBy(c => c).ToArray();
        var widening = new List<double>();
        foreach (var step in steps)
        {
            if (step is not JsonValue v || !v.TryGetValue<double>(out var value) || !double.IsFinite(value)
                || value <= 0 || value > 86400 || widening.Count > 0 && value <= widening[^1]) return null;
            widening.Add(value);
        }
        int[]? barsMs = null;
        if (o["barsMs"] is JsonObject bm)
        {
            var vals = new[] { Int(bm["b5"]), Int(bm["b4"]), Int(bm["b3"]), Int(bm["b2"]) };
            if (vals.All(v => v is > 0 and <= 5000)) barsMs = vals.Select(v => v!.Value).ToArray();
        }
        return new(enabled, peerRtt, samples, age, limits, widening) { AvoidLag = LagAvoidCapability.Parse(o["avoidLag"]), BarsMs = barsMs };
    }

    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
    private static bool? Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
}

public sealed record LagAvoidCapability(bool Enabled, IReadOnlyList<string> Choices, int ThresholdMs, string Metric,
    int HoldSeconds, int CooldownMinutes)
{
    public static bool ValidChoice(string? value) => value is "off" or "on" or "always";
    public static LagAvoidCapability? Parse(JsonNode? node)
    {
        static int? Number(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;
        if (node is not JsonObject o || o["enabled"] is not JsonValue e || !e.TryGetValue<bool>(out var enabled)
            || o["choices"] is not JsonArray choices || choices.Count is < 2 or > 3
            || choices.Any(n => n is not JsonValue v || !v.TryGetValue<string>(out var s) || !ValidChoice(s))
            || Number(o["thresholdMs"]) is not int threshold || threshold is < 1 or > 5000
            || o["metric"] is not JsonValue m || !m.TryGetValue<string>(out var metric) || metric is not ("p50" or "p95")
            || Number(o["holdSeconds"]) is not int hold || hold is < 0 or > 3600
            || Number(o["cooldownMinutes"]) is not int cooldown || cooldown is < 1 or > 1440) return null;
        var values = choices.Select(n => n!.GetValue<string>()).ToArray();
        return values.Distinct().Count() == values.Length && values.Contains("off") && values.Contains("on")
            ? new(enabled, values, threshold, metric, hold, cooldown) : null;
    }
}

public sealed record P2PPeerRtt(
    [property: JsonPropertyName("sk")] string Sk,
    [property: JsonPropertyName("p50Ms")] int P50Ms,
    [property: JsonPropertyName("n")] int Samples,
    [property: JsonPropertyName("ageSeconds")] double AgeSeconds);
