using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Exvs2.CardServer.Local.Parity;

public sealed record P2PPingCapability(bool Enabled, bool PeerRtt, int MinSamples, int MaxAgeSeconds,
    IReadOnlyList<int> ChoicesMs, IReadOnlyList<double> WidenSteps)
{
    public static bool ValidChoice(int value) => value is 0 or 80 or 120 or 160 or 200;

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
        return new(enabled, peerRtt, samples, age, limits, widening);
    }

    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
    private static bool? Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
}

public sealed record P2PPeerRtt(
    [property: JsonPropertyName("sk")] string Sk,
    [property: JsonPropertyName("p50Ms")] int P50Ms,
    [property: JsonPropertyName("n")] int Samples,
    [property: JsonPropertyName("ageSeconds")] double AgeSeconds);
