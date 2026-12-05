using System.Globalization;
using System.Text;

namespace Exvs2.CardServer.Core.Play;

/// <summary>
/// [2026-11-24] Team-aware player search for Match history and Replays. Team queries must all match distinct seats
/// on the viewed card's (or signed-in player's) own team, in either order; opponent queries must all match distinct
/// seats on the other team, in either order. Empty queries are ignored; filled queries are ANDed. Names are
/// case-insensitive substrings (NFKC). A seat that is shown as "Pilot #N" (no stored name) also matches that label
/// and the number; hidden ids on a named seat are not searched.
/// The same rules live in wwwroot/matchfilter.js (matchTeams).
/// </summary>
public static class MatchTeamFilter
{
    /// <summary>One box pair (a player box and the Suit box under it). Suit 0 = any suit. A query with a name and a suit
    /// has to be ONE seat that has that name AND that suit.</summary>
    public readonly record struct Query(string? Name, bool Exact = false, uint Suit = 0)
    {
        public bool Filled => !string.IsNullOrWhiteSpace(Name) || Suit != 0;
    }
    public readonly record struct Player(string? Name, uint PilotId = 0, long CardId = 0, uint Suit = 0);

    public static string Norm(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        return s.Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();
    }

    /// <summary>The label the web UI shows for this seat (a name, or "Pilot #N" when that number is shown).</summary>
    public static string DisplayName(Player p)
    {
        if (!string.IsNullOrEmpty(p.Name)) return p.Name;
        if (p.PilotId != 0) return "Pilot #" + p.PilotId.ToString(CultureInfo.InvariantCulture);
        if (p.CardId != 0) return p.CardId.ToString(CultureInfo.InvariantCulture);
        return "";
    }

