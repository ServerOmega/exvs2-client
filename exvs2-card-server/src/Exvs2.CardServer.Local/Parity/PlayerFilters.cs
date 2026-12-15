namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-15 player list filter note] The matchmaker's per-viewer answer to POST {base}/tag/players/filtered (tag secret): the listed
/// players that one card of this Client can't be matched with because of THEIR connection filters. Names and profile keys, as the public
/// list already shows them, and nothing about the filters (the public list never carries filters). Null answer = not available: an older
/// matchmaker, one that doesn't use the connection filter, or an error, and then no note shows.
/// </summary>
public sealed record FilterAnswer(IReadOnlyList<FilterAnswer.Entry> Blocked)
{
    public sealed record Entry(string? Name, string? ProfileKey);

    public const int MaxEntries = 200;

    /// <summary>Only the known fields of the reply, cleaned. Null when the reply says the filter is off here, or isn't an answer.</summary>
    public static FilterAnswer? FromReply(System.Text.Json.Nodes.JsonNode? j)
    {
        if (j is not System.Text.Json.Nodes.JsonObject o) return null;
        if (!(o["enabled"] is System.Text.Json.Nodes.JsonValue ev && ev.TryGetValue<bool>(out var on) && on)) return null;
        if (o["blocked"] is not System.Text.Json.Nodes.JsonArray arr) return null;
        var list = new List<Entry>();
        foreach (var n in arr.Take(MaxEntries))
        {
            if (n is not System.Text.Json.Nodes.JsonObject e) continue;
            var name = PlayerListClient.CleanName((e["name"] as System.Text.Json.Nodes.JsonValue)?.TryGetValue<string>(out var s) == true ? s : null);
            var key = Core.Stats.PlayerProfiles.CleanKey((e["profileKey"] as System.Text.Json.Nodes.JsonValue)?.TryGetValue<string>(out var k) == true ? k : null);
            if (name is not null || key is not null) list.Add(new Entry(name, key));
        }
        return new FilterAnswer(list);
    }

    /// <summary>A row is in the answer by its profile key when both have one, else by name when that name is on one row only.</summary>
    internal bool Covers(PlayerRow r, IReadOnlyDictionary<string, int> nameCounts)
    {
        foreach (var b in Blocked)
        {
            if (!string.IsNullOrEmpty(r.ProfileKey) && !string.IsNullOrEmpty(b.ProfileKey)) { if (r.ProfileKey == b.ProfileKey) return true; continue; }
            if (r.Name is { } n && n == b.Name && nameCounts.TryGetValue(n, out var c) && c == 1) return true;
        }
        return false;
    }

    /// <summary>
    /// Marks each row this Client's players can't connect to because of the other player's filter. <paramref name="answers"/> holds one answer
    /// per active card of this Client on that server; a row counts only when every card is kept apart from it (one card that can still meet
    /// the player means the Client can), and a card without an answer means no note at all. Rows in a match or a custom room (filters don't
    /// apply there) and the Client's own cards (<paramref name="ownNames"/>) are left alone.
    /// </summary>
    public static IReadOnlyList<PlayerRow> Mark(IReadOnlyList<PlayerRow> rows, IReadOnlyList<FilterAnswer?> answers, ISet<string> ownNames)
    {
        if (answers.Count == 0 || rows.Count == 0 || answers.Any(a => a is null || a.Blocked.Count == 0)) return rows;
        var nameCounts = rows.Where(r => r.Name is not null).GroupBy(r => r.Name!).ToDictionary(g => g.Key, g => g.Count());
        var result = new List<PlayerRow>(rows.Count);
        foreach (var r in rows)
        {
            var blocked = r.State != "in_match" && r.Room is null && r.PrivateRoom is null && !(r.Name is { } n && ownNames.Contains(n))
                && answers.All(a => a!.Covers(r, nameCounts));
            result.Add(blocked ? r with { BlockedByFilter = true } : r);
        }
        return result;
    }
}
