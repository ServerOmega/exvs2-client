using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-24] Shared player-counter totals for the Players page and the Status page.
/// Online and in-match come from each listed matchmaker's public /status; Mix / Class / searching come from
/// that server's public player list (searching + its mode). Class partner search uses /status
/// <c>searchingClassPartner</c> when present, otherwise the player list mode <c>recruit-ranked</c>.
/// Menus and practice are not counted. In-store Find a partner (local LM / LGEntryPrepare) is not included.
/// </summary>
public static class ServerBrowserSummary
{
    public const int CacheSeconds = 5;

    /// <param name="InOneOnOne">Humans searching the 1-on-1 event.</param>
    /// <param name="Listed">Servers whose player list was read (0 = the per-mode counts are unknown, so nothing is shown for them).</param>
    /// <param name="InCustom">[2026-12-08 presence] Players in custom rooms; null when no listed server reports it (older servers).</param>
    /// <param name="AtMenu">[2026-12-08 presence] Players at the main menu; null when no listed server reports it.</param>
    public sealed record Totals(int Online, int InMix, int InClass, int? ClassPartner, int Searching, int InMatch, int Answered, int InOneOnOne = 0, int Listed = 0,
        int? InCustom = null, int? AtMenu = null);

    public static bool IsMix(string? mode) =>
        string.Equals(mode, "mix-match", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mode, "free-mixed", StringComparison.OrdinalIgnoreCase);

    public static bool IsClass(string? mode) =>
        mode is { Length: > 0 } && mode.StartsWith("class-", StringComparison.OrdinalIgnoreCase);

    /// <summary>The 1-on-1 event (matchmaker world "fes-1on1"): 2 humans make a match.</summary>
    public static bool IsOneOnOne(string? mode) =>
        string.Equals(mode, "fes-1on1", StringComparison.OrdinalIgnoreCase);

    /// <summary>Humans needed to start a match in each mode that has a searching line.</summary>
    public const int MixNeeded = 4, ClassNeeded = 4, OneOnOneNeeded = 2;

    /// <summary>In-game Find a partner / partner recruit in Class match (matchmaker world 22).</summary>
    public static bool IsClassPartner(string? mode) =>
        string.Equals(mode, "recruit-ranked", StringComparison.OrdinalIgnoreCase);

    /// <summary>One searching player: increment searching, and Mix or Class when the mode matches.</summary>
    public static void CountSearching(string? state, string? mode, ref int inMix, ref int inClass, ref int searching)
    {
        int none = 0;
        CountSearching(state, mode, ref inMix, ref inClass, ref none, ref searching);
    }

    /// <summary>Same, also counting the 1-on-1 event. Each row is one human, so a paired team is two.</summary>
    public static void CountSearching(string? state, string? mode, ref int inMix, ref int inClass, ref int inOneOnOne, ref int searching)
    {
        if (!string.Equals(state, "searching", StringComparison.OrdinalIgnoreCase)) return;
        searching++;
        if (IsMix(mode)) inMix++;
        else if (IsClass(mode)) inClass++;
        else if (IsOneOnOne(mode)) inOneOnOne++;
    }

    /// <summary>One searching Class partner-recruit player (player-list fallback when /status lacks the field).</summary>
    public static void CountClassPartner(string? state, string? mode, ref int classPartner)
    {
        if (!string.Equals(state, "searching", StringComparison.OrdinalIgnoreCase)) return;
        if (IsClassPartner(mode)) classPartner++;
    }

    public static Totals From(IEnumerable<(MatchmakerStatus Status, IReadOnlyList<PlayerRow>? Players)> rows) =>
        From(rows.Select(r => (r.Status, r.Players, (int?)null, (int?)null)));

    /// <summary>[2026-12-08 presence] Same, with each server's own custom-room and main-menu counts (null = it doesn't report them).</summary>
    public static Totals From(IEnumerable<(MatchmakerStatus Status, IReadOnlyList<PlayerRow>? Players, int? InCustom, int? AtMenu)> rows)
    {
        int? custom = null, menu = null;
        var online = 0;
        var inMix = 0;
        var inClass = 0;
        var classPartner = 0;
        var classPartnerKnown = false;
        var searching = 0;
        var inMatch = 0;
        var answered = 0;
        var inOneOnOne = 0;
        var listed = 0;
        foreach (var (status, players, inCustomHere, atMenuHere) in rows)
        {
            if (status.State != MatchState.Online) continue;
            answered++;
            if (inCustomHere is int ic) custom = (custom ?? 0) + ic;
            if (atMenuHere is int am) menu = (menu ?? 0) + am;
            online += status.Online ?? 0;
            inMatch += status.InMatch ?? 0;
            if (status.SearchingClassPartner is int n)
            {
                classPartner += Math.Max(0, n);
                classPartnerKnown = true;
            }
            else if (players is not null)
            {
                foreach (var p in players) CountClassPartner(p.State, p.Mode, ref classPartner);
                classPartnerKnown = true;
            }
            if (players is null) continue;
            listed++;
            foreach (var p in players) CountSearching(p.State, p.Mode, ref inMix, ref inClass, ref inOneOnOne, ref searching);
        }
        return new Totals(online, inMix, inClass, classPartnerKnown ? classPartner : null, searching, inMatch, answered, inOneOnOne, listed, custom, menu);
    }

    /// <summary>
    /// [2026-12-07] The plain lines for Home: "3 of 4 players searching Mix Match". Empty when the counts are unknown (no player
    /// list was read), so the page shows nothing and never an error. A mode is listed when someone is searching it; the 1-on-1
    /// event is also listed while it is today's event (<paramref name="oneOnOneActive"/>) and others are searching. Counts stop
    /// at the number that starts a match. With no one searching anywhere: one line saying so.
    /// </summary>
    public static IReadOnlyList<string> SearchingLines(Totals t, bool oneOnOneActive)
    {
        if (t.Listed <= 0) return Array.Empty<string>();
        var lines = new List<string>();
        static string Line(int n, int need, string what) => $"{Math.Min(n, need)} of {need} players searching {what}";
        if (t.InMix > 0) lines.Add(Line(t.InMix, MixNeeded, "Mix Match"));
        if (t.InClass > 0) lines.Add(Line(t.InClass, ClassNeeded, "Class Match"));
        if (t.InOneOnOne > 0 || oneOnOneActive) lines.Add(Line(t.InOneOnOne, OneOnOneNeeded, "the 1-on-1 event"));
        if (t.InMix + t.InClass + t.InOneOnOne == 0) return new[] { "No players are searching right now" };
        return lines;
    }
}
