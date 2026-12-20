namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-20 players list P2P ping] One card's cab-to-cab pings to the listed players, from the matchmaker's per-viewer answer
/// (POST {base}/tag/players/filtered, field <c>p2p</c>). <see cref="Supported"/> is false for an older matchmaker that doesn't send it.
/// </summary>
public sealed record P2pListAnswer(bool Supported, IReadOnlyList<P2pListAnswer.Entry> Entries)
{
    /// <summary>Ms: the ping. Measured: a measured cab-to-cab sample (else estimated from both players' pings to the server).
    /// AgeSeconds: how old the measured sample is (null when not said).</summary>
    public sealed record Entry(string? Name, string? ProfileKey, int Ms, bool Measured, int? AgeSeconds);

    public const int MaxEntries = 200;

    /// <summary>Reads the <c>p2p</c> list of a reply, keeping only clean entries. Unsupported when the field is missing or not a list.</summary>
    public static P2pListAnswer FromReply(System.Text.Json.Nodes.JsonNode? j)
    {
        if (j is not System.Text.Json.Nodes.JsonObject o || o["p2p"] is not System.Text.Json.Nodes.JsonArray arr)
            return new P2pListAnswer(false, Array.Empty<Entry>());
        var list = new List<Entry>();
        foreach (var n in arr.Take(MaxEntries))
        {
            if (n is not System.Text.Json.Nodes.JsonObject e) continue;
            if (!(e["ms"] is System.Text.Json.Nodes.JsonValue mv && mv.TryGetValue<double>(out var ms) && double.IsFinite(ms) && ms is >= 0 and <= 5000)) continue;
            var measured = e["measured"] is System.Text.Json.Nodes.JsonValue bv && bv.TryGetValue<bool>(out var b) && b;
            int? age = e["ageSeconds"] is System.Text.Json.Nodes.JsonValue av && av.TryGetValue<double>(out var a) && double.IsFinite(a) && a is >= 0 and <= 86400
                ? (int)Math.Round(a) : null;
            var name = PlayerListClient.CleanName((e["name"] as System.Text.Json.Nodes.JsonValue)?.TryGetValue<string>(out var s) == true ? s : null);
            var key = Core.Stats.PlayerProfiles.CleanKey((e["profileKey"] as System.Text.Json.Nodes.JsonValue)?.TryGetValue<string>(out var k) == true ? k : null);
            if (name is null && key is null) continue;
            list.Add(new Entry(name, key, (int)Math.Round(ms), measured, measured ? age : null));
        }
        return new P2pListAnswer(true, list);
    }
}

/// <summary>
/// [2026-12-20 players list P2P ping] Puts the viewer's P2P ping on each Players list row (<see cref="PlayerRow.P2pMs"/>).
/// A measured sample from any of this Client's cards on that server wins (the lowest when several cards have one); otherwise the
/// server's estimate; otherwise, when the server sent no p2p list at all (older matchmaker), an estimate made here from this
/// Client's own ping to the server and the row's. This Client's own cards never get a P2P ping.
/// </summary>
public static class PlayerListP2p
{
    private static bool Same(P2pListAnswer.Entry e, PlayerRow r, IReadOnlyDictionary<string, int> nameCounts)
    {
        if (!string.IsNullOrEmpty(r.ProfileKey) && !string.IsNullOrEmpty(e.ProfileKey)) return r.ProfileKey == e.ProfileKey;
        return r.Name is { } n && n == e.Name && nameCounts.TryGetValue(n, out var c) && c == 1;
    }

    private static bool IsOwn(PlayerRow r, ISet<string> ownKeys, ISet<string> ownNames) =>
        !string.IsNullOrEmpty(r.ProfileKey) ? ownKeys.Contains(r.ProfileKey) : r.Name is { } n && ownNames.Contains(n);

    /// <param name="answers">One answer per active card of this Client on that server (null = the server couldn't be asked).</param>
    /// <param name="ownServerRtt">This Client's own ping to that server in ms, for the estimate against an older matchmaker.</param>
    public static IReadOnlyList<PlayerRow> Apply(IReadOnlyList<PlayerRow> rows, IReadOnlyList<P2pListAnswer?> answers,
        ISet<string> ownKeys, ISet<string> ownNames, int? ownServerRtt = null)
    {
        if (rows.Count == 0) return rows;
        var good = answers.Where(a => a is not null).Select(a => a!).ToList();
        var supported = good.Any(a => a.Supported);
        var nameCounts = rows.Where(r => r.Name is not null).GroupBy(r => r.Name!).ToDictionary(g => g.Key, g => g.Count());
        var result = new List<PlayerRow>(rows.Count);
        foreach (var r in rows)
        {
            if (IsOwn(r, ownKeys, ownNames)) { result.Add(r); continue; }
            P2pListAnswer.Entry? best = null;
            if (supported)
                foreach (var e in good.Where(a => a.Supported).SelectMany(a => a.Entries).Where(e => Same(e, r, nameCounts)))
                    if (best is null || (e.Measured && !best.Measured) || (e.Measured == best.Measured && e.Ms < best.Ms)) best = e;
            if (best is not null) { result.Add(r with { P2pMs = best.Ms, P2pMeasured = best.Measured, P2pAgeSeconds = best.AgeSeconds }); continue; }
            // older matchmaker (no p2p list): estimate here, the same sum the server uses for two players on one server
            if (!supported && ownServerRtt is int own && r.RttMs is int other && own > 0 && other > 0)
            {
                result.Add(r with { P2pMs = Math.Min(5000, own + other), P2pMeasured = false });
                continue;
            }
            result.Add(r);
        }
        return result;
    }
}

public sealed partial record PlayerRow
{
    /// <summary>[2026-12-20 players list P2P ping] The cab-to-cab ping in ms between this Client and this player (null = not known).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? P2pMs { get; init; }
    /// <summary>[2026-12-20 players list P2P ping] True: <see cref="P2pMs"/> was measured between the two cabs. False: estimated.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? P2pMeasured { get; init; }
    /// <summary>[2026-12-20 players list P2P ping] Seconds since the measured sample (null = not said, or estimated).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? P2pAgeSeconds { get; init; }
}