    public static bool RowFits(Query q, Player p)
    {
        if (q.Suit != 0 && p.Suit != q.Suit) return false;
        if (string.IsNullOrWhiteSpace(q.Name)) return true;
        var want = Norm(q.Name);
        var shown = Norm(DisplayName(p));
        if (q.Exact) return shown == want;
        if (shown.Contains(want, StringComparison.Ordinal)) return true;
        // the visible "Pilot #N" (or a shown card id) also matches the bare number
        if (string.IsNullOrEmpty(p.Name) && p.PilotId != 0)
        {
            var id = p.PilotId.ToString(CultureInfo.InvariantCulture);
            if (id.Contains(want, StringComparison.Ordinal) || Norm("Pilot #" + id).Contains(want, StringComparison.Ordinal)) return true;
        }
        if (string.IsNullOrEmpty(p.Name) && p.CardId != 0)
        {
            var id = p.CardId.ToString(CultureInfo.InvariantCulture);
            if (id.Contains(want, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Every filled query must match a different player (order does not matter). Backtracking.</summary>
    public static bool MatchPlayers(IReadOnlyList<Player> players, IReadOnlyList<Query> queries)
    {
        var want = (queries ?? Array.Empty<Query>()).Where(q => q.Filled).ToArray();
        if (want.Length == 0) return true;
        var ps = players ?? Array.Empty<Player>();
        if (want.Length > ps.Count) return false;
        var used = new bool[ps.Count];
        bool Go(int i)
        {
            if (i == want.Length) return true;
            for (var j = 0; j < ps.Count; j++)
            {
                if (used[j] || !RowFits(want[i], ps[j])) continue;
                used[j] = true;
                if (Go(i + 1)) return true;
                used[j] = false;
            }
            return false;
        }
        return Go(0);
    }

    public static bool MatchTeams(IReadOnlyList<Player> team, IReadOnlyList<Player> foes, IReadOnlyList<Query> teamQueries, IReadOnlyList<Query> foeQueries)
        => MatchPlayers(team, teamQueries) && MatchPlayers(foes, foeQueries);

    public readonly record struct Sides(IReadOnlyList<Player> Team, IReadOnlyList<Player> Foes, bool Either = false);
    public readonly record struct Suggestion(string Name, int Count);

    /// <summary>Normalized names already entered in other boxes (exact equality). <paramref name="skipTeam"/> /
    /// <paramref name="skipFoe"/> is the open box's index in that group (or -1).</summary>
    public static HashSet<string> TakenNames(IReadOnlyList<Query>? teamQueries, IReadOnlyList<Query>? foeQueries, int skipTeam = -1, int skipFoe = -1)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        void Add(IReadOnlyList<Query>? qs, int skip)
        {
            if (qs is null) return;
            for (var i = 0; i < qs.Count; i++)
            {
                if (i == skip) continue;
                var n = Norm(qs[i].Name);
                if (n.Length > 0) taken.Add(n);
            }
        }
        Add(teamQueries, skipTeam);
        Add(foeQueries, skipFoe);
        return taken;
    }

    /// <summary>Players on the matching side of every match that already fits the other boxes (this box is ignored).
    /// Names already in another box are omitted. Sorted by name.</summary>
    public static List<Suggestion> Suggest(IEnumerable<Sides> matches, IReadOnlyList<Query> teamQueries, IReadOnlyList<Query> foeQueries, bool forTeam, int skipInGroup)
    {
        var tq = forTeam ? Except(teamQueries, skipInGroup) : (teamQueries ?? Array.Empty<Query>());
        var fq = !forTeam ? Except(foeQueries, skipInGroup) : (foeQueries ?? Array.Empty<Query>());
        var taken = TakenNames(teamQueries, foeQueries, forTeam ? skipInGroup : -1, forTeam ? -1 : skipInGroup);
        var by = new Dictionary<string, Suggestion>(StringComparer.Ordinal);
        foreach (var m in matches ?? Array.Empty<Sides>())
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (m.Either)
            {
                if (MatchTeams(m.Team, m.Foes, tq, fq)) AddSide(forTeam ? m.Team : m.Foes, taken, seen, by);
                if (MatchTeams(m.Foes, m.Team, tq, fq)) AddSide(forTeam ? m.Foes : m.Team, taken, seen, by);
            }
            else if (MatchTeams(m.Team, m.Foes, tq, fq))
                AddSide(forTeam ? m.Team : m.Foes, taken, seen, by);
        }
        return by.Values.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>One entry of a box's menu: a player (Label = the name shown, SuitId 0) or a suit (SuitId, Label = its name).</summary>
    public readonly record struct Option(string Key, string Label, uint SuitId, int Count);

    /// <summary>
    /// [2026-11-28] The menu for one box (the player box, or the Suit box under it) of slot <paramref name="slot"/> in the
    /// team group (<paramref name="forTeam"/>) or the opponent group. A candidate is listed when the match still fits ALL
    /// boxes with that candidate put into this slot (so the slot's other half, the other boxes' picks and "different
    /// seat for every box" are all honoured). A player box lists players (names already in other boxes omitted); a suit
    /// box lists suits (the same suit may be picked in two boxes: it then needs two seats that played it, which the
    /// distinct-seat rule enforces, since mirror matches exist). Sorted by label.
    /// </summary>
    public static List<Option> SuggestBox(IEnumerable<Sides> matches, IReadOnlyList<Query> teamQueries, IReadOnlyList<Query> foeQueries, bool forTeam, int slot, bool suits, Func<uint, string>? suitLabel = null)
    {
        var tq = (teamQueries ?? Array.Empty<Query>()).ToArray();
        var fq = (foeQueries ?? Array.Empty<Query>()).ToArray();
        var group = forTeam ? tq : fq;
        var own = slot >= 0 && slot < group.Length ? group[slot] : default;
        var taken = TakenNames(teamQueries, foeQueries, forTeam ? slot : -1, forTeam ? -1 : slot);
        var by = new Dictionary<string, Option>(StringComparer.Ordinal);
        bool Fits(IReadOnlyList<Player> team, IReadOnlyList<Player> foes, Query repl)
        {
            var t = tq; var f = fq;
            if (forTeam) { t = (Query[])tq.Clone(); if (slot < t.Length) t[slot] = repl; }
            else { f = (Query[])fq.Clone(); if (slot < f.Length) f[slot] = repl; }
            return MatchTeams(team, foes, t, f);
        }
        void Side(IReadOnlyList<Player> team, IReadOnlyList<Player> foes)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in forTeam ? team : foes)
            {
                string key, label; uint sid = 0; Query repl;
                if (!suits)
                {
                    label = DisplayName(p);
                    if (string.IsNullOrEmpty(label) || label == "CPU") continue;
                    key = Norm(label);
                    if (key.Length == 0 || taken.Contains(key)) continue;
                    repl = new Query(label, true, own.Suit);
                }
                else
                {
                    if (p.Suit == 0) continue;
                    sid = p.Suit; key = sid.ToString(CultureInfo.InvariantCulture);
                    label = suitLabel?.Invoke(sid) ?? "MS #" + key;
                    repl = new Query(own.Name, own.Exact, sid);
                }
                if (!seen.Add(key) || !Fits(team, foes, repl)) continue;
                by[key] = by.TryGetValue(key, out var cur) ? cur with { Count = cur.Count + 1 } : new Option(key, label, sid, 1);
            }
        }
        foreach (var m in matches ?? Array.Empty<Sides>())
        {
            if (m.Either) { Side(m.Team, m.Foes); Side(m.Foes, m.Team); }
            else Side(m.Team, m.Foes);
        }
        return by.Values.OrderBy(o => o.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    static Query[] Except(IReadOnlyList<Query>? qs, int skip)
    {
        if (qs is null) return Array.Empty<Query>();
        return qs.Where((_, i) => i != skip).ToArray();
    }

    static void AddSide(IReadOnlyList<Player>? players, HashSet<string> taken, HashSet<string> seen, Dictionary<string, Suggestion> by)
    {
        if (players is null) return;
        foreach (var p in players)
        {
            var label = DisplayName(p);
            if (string.IsNullOrEmpty(label) || label == "CPU") continue;
            var k = Norm(label);
            if (k.Length == 0 || taken.Contains(k) || !seen.Add(k)) continue;
            if (by.TryGetValue(k, out var cur)) by[k] = cur with { Count = cur.Count + 1 };
            else by[k] = new Suggestion(label, 1);
        }
    }

    /// <summary>Local calendar day of <paramref name="at"/> as yyyy-MM-dd, same rule as matchfilter.js inDates(..., utc=false).</summary>
    public static string LocalDay(DateTimeOffset at)
        => at.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static bool InDates(DateTimeOffset at, string? from, string? to)
    {
        var k = LocalDay(at);
        if (!string.IsNullOrEmpty(from) && string.CompareOrdinal(k, from) < 0) return false;
        if (!string.IsNullOrEmpty(to) && string.CompareOrdinal(k, to) > 0) return false;
        return true;
    }
}
