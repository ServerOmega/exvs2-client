namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-08 cross-match links] What the Servers tab (and the Open rooms notice) say about which servers cross-match. The data
/// comes only from the player's own master list (<see cref="ClientMasterList.Row.CrossMatch"/>); names are the player's own saved
/// names first, the master's names otherwise. Nothing here is hardcoded: no server, address or location is named in code.
/// "Linked" = at least one other server in a connected group; "own" = the master says the server cross-matches with nothing;
/// no entry at all = unknown (older master, no master, list too old), and the page shows nothing.
/// </summary>
public static class CrossMatchView
{
    public const int Palette = 6;
    /// <summary>Link info older than this isn't shown (the master list refreshes every couple of minutes).</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    public sealed record Item(string State, int Group, IReadOnlyList<string> With, IReadOnlyList<string> WithKeys);

    /// <summary>Saved row id -> its link info. Rows the master doesn't list, or lists without link info, are left out.</summary>
    public static Dictionary<string, Item> Build(IEnumerable<ClientMasterList.Row>? masterRows, IEnumerable<ServerBook.Entry> saved)
    {
        var result = new Dictionary<string, Item>(StringComparer.Ordinal);
        if (masterRows is null) return result;
        var rows = masterRows.Where(r => r.MatchUrl.Length > 0).ToList();
        var byKey = new Dictionary<string, ClientMasterList.Row>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            byKey.TryAdd(ClientMasterList.MergeKey(r), r);
            if (r.HttpsUrl is { Length: > 0 } h) byKey.TryAdd(ServerBook.Key(h), r);
        }
        var entries = saved.ToList();
        var labelOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries) if (e.Label.Trim().Length > 0) labelOf.TryAdd(ServerBook.Key(e.MatchUrl), e.Label.Trim());

        string NameOf(string key) => labelOf.TryGetValue(key, out var l) ? l : byKey.TryGetValue(key, out var r) ? r.Name : "";

        // colors: one per group, in a fixed order (by group key), so the same group keeps its color from one refresh to the next
        var groups = rows.Where(r => r.CrossMatch is { GroupKey.Length: > 0 }).Select(r => r.CrossMatch!.GroupKey).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var e in entries)
        {
            if (!byKey.TryGetValue(ServerBook.Key(e.MatchUrl), out var row) || row.CrossMatch is not { } c) continue;
            var withKeys = c.WithKeys.Where(k => byKey.ContainsKey(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (c.GroupKey.Length == 0 && c.With.Count == 0) { result[e.Id] = new Item("own", -1, Array.Empty<string>(), Array.Empty<string>()); continue; }
            if (withKeys.Count == 0) continue;   // the master names links this list doesn't show: say nothing rather than something wrong
            var names = withKeys.Select(NameOf).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            var idx = groups.FindIndex(g => string.Equals(g, c.GroupKey, StringComparison.OrdinalIgnoreCase));
            result[e.Id] = new Item("linked", Math.Max(0, idx) % Palette, names, withKeys);
        }
        return result;
    }

    /// <summary>The Open rooms notice: how a room's server relates to the one the player is on. "active" and "linked" can join;
    /// "not-linked" can't (the server would refuse); "unknown" shows nothing and leaves the Join button as it was.</summary>
    public static string Relation(IReadOnlyDictionary<string, Item> items, IEnumerable<ServerBook.Entry> saved, string? activeUrl, string? roomServerId)
    {
        if (string.IsNullOrEmpty(roomServerId) || string.IsNullOrEmpty(activeUrl)) return "unknown";
        var all = saved.ToList();
        var room = all.FirstOrDefault(e => e.Id == roomServerId);
        if (room is null) return "unknown";
        var activeKey = ServerBook.Key(activeUrl);
        if (ServerBook.Key(room.MatchUrl) == activeKey) return "active";
        var active = all.FirstOrDefault(e => ServerBook.Key(e.MatchUrl) == activeKey);
        if (active is null || !items.TryGetValue(active.Id, out var a) || !items.ContainsKey(room.Id)) return "unknown";   // need both ends known
        return a.WithKeys.Contains(ServerBook.Key(room.MatchUrl), StringComparer.OrdinalIgnoreCase) ? "linked" : "not-linked";
    }
}
