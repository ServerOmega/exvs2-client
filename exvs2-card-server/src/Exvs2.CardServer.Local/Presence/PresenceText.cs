using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Exvs2.CardServer.Local.Presence;

/// <summary>
/// A public-only snapshot of what this PC is doing, for Discord Rich Presence. Never IPs, serials, card or pilot ids,
/// room codes, secrets, or other players' names.
/// </summary>
public sealed record PresenceSnapshot(
    PresenceText.Phase Phase,
    int CabsRunning,
    int Searching,
    int InMatch,
    string? Mode,
    string? Region,
    bool Online,
    DateTimeOffset Since);

/// <summary>
/// What the Client shows in Discord. Only a state line, cab counts, the mode, and the server region.
/// </summary>
public static class PresenceText
{
    public enum Phase { Idle, Running, AtCab, Searching, InMatch }

    public const int MaxField = 40;

    /// <summary>Discord activity for a snapshot. <c>details</c> is the first line, <c>state</c> the second.</summary>
    public static JsonObject Activity(PresenceSnapshot s)
    {
        var mode = CleanMode(s.Mode);
        var region = CleanPublic(s.Region);
        var details = s.Phase switch
        {
            Phase.InMatch => "In a match",
            Phase.Searching => "Searching for a match",
            Phase.AtCab => "At the cab",
            Phase.Running => CabCount(Math.Max(0, s.CabsRunning)) + " running",
            _ => "Idle",
        };
        var parts = new List<string>();
        if (mode is not null) parts.Add(mode);
        if (s.CabsRunning > 1 && s.Phase is Phase.AtCab or Phase.Searching or Phase.InMatch)
            parts.Add(CabCount(s.CabsRunning));
        if (s.Searching > 0 && s.InMatch > 0)
            parts.Add(QueueMatchParts(s.Searching, s.InMatch));
        if (region is not null) parts.Add(region);
        else if (s.Phase is Phase.Idle or Phase.Running) parts.Add(s.Online ? "Online" : "Offline");
        if (parts.Count == 0 && s.Phase is Phase.AtCab or Phase.Searching or Phase.InMatch)
            parts.Add(s.Online ? "Online" : "Offline");
        return new JsonObject
        {
            ["details"] = details,
            ["state"] = string.Join(" · ", parts),
            ["timestamps"] = new JsonObject { ["start"] = s.Since.ToUnixTimeSeconds() },
            ["assets"] = new JsonObject { ["large_text"] = "EXVS2 IB" },
        };
    }

    /// <summary>Back-compat for simple Idle / At the cab / Searching / In a match lines.</summary>
    public static JsonObject Activity(Phase phase, string? mode, DateTimeOffset since, bool online) =>
        Activity(new PresenceSnapshot(phase, phase is Phase.Idle ? 0 : 1, phase is Phase.Searching ? 1 : 0, phase is Phase.InMatch ? 1 : 0, mode, null, online, since));

    public static string CabCount(int n) => n == 1 ? "1 cab" : $"{Math.Max(0, n)} cabs";

    public static string QueueMatchParts(int searching, int inMatch)
    {
        var bits = new List<string>();
        if (searching > 0) bits.Add(searching == 1 ? "1 in queue" : $"{searching} in queue");
        if (inMatch > 0) bits.Add(inMatch == 1 ? "1 in match" : $"{inMatch} in match");
        return string.Join(", ", bits);
    }

    /// <summary>Known public mode labels (class, practice, free, …). Anything else is dropped.</summary>
    public static string? CleanMode(string? raw)
    {
        var t = (raw ?? "").Trim().ToLowerInvariant().Replace('_', '-');
        return t switch
        {
            "class" or "class-solo" or "classsolo" or "class-result" => "Class",
            "class-team" or "classteam" => "Class team",
            "practice" or "practice-result" => "Practice",
            "free" or "free-result" => "Free",
            "fes" or "fes-result" => "Fes",
            "shuffle" or "shuffle-result" => "Shuffle",
            "cpu" or "cpu-result" => "CPU",
            "training" or "training-result" => "Training",
            "tournament" or "tournament-result" => "Tournament",
            "stage" or "stage-result" => "Stage",
            "private" or "private-result" => "Private",
            "local" or "local-result" => "Local",
            _ => null,
        };
    }

