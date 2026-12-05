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

    public sealed record Totals(int Online, int InMix, int InClass, int? ClassPartner, int Searching, int InMatch, int Answered);

    public static bool IsMix(string? mode) =>
        string.Equals(mode, "mix-match", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mode, "free-mixed", StringComparison.OrdinalIgnoreCase);

    public static bool IsClass(string? mode) =>
        mode is { Length: > 0 } && mode.StartsWith("class-", StringComparison.OrdinalIgnoreCase);

    /// <summary>In-game Find a partner / partner recruit in Class match (matchmaker world 22).</summary>
    public static bool IsClassPartner(string? mode) =>
        string.Equals(mode, "recruit-ranked", StringComparison.OrdinalIgnoreCase);

    /// <summary>One searching player: increment searching, and Mix or Class when the mode matches.</summary>
    public static void CountSearching(string? state, string? mode, ref int inMix, ref int inClass, ref int searching)
    {
        if (!string.Equals(state, "searching", StringComparison.OrdinalIgnoreCase)) return;
        searching++;
        if (IsMix(mode)) inMix++;
        else if (IsClass(mode)) inClass++;
    }

    /// <summary>One searching Class partner-recruit player (player-list fallback when /status lacks the field).</summary>
    public static void CountClassPartner(string? state, string? mode, ref int classPartner)
    {
        if (!string.Equals(state, "searching", StringComparison.OrdinalIgnoreCase)) return;
        if (IsClassPartner(mode)) classPartner++;
    }

    public static Totals From(IEnumerable<(MatchmakerStatus Status, IReadOnlyList<PlayerRow>? Players)> rows)
    {
        var online = 0;
        var inMix = 0;
        var inClass = 0;
        var classPartner = 0;
        var classPartnerKnown = false;
        var searching = 0;
        var inMatch = 0;
        var answered = 0;
        foreach (var (status, players) in rows)
        {
            if (status.State != MatchState.Online) continue;
            answered++;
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
            foreach (var p in players) CountSearching(p.State, p.Mode, ref inMix, ref inClass, ref searching);
        }
        return new Totals(online, inMix, inClass, classPartnerKnown ? classPartner : null, searching, inMatch, answered);
    }
}
