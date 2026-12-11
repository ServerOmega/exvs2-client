namespace Exvs2.CardServer.Core.Stats;

/// <summary>
/// [2026-12-08 profile] The numbers the player profile shows beyond the plain counters: overall record, current streak,
/// class rate history, your record against and with another player, and a player's most frequent teammate. Pure
/// functions over results the Client already holds; nothing is estimated or filled in.
/// </summary>
public static class ProfileStats
{
    public sealed record Record(long Wins, long Losses)
    {
        public long Battles => Wins + Losses;
        public double WinRate => Battles == 0 ? 0 : Math.Round(100.0 * Wins / Battles, 1);
    }

    /// <summary>Wins and losses over the modes a shared profile carries (practice, stage and training results are not part of it).</summary>
    public static Record Overall(IEnumerable<ProfileMode> modes)
    {
        long w = 0, l = 0;
        foreach (var m in modes)
            if (PlayerProfiles.SharedModes.Contains(m.Mode)) { w += Math.Max(0, m.Wins); l += Math.Max(0, m.Losses); }
        return new Record(w, l);
    }

    /// <summary>The run of equal results at the start of a newest-first list (true = win). Null for an empty list.</summary>
    public static ProfileStreak? Streak(IEnumerable<bool> newestFirst)
    {
        bool? first = null;
        var n = 0;
        foreach (var win in newestFirst)
        {
            first ??= win;
            if (win != first) break;
            n++;
        }
        return first is { } f && n > 0 ? new ProfileStreak(f, n) : null;
    }

    /// <summary>
    /// The class rate after each class match on one board ("class-solo" or "class-team"), oldest first, at most
    /// <paramref name="max"/> of the latest. Fewer than 3 points is not a history: it comes back empty.
    /// </summary>
    public static IReadOnlyList<double> RateSeries(IEnumerable<(string Mode, DateTimeOffset At, float? Rate)> rows, string board, int max)
    {
        var pts = rows.Where(r => r.Mode == board && r.Rate is { } v && float.IsFinite(v) && v >= 0)
            .OrderBy(r => r.At).Select(r => Math.Round((double)r.Rate!.Value, 1)).ToList();
        if (pts.Count < 3) return Array.Empty<double>();
        return pts.Skip(Math.Max(0, pts.Count - max)).ToList();
    }

    /// <summary>One of the viewer's matches, reduced to what "you versus them" needs.</summary>
    public readonly record struct VsRow(bool Win, bool TeammateIsThem, bool FoeIsThem);

    public sealed record Versus(Record Against, Record Together)
    {
        public bool Any => Against.Battles > 0 || Together.Battles > 0;
    }

    /// <summary>The viewer's record against the other player (they were an opponent) and with them (they were the teammate).</summary>
    public static Versus VersusOf(IEnumerable<VsRow> rows)
    {
        long aw = 0, al = 0, tw = 0, tl = 0;
        foreach (var r in rows)
        {
            if (r.FoeIsThem) { if (r.Win) aw++; else al++; }
            else if (r.TeammateIsThem) { if (r.Win) tw++; else tl++; }
        }
        return new Versus(new Record(aw, al), new Record(tw, tl));
    }

    /// <summary>
    /// The teammate seen most often (at least <paramref name="minMatches"/> times; ties go to the one with more wins, then the
    /// earlier name). A CPU or an unnamed seat never counts. Players are told apart by key when there is one, else by name.
    /// </summary>
    public static ProfilePartner? FrequentPartner(IEnumerable<(string? Key, string? Name, bool Win)> mates, int minMatches = 2)
    {
        var groups = new Dictionary<string, (string? Key, string Name, int N, int W)>(StringComparer.Ordinal);
        foreach (var (key, name, win) in mates)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var id = !string.IsNullOrEmpty(key) ? "k:" + key : "n:" + name;
            var found = groups.TryGetValue(id, out var g);
            groups[id] = (key ?? g.Key, found ? g.Name : name, g.N + 1, g.W + (win ? 1 : 0));
        }
        var ranked = groups.Values.Where(g => g.N >= minMatches)
            .OrderByDescending(g => g.N).ThenByDescending(g => g.W).ThenBy(g => g.Name, StringComparer.Ordinal).ToList();
        return ranked.Count == 0 ? null : new ProfilePartner(ranked[0].Name, ranked[0].N, ranked[0].W) { Key = ranked[0].Key };
    }
}
