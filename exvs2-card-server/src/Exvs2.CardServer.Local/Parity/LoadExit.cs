using System.Globalization;
using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-16 load exit] A game that closed while the match was loading, as opposed to a connection failure.
/// The only evidence this Client can see for its own cab is the hook's live file (phase 2 or 3 is the versus screen,
/// after matching and before the battle) together with the process exit. A clean exit code is the game quitting.
/// A non-zero code that is not a crash or a hang is the process ending. No exit code means the game stopped and
/// quit versus process-end is unknown. A crash, a hang, a cab the Client itself closed, a stale phase, or any
/// other phase (menus, battle, results) is not this signal.
/// <para>
/// The private hook already writes <c>phase</c> and <c>ts</c> in <c>xinput-hook-live.json</c>. It does not see
/// another player's process, so it has nothing more to send for this. Another player's quit or process end is
/// shown only when the matchmaker forwards a report that player's own Client posted:
/// </para>
/// <code>
/// POST {base}/tag/room/load-exit   (X-Tag-Secret)
///   { "roomId": 123, "pk": "16 hex", "kind": "quit" | "killed" | "closed" }
/// GET /tag/room/{pilotId}  on that seat:
///   "loadExit": "quit" | "killed" | "closed"
///   "loadExitCount": 3
/// </code>
/// <c>quit</c> is a normal process exit during phase 2 or 3. <c>killed</c> is a non-crash, non-hang exit during
/// that same phase. <c>closed</c> is the same phase when the exit code could not be read. The count, when the
/// server keeps one, is how many <c>quit</c> and <c>killed</c> reports it has accepted for that player lately.
/// <c>closed</c>, connection failures, and ordinary drops are not part of the count. Omit the count below 2.
/// The server must store only a kind a Client posted. It must not invent one from a lost connection.
/// </summary>
public static class LoadExit
{
    public const string Quit = "quit";
    public const string Killed = "killed";
    public const string Closed = "closed";
    /// <summary>A phase reading older than this, measured from the process exit, is too old to trust.</summary>
    public static readonly TimeSpan PhaseFresh = TimeSpan.FromSeconds(20);
    /// <summary>How long a local count of quit / process-end events is kept.</summary>
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromHours(6);

    public static bool IsKind(string? kind) => kind is Quit or Killed or Closed;
    /// <summary>Quit and process-end count toward "again lately". An unreadable exit code does not.</summary>
    public static bool Counts(string? kind) => kind is Quit or Killed;

    /// <summary>
    /// The kind this exit supports, or null when the evidence is not a quit or a process end during loading.
    /// <paramref name="crashCode"/> set (a crash or a hang record) is never a quit or a process end.
    /// </summary>
    public static string? Kind(int? phase, DateTimeOffset? phaseAt, DateTimeOffset exitedAt, int? exitCode, uint? crashCode, bool closedByClient)
    {
        if (closedByClient || phase is not (2 or 3)) return null;
        return ExitKind(phaseAt, exitedAt, exitCode, crashCode, closedByClient);
    }

    /// <summary>
    /// [2026-12-16] A cab that closes while it is still connecting to a formed room, before the loading screen (the hook's
    /// phase 0 is searching; -1 is written once its search ends or the phase can't be read). Counted as a quit during
    /// loading only when the Client knows this cab was in a live room whose battle had not started
    /// (<paramref name="connectingInFormedRoom"/>). Plain searching with no formed room is not counted. Same kinds and
    /// the same crash, hang, Client-stop and freshness rules as <see cref="Kind"/>.
    /// </summary>
    public static string? ConnectingKind(int? phase, DateTimeOffset? phaseAt, DateTimeOffset exitedAt, int? exitCode, uint? crashCode, bool closedByClient, bool connectingInFormedRoom)
    {
        if (!connectingInFormedRoom || phase is not (0 or -1)) return null;
        return ExitKind(phaseAt, exitedAt, exitCode, crashCode, closedByClient);
    }

    /// <summary>The kind an exit supports from its exit code, or null for a crash, a hang, a Client stop or a stale phase reading.</summary>
    private static string? ExitKind(DateTimeOffset? phaseAt, DateTimeOffset exitedAt, int? exitCode, uint? crashCode, bool closedByClient)
    {
        if (closedByClient || phaseAt is not { } at) return null;
        if (exitedAt - at > PhaseFresh || at - exitedAt > TimeSpan.FromSeconds(5)) return null;
        if (crashCode is not null) return null;
        if (exitCode is { } code && unchecked((uint)code) >= 0xC0000000u) return null;
        if (exitCode is 0) return Quit;
        return exitCode is null ? Closed : Killed;
    }

    public static string? ParseKind(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var kind = raw.Trim().ToLowerInvariant();
        return IsKind(kind) ? kind : null;
    }

    /// <summary>A server repeat count. Below 2 is not a repeat. Above 99 is ignored.</summary>
    public static int? ParseCount(JsonNode? n)
    {
        if (n is not JsonValue v || !int.TryParse(v.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return null;
        return i is >= 2 and <= 99 ? i : null;
    }
}
