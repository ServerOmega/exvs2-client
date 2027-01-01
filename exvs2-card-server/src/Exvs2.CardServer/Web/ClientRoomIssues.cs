using System.Net.NetworkInformation;
using System.Net.Sockets;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-11 room issues] What the hook of a cab here last said about the room it is in: its relay state (which peers it reached
/// directly, through the relay, or not yet) and the seats its FastRoomFail step could not hear. Kept after the room view is gone so
/// Current room can still say something useful, also when the matchmaker is older and sends no per-seat words. Local only: the
/// game folder never leaves this PC.
/// </summary>
public sealed record HookRoomMemo(DateTimeOffset At, string OwnSk, string Folder, HookRelayGrant.State? State,
    IReadOnlyList<HookRoomLog.Fail> Fails, bool? HasIpv6);

/// <summary>
/// [2026-12-11 room issues] The plain-English side of Current room's "who had trouble and why": per-seat pills and lines, the
/// banner, and the one-line hint for the player's own connection. One place for every sentence so the page only shows what it is given.
/// [2026-12-13 room disconnect v2] Accurate words: "Lost connection" (heard, then lost), "Couldn't connect" (never heard), "Left the room",
/// a neutral line for two players who couldn't connect to each other, "Your game couldn't connect to X" for what only a cab here saw, and
/// router advice only on the player's own seat when other players really couldn't reach it. Never an address, port number or id.
/// [2026-12-16] A connection lost during setup uses the same proven causes as "Couldn't connect" (no IPv6, the router didn't open the
/// game port, the router changed the game port). "Left the room" does not. The Current room page shows that one line after the match too.
/// </summary>
public static class ClientRoomIssues
{
    /// <summary>Tests: answers instead of looking at this PC's network adapters (true = has a global IPv6 address, null = unknown).</summary>
    public static Func<bool?>? Ipv6Override { get; set; }
    private static (DateTimeOffset At, bool? Has) _hostV6;

    /// <summary>A seat's word as pill (null = no pill), tooltip and one full sentence. <paramref name="Generic"/>: the sentence does not
    /// start with a player's name, so the banner may lower-case its first letter after "Match didn't start:".</summary>
    public sealed record SeatIssue(string Code, string? Pill, string Tip, string Line, bool Generic = false);

    private static readonly string[] Order =
    {
        RoomIssueWire.NoRelaySupport, RoomIssueWire.NoShowFetch, RoomIssueWire.NoShowRelay, RoomIssueWire.Dead,
        RoomIssueWire.Pair, RoomIssueWire.PortClosed, RoomIssueWire.PortRemapped,
    };

    /// <summary>The words about a seat in the order the page cares about, one primary first (router words last).</summary>
    public static List<string> Sorted(IEnumerable<string> codes) => Order.Where(codes.Contains).ToList();

    /// <summary>The primary issue of a seat as pill + tooltip + one line, or null when it has none. Pair and router words are never the
    /// primary issue (a pair is one line for both seats, router words are only advice for the player's own seat).
    /// <paramref name="name"/> is the shown name ("Hidden player" for a hidden one).</summary>
    public static SeatIssue? Describe(string name, bool you, IEnumerable<string> codes, string? deadKind, string? ownCause = null, bool noIpv6 = false)
    {
        var code = Sorted(codes).FirstOrDefault(c => !RoomIssueWire.IsPort(c) && c != RoomIssueWire.Pair);
        switch (code)
        {
            case null:
                return null;
            case RoomIssueWire.NoShowFetch:
                return new(code, "Never joined", "This player never joined the room.",
                    you ? "Your game never joined the room." : $"{name} never joined the room.", you);
            case RoomIssueWire.NoShowRelay:
                return new(code, "Never connected", "This player's game never connected to the room.",
                    you ? "Your game never connected to the room." : $"{name}'s game never connected to the room.", you);
            case RoomIssueWire.NoRelaySupport:
                return new(code, "Older hook", "This player's hook is older than the room needs.",
                    you ? "Your hook is out of date." : $"{name} is on an older hook.", you);
            case RoomIssueWire.Dead when deadKind == RoomIssueWire.DeadUnreachable:
                // [2026-12-15 room cause] name the cause when the Client has evidence for it (your own seat: ownCause; another seat: its Client said it has no IPv6)
                return new(code, "Couldn't connect", "Other players never got any data from this player.",
                    ownCause is { Length: > 0 } ? $"Other players couldn't connect to {(you ? "you" : name)} because {ownCause}."
                        : you ? "Other players couldn't connect to you."
                        : noIpv6 ? $"Other players couldn't connect to {name}, whose PC has no IPv6."
                        : $"Other players couldn't connect to {name}.", true);
            case RoomIssueWire.Dead when deadKind == RoomIssueWire.DeadLeft:
                return new(code, "Left the room", "This player's game left the room before the match started.",
                    you ? "You left before the match started." : $"{name} left before the match started.", you);
            default:   // dead, heard then lost, or no kind: the connection failed before the match
                // [2026-12-16] name the cause the Client can prove, same words as "Couldn't connect". Another player's PC: only no IPv6, never their router.
                var because = ownCause is { Length: > 0 } ? $" because {ownCause}"
                    : noIpv6 && !you ? " because their PC has no IPv6" : "";
                return new(code, "Lost connection", "Other players heard this player, then lost the connection before the match started.",
                    (you ? "Your game lost connection during setup" : $"{name} lost connection during setup") + because + ".", you);
        }
    }

    /// <summary>[2026-12-13] Two players who couldn't connect to each other (neither is blamed). One line for both seats.</summary>
    public static SeatIssue PairLine(string nameA, bool youA, string nameB, bool youB, string? ownCause = null)
    {
        if (youB) (nameA, youA, nameB, youB) = (nameB, youB, nameA, youA);
        // [2026-12-15 room cause] the cause on a cab here's side (only given for a pair that includes a cab here)
        var because = ownCause is { Length: > 0 } ? $" because {ownCause}" : "";
        return new(RoomIssueWire.Pair, null, "These two players couldn't connect to each other.",
            youA ? $"You and {nameB} couldn't connect to each other{because}." : $"{nameA} and {nameB} couldn't connect to each other{because}.", youA);
    }

    /// <summary>What only a cab here saw, explicitly labelled as a local observation rather than a room-wide verdict.</summary>
    public static SeatIssue LocalLine(string name) =>
        new("local", "Not reached by your game",
            "Your hook reported this connection failure. This is your game's observation, not proof that this player caused the match to fail.",
            $"Your game couldn't connect to {name}.", true);

    /// <summary>The router word of the player's own seat as a pill and line, else null.</summary>
    public static SeatIssue? DescribePort(bool you, IEnumerable<string> codes)
    {
        var port = Sorted(codes).FirstOrDefault(RoomIssueWire.IsPort);
        return port switch
        {
            RoomIssueWire.PortClosed => new(port, "Port not opened",
                "The Client couldn't open your game port automatically, and other players couldn't connect to you.",
                you ? "Your router didn't open your game port automatically." : "This PC's router didn't open the game port automatically.", true),
            RoomIssueWire.PortRemapped => new(port, "Port changed",
                "Your router changed your game port, and other players couldn't connect to you.",
                you ? "Your router changed your game port." : "This PC's router changed the game port.", true),
            _ => null,
        };
    }

    /// <summary>A seat the others could not keep a connection to before the match: never heard, heard then lost, or "dead" with no kind.
    /// Leaving the room is not this.</summary>
    public static bool LostDuringSetup(IReadOnlyCollection<string> codes, string? deadKind) =>
        codes.Contains(RoomIssueWire.Dead) && deadKind != RoomIssueWire.DeadLeft;

    /// <summary>[2026-12-13] Whether router advice is backed up: the seat has a router word AND the connection failed before the match
    /// (never heard, heard then lost, or a pair), AND the hook here didn't reach any player directly AND this PC has no working IPv6.
    /// [2026-12-16] "Heard then lost" counts: that is the line players were reading as only "lost connection".</summary>
    public static bool PortEvidence(IReadOnlyCollection<string> codes, string? deadKind, bool reachedDirectly, string v6) =>
        codes.Any(RoomIssueWire.IsPort)
        && (LostDuringSetup(codes, deadKind) || codes.Contains(RoomIssueWire.Pair))
        && !reachedDirectly && v6 != "active";

    /// <summary>[2026-12-15 room cause] The plain-English cause for the player's own seat when other players couldn't reach it, to follow "because":
    /// "this PC has no IPv6", "your router didn't open the game port automatically", "your router changed your game port" (in the operator view: "this PC's router ..."), or two of them
    /// joined by "and". Only what is backed up: the router words need <see cref="PortEvidence"/>; "no IPv6" needs a PC with no IPv6, no player
    /// reached directly by a hook here, and a connection that failed before the match (never heard, heard then lost, or a pair that needs router evidence).
    /// Null when nothing is known, so the caller keeps its general wording. <paramref name="v6"/>: "none" | "active" | "unknown".</summary>
    public static string? OwnCause(IReadOnlyCollection<string> codes, string? deadKind, bool reachedDirectly, string v6, bool you = true)
    {
        var portOk = PortEvidence(codes, deadKind, reachedDirectly, v6);
        var lost = LostDuringSetup(codes, deadKind);
        var parts = new List<string>();
        if (v6 == "none" && !reachedDirectly && (lost || portOk)) parts.Add("this PC has no IPv6");
        if (portOk)
        {
            // in the operator view (a cab here, but not "you") the router is this PC's router
            if (codes.Contains(RoomIssueWire.PortClosed)) parts.Add(you ? "your router didn't open the game port automatically" : "this PC's router didn't open the game port automatically");
            else if (codes.Contains(RoomIssueWire.PortRemapped)) parts.Add(you ? "your router changed your game port" : "this PC's router changed the game port");
        }
        return parts.Count == 0 ? null : string.Join(" and ", parts);
    }

    /// <summary>True when this line already names a specific reason. A general "lost connection" or "a player's game couldn't connect" does not.</summary>
    public static bool NamesCause(SeatIssue line) =>
        line.Code != "unnamed" && (line.Code != RoomIssueWire.Dead || line.Line.Contains(" because ", StringComparison.Ordinal));

    /// <summary>[2026-12-13] Did a hook here reach any other player directly (its relay state says "direct" for a seat)?</summary>
    public static bool ReachedDirectly(IEnumerable<HookRoomMemo> memos, string? ownSk) =>
        ownSk is not null && memos.Any(m => m.OwnSk == ownSk && m.State?.Seats.Values.Any(v => v == "direct") == true);

    /// <summary>The banner text after "Match didn't start: " (or "Trouble connecting: "): one sentence per affected seat or pair.
    /// Null when there is nothing to say.</summary>
    public static string? Banner(IReadOnlyList<SeatIssue> lines)
    {
        var distinct = lines.GroupBy(l => l.Line).Select(g => g.First()).ToList();
        if (distinct.Count == 0) return null;
        var first = distinct[0].Line;
        if (distinct[0].Generic && first.Length > 1) first = char.ToLowerInvariant(first[0]) + first[1..];
        return string.Join(" ", new[] { first }.Concat(distinct.Skip(1).Select(l => l.Line)));
    }

    /// <summary>One line of advice for the player's own connection after other players couldn't reach them. Recommends IPv6 first when
    /// this PC has none, and always names UPnP and a forwarded UDP port. <paramref name="v6"/>: "none" | "active" | "unknown".</summary>
    public static string SelfPortHint(string v6) => v6 switch
    {
        "none" => "Other players couldn't connect to you — enable IPv6 (the best fix), turn on UPnP, or forward your UDP game port.",
        "active" => "Other players couldn't connect to you — turn on UPnP or forward your UDP game port (IPv6 is on, but both players need it).",
        _ => "Other players couldn't connect to you — enable IPv6, turn on UPnP, or forward your UDP game port.",
    };

    /// <summary>A short tip while the player's own seat goes through the relay and this PC has no IPv6.</summary>
    public static string SelfRelayHint() =>
        "You're connected through the relay. Enabling IPv6 (or UPnP) in your router lets other players reach you directly.";

    /// <summary>"none" | "active" | "unknown": this PC's IPv6, from the hooks' own word when a cab here said it, else the network adapters.</summary>
    public static string V6State(IEnumerable<HookRoomMemo> memos)
    {
        var said = memos.Where(m => m.HasIpv6 is not null).Select(m => m.HasIpv6!.Value).ToList();
        if (said.Count > 0) return said.Any(x => x) ? "active" : "none";
        return HostHasIpv6() switch { true => "active", false => "none", _ => "unknown" };
    }

    /// <summary>Does a network adapter of this PC hold a global (internet) IPv6 address? Null when it can't be told. Cached for a minute.</summary>
    public static bool? HostHasIpv6()
    {
        if (Ipv6Override is { } o) return o();
        var now = DateTimeOffset.UtcNow;
        if (now - _hostV6.At < TimeSpan.FromMinutes(1) && _hostV6.At != default) return _hostV6.Has;
        bool? has = null;
        try
        {
            has = false;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!InterfaceHasGlobalV6(nic.NetworkInterfaceType, nic.OperationalStatus,
                    () => nic.GetIPProperties().UnicastAddresses.Select(ua => ua.Address))) continue;
                has = true;
                break;
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException) { has = null; }
        _hostV6 = (now, has);
        return has;
    }

    internal static bool InterfaceHasGlobalV6(NetworkInterfaceType type, OperationalStatus state,
        Func<IEnumerable<System.Net.IPAddress>> addresses) =>
        state == OperationalStatus.Up && type != NetworkInterfaceType.Loopback && addresses().Any(IsGlobalV6);

    /// <summary>A global 2000::/3 address, excluding Teredo/6to4. Configured tunnels with ordinary global addresses count.</summary>
    public static bool IsGlobalV6(System.Net.IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetworkV6 || a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6Multicast || a.IsIPv6Teredo || System.Net.IPAddress.IsLoopback(a)) return false;
        var b = a.GetAddressBytes();
        if (b[0] < 0x20 || b[0] > 0x3F) return false;           // not 2000::/3 (also leaves out fc00::/7 unique-local)
        return !(b[0] == 0x20 && b[1] == 0x02);                   // 6to4
    }

    /// <summary>
    /// What the hooks here say about a room's seats: the seats a cab here could not hear, by per-room pilot key, with the hook's kind
    /// ("unreachable", "never", "silent", "left"). A FastRoomFail line names seats by relay slot + 1; they are matched by the room view's
    /// <c>RelaySlot</c>. [2026-12-13] A seat a cab here only heard about from another cab ("peer") is left out, and these are never
    /// shown as a room-wide verdict: only as "Your game couldn't connect to X" and a local-observation label. Also returns whether some
    /// named seat could not be matched (an older matchmaker sends no slots).
    /// </summary>
    public static (Dictionary<string, string> BySeat, bool Unmatched) LocalIssues(RoomSnap room, IEnumerable<HookRoomMemo> memos)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var unmatched = false;
        foreach (var m in memos)
            foreach (var f in m.Fails)
            {
                if (f.Kind == "peer") continue;
                if (f.Unmapped) { unmatched = true; continue; }   // [2026-12-13] direct path, no relay grant: no seat number to match
                foreach (var n in f.Seats)
                {
                    var candidates = room.Seats.Where(s => !s.Cpu && s.RelaySlot == n - 1).Take(2).ToList();
                    if (candidates.Count != 1 || candidates[0].You || candidates[0].Sk == m.OwnSk
                        || candidates[0].Pk is not { } pk || room.Seats.Count(s => s.Pk == pk) != 1)
                    { unmatched = true; continue; }
                    map.TryAdd(pk, f.Kind);
                }
            }
        return (map, unmatched);
    }

    /// <summary>[2026-12-13 ping limit] The game's own pre-battle ping check to this player was over its limit (the game redoes the
    /// entry). Pill on that seat and one plain line with the rounded ping. Never an address.</summary>
    public static SeatIssue PingTooHigh(string name, uint ms) =>
        new("ping", "Ping too high", "The game checks the ping to every player before the match. This player's ping was over the game's limit, so the match couldn't start.",
            $"Ping to {name} was too high to start (about {RoundMs(ms)} ms).");

    /// <summary>A ping rounded to 10 ms for "about … ms".</summary>
    public static uint RoundMs(uint ms) => ms < 10 ? ms : (uint)(Math.Round(ms / 10.0) * 10);

    /// <summary>[2026-12-14 prepare check] The game's own connection check while preparing the match (CheckCommunication, udp_hp_result)
    /// failed without naming anyone: 3 = timed out, 4 = no packets came, 1 = this game canceled it, 2 = another game canceled it.
    /// One plain line for a room where no seat has a reason. Null for success, the ping limit (its own line) or no result.</summary>
    public static SeatIssue? PrepareCheck(int udpHp) => udpHp switch
    {
        3 => new("prepare", null, "The game checks the connection to every player while preparing the match, before loading. This check timed out.",
            "The game's connection check while preparing the match timed out.", true),
        4 => new("prepare", null, "The game checks the connection to every player while preparing the match, before loading. No packets came through.",
            "The game's connection check while preparing the match got no packets.", true),
        1 => new("prepare", null, "The game checks the connection to every player while preparing the match, before loading. Your game stopped the check.",
            "Your game stopped the connection check while preparing the match.", true),
        2 => new("prepare", null, "The game checks the connection to every player while preparing the match, before loading. Another player's game stopped the check.",
            "Another player's game stopped the connection check while preparing the match.", true),
        _ => null,
    };

    /// <summary>The line for a room that failed when nobody can be named.</summary>
    public const string UnnamedLine = "A player's game couldn't connect.";
    public static SeatIssue Unnamed() => new("unnamed", null, "", UnnamedLine, true);

    internal static SeatIssue MissingFailureEvidence(bool unmatchedLocal) =>
        new("unnamed", null,
            unmatchedLocal
                ? "Your hook reported a failure, but its peer or relay seat could not be matched to the server's player roster."
                : "Your hook has no player-specific connection-failure report for this room. Signal bars and missing reports do not establish who caused the failure.",
            "The server did not identify which player's connection failed.", true);

    /// <summary>[2026-12-16 load exit] What this Client, or a Client the server forwarded, saw for this match. Not a connection failure.</summary>
    public static SeatIssue LoadExitIssue(string name, bool you, string kind) => kind switch
    {
        LoadExit.Quit => new("load_quit", "Quit loading",
            "Detected: the game closed normally while the match was loading (the versus screen, after matching and before the battle). This is not a connection problem.",
            you ? "You quit while the match was loading." : $"{name} quit while the match was loading.", you),
        LoadExit.Killed => new("load_killed", "Process ended",
            "Detected: the game process ended while the match was loading, and no crash was recorded. This is not a connection problem. It may mean the process was ended from outside the game. This Client did not see who ended it.",
            you ? "Your game process ended while the match was loading." : $"{name}'s game process ended while the match was loading.", you),
        _ => new("load_closed", "Stopped loading",
            "Detected: the game stopped while the match was loading. The exit code could not be read, so this does not say whether the game quit or the process was ended. This is not a connection problem.",
            you ? "Your game stopped while the match was loading." : $"{name}'s game stopped while the match was loading.", you),
    };

    /// <summary>[2026-12-16 load exit] A repeat this PC counted. Quit and process-end only. Null below 2.</summary>
    public static SeatIssue? LocalRepeat(int quit, int killed)
    {
        var n = quit + killed;
        if (n < 2) return null;
        var pill = killed == 0 ? $"Quit loading {n} times" : quit == 0 ? $"Process ended {n} times" : $"Left loading {n} times";
        var what = killed == 0 ? "close normally during loading"
            : quit == 0 ? "end during loading without a crash record"
            : "quit or end during loading";
        return new("load_repeat", pill,
            $"This PC saw this player's game {what} {n} times in the last 6 hours. Connection problems are not counted. This does not show that they meant to dodge a match.",
            "", false);
    }

    /// <summary>[2026-12-16 load exit] A repeat count the server sent. The Client does not add its own guesses to it.</summary>
    public static SeatIssue? ServerRepeat(int count)
    {
        if (count is < 2 or > 99) return null;
        return new("load_repeat", $"Left loading {count} times",
            $"The server counted {count} reports of this player's game closing during loading. Each report is from a Client that saw the game quit or the process end. Connection problems are not counted. This does not show that they meant to dodge a match.",
            "", false);
    }
}
