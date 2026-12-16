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
    DateTimeOffset Since,
    bool InCustomRoom = false);

/// <summary>
/// What the Client shows in Discord. Only a state line, cab counts, the mode, and the server region.
/// </summary>
public static class PresenceText
{
    public enum Phase
    {
        Idle, Running, AtCab, Searching, InMatch,
        Menu, Training, Practice, Cpu, Local, Stage, Tournament, Results,
    }

    public const int MaxField = 40;

    /// <summary>Discord activity for a snapshot. <c>details</c> is the first line, <c>state</c> the second.</summary>
    public static JsonObject Activity(PresenceSnapshot s)
    {
        var mode = CleanMode(s.Mode);
        var region = CleanPublic(s.Region);
        var details = Details(s);
        var parts = new List<string>();
        // The first line already names the mode (Training, Practice, CPU match, …). Don't repeat it.
        if (mode is not null && !details.Contains(mode, StringComparison.Ordinal)) parts.Add(mode);
        if (s.CabsRunning > 1 && s.Phase is not (Phase.Idle or Phase.Running))
            parts.Add(CabCount(s.CabsRunning));
        if (s.Searching > 0 && s.InMatch > 0)
            parts.Add(QueueMatchParts(s.Searching, s.InMatch));
        if (region is not null) parts.Add(region);
        else if (s.Phase is Phase.Idle or Phase.Running || parts.Count == 0)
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

    /// <summary>First Discord line. Only states this Client can actually tell apart.</summary>
    public static string Details(PresenceSnapshot s) => s.Phase switch
    {
        Phase.InMatch => s.InCustomRoom ? "In a custom room match" : "In a match",
        Phase.Searching => s.InCustomRoom ? "Searching in a custom room" : "Searching for a match",
        Phase.Results => "Viewing results",
        Phase.Menu => "Main menu",
        Phase.Training => "Training",
        Phase.Practice => "Practice",
        Phase.Cpu => "CPU match",
        Phase.Local => "Local versus",
        Phase.Stage => "Stage",
        Phase.Tournament => "Tournament",
        Phase.AtCab => "At the cab",
        Phase.Running => CabCount(Math.Max(0, s.CabsRunning)) + " running",
        _ => "Idle",
    };

    /// <summary>World names the player list already treats as a custom room.</summary>
    public static bool IsCustomRoomMode(string? mode)
    {
        var t = (mode ?? "").Trim().ToLowerInvariant();
        return t is "tag-solo" or "tag-team" or "tag-mixed" or "tag-solo-def" or "tag-team-def" or "tag-mixed-def";
    }

    /// <summary>
    /// A fresh hook phase (2–4 battle, 5–7 results) and a live custom-room mode, when this Client has them.
    /// Idle (no cab running) is left alone. Anything else is unchanged.
    /// </summary>
    public static PresenceSnapshot ApplyLive(PresenceSnapshot s, bool inCustomRoom, int? hookPhase)
    {
        var phase = s.Phase;
        if (phase is not Phase.Idle)
        {
            if (hookPhase is >= 5 and <= 7) phase = Phase.Results;
            else if (hookPhase is >= 2 and <= 4) phase = Phase.InMatch;
        }
        var custom = inCustomRoom && phase is Phase.Searching or Phase.InMatch;
        return phase == s.Phase && custom == s.InCustomRoom ? s : s with { Phase = phase, InCustomRoom = custom };
    }

    /// <summary>The Discord phase for a GameService activity kind, when that kind says what the cab is doing. Null = no change.</summary>
    public static Phase? DoingOf(string? kind) => kind switch
    {
        "card_in" or "online_result" => Phase.Menu,
        "training_result" => Phase.Training,
        "practice_result" => Phase.Practice,
        "cpu_result" => Phase.Cpu,
        "local_result" => Phase.Local,
        "stage_result" => Phase.Stage,
        "tournament_result" => Phase.Tournament,
        _ => null,
    };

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
            "local" or "local-result" => "Local versus",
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
    private PresenceText.Phase? _doing;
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
        if (PresenceText.DoingOf(kind) is { } doing) _doing = doing;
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
        else if (cardsIn > 0) phase = _doing ?? PresenceText.Phase.AtCab;
        else if (cabsRunning > 0) phase = PresenceText.Phase.Running;
        else
        {
            phase = PresenceText.Phase.Idle;
            _mode = null;
            _doing = null;
        }

        if (phase != _phase || _phaseSince == DateTimeOffset.UnixEpoch)
        {
            _phase = phase;
            _phaseSince = now;
        }

        return new PresenceSnapshot(phase, cabsRunning, searching, inMatch, _mode, PresenceText.CleanPublic(region), online, _phaseSince);
    }
}