    /// <summary>Mode from a GameService activity kind (<c>practice_result</c>, <c>mode:class-solo</c>, …).</summary>
    public static string? ModeFromActivity(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return null;
        if (kind.StartsWith("mode:", StringComparison.OrdinalIgnoreCase)) return CleanMode(kind[5..]);
        if (kind.EndsWith("_result", StringComparison.OrdinalIgnoreCase))
            return CleanMode(kind[..^"_result".Length]);
        return CleanMode(kind);
    }

    /// <summary>
    /// Drops anything that looks private (IPs, URLs, host:port, long digit strings, emails). Safe labels such as
    /// "North America" or "West" are kept, trimmed to <see cref="MaxField"/> characters.
    /// </summary>
    public static string? CleanPublic(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.Length > MaxField) s = s[..MaxField].Trim();
        if (s.Length == 0 || LooksPrivate(s)) return null;
        return s;
    }

    public static bool LooksPrivate(string s)
    {
        if (s.Contains("://", StringComparison.Ordinal) || s.Contains('@')) return true;
        if (Ipv4().IsMatch(s) || s.Contains(':')) return true;
        if (LongDigits().IsMatch(s)) return true;
        return false;
    }

    private static readonly Regex Ipv4Rx = new(@"\b\d{1,3}(?:\.\d{1,3}){3}\b", RegexOptions.CultureInvariant);
    private static readonly Regex LongDigitsRx = new(@"\d{6,}", RegexOptions.CultureInvariant);
    private static Regex Ipv4() => Ipv4Rx;
    private static Regex LongDigits() => LongDigitsRx;
}

/// <summary>
/// Best-effort phase from cab counts and this PC's own search / result events. A card that has been searching and then
/// stops searching, with no result yet, is treated as in a match (held up to <see cref="MatchHold"/>).
/// </summary>
public sealed class PresenceSession
{
    public static readonly TimeSpan MatchHold = TimeSpan.FromMinutes(12);

    private bool _sawSearch;
    private DateTimeOffset? _matchSince;
    private string? _mode;
    private PresenceText.Phase _phase = PresenceText.Phase.Idle;
    private DateTimeOffset _phaseSince = DateTimeOffset.UnixEpoch;

    public string? Mode => _mode;

    public void NoteMode(string? mode)
    {
        if (PresenceText.CleanMode(mode) is { } m) _mode = m;
    }

    public void NoteActivity(string kind, DateTimeOffset at)
    {
        if (PresenceText.ModeFromActivity(kind) is { } m) _mode = m;
        if (kind.EndsWith("_result", StringComparison.OrdinalIgnoreCase) && !kind.StartsWith("mode:", StringComparison.OrdinalIgnoreCase))
        {
            _sawSearch = false;
            _matchSince = null;
        }
    }

    public PresenceSnapshot Build(int cabsRunning, int cardsIn, int searching, string? region, bool online, DateTimeOffset now)
    {
        cabsRunning = Math.Max(0, cabsRunning);
        cardsIn = Math.Max(0, cardsIn);
        searching = Math.Max(0, searching);
        if (searching > 0)
        {
            _sawSearch = true;
            _matchSince = null;
        }
        else if (_sawSearch && cardsIn > 0 && (_matchSince is null || now - _matchSince < MatchHold))
        {
            // Just stopped searching, still at a cab, no result since: treat as in a match.
            _matchSince ??= now;
            if (now - _matchSince > MatchHold)
            {
                _sawSearch = false;
                _matchSince = null;
            }
        }
        else
        {
            _sawSearch = false;
            _matchSince = null;
        }

        PresenceText.Phase phase;
        int inMatch = 0;
        if (searching > 0) phase = PresenceText.Phase.Searching;
        else if (_matchSince is not null)
        {
            phase = PresenceText.Phase.InMatch;
            inMatch = Math.Max(1, cardsIn);
        }
        else if (cardsIn > 0) phase = PresenceText.Phase.AtCab;
        else if (cabsRunning > 0) phase = PresenceText.Phase.Running;
        else
        {
            phase = PresenceText.Phase.Idle;
            _mode = null;
        }

        if (phase != _phase || _phaseSince == DateTimeOffset.UnixEpoch)
        {
            _phase = phase;
            _phaseSince = now;
        }

        return new PresenceSnapshot(phase, cabsRunning, searching, inMatch, _mode, PresenceText.CleanPublic(region), online, _phaseSince);
    }
}
