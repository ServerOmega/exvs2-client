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
/// banner pieces, and the one-line hint for the player's own connection (which recommends IPv6, UPnP or a forwarded UDP port).
/// One place for every sentence so the page only shows what it is given. A router word (port closed / port changed) is shown on the
/// affected seat to everyone in the room; the advice on how to fix it is only ever for the player's own seat. Never an address, port number or id.
/// </summary>
public static class ClientRoomIssues
{
    /// <summary>Tests: answers instead of looking at this PC's network adapters (true = has a global IPv6 address, null = unknown).</summary>
    public static Func<bool?>? Ipv6Override { get; set; }
    private static (DateTimeOffset At, bool? Has) _hostV6;

    public sealed record SeatIssue(string Code, string Pill, string Tip, string Line);

    private static readonly string[] Order =
    {
        RoomIssueWire.NoRelaySupport, RoomIssueWire.NoShowFetch, RoomIssueWire.NoShowRelay, RoomIssueWire.Dead,
        RoomIssueWire.PortClosed, RoomIssueWire.PortRemapped,
    };

    /// <summary>The words about a seat in the order the page cares about, one primary first (router words last, on any seat).</summary>
    public static List<string> Sorted(IEnumerable<string> codes) => Order.Where(codes.Contains).ToList();

    /// <summary>The primary issue of a seat as pill + tooltip + one line, or null when it has none. <paramref name="name"/> is the
    /// shown name ("Hidden player" for a hidden one).</summary>
    public static SeatIssue? Describe(string name, bool you, IEnumerable<string> codes, string? deadKind)
    {
        var sorted = Sorted(codes);
        if (sorted.Count == 0) return null;
        var code = sorted[0];
        var unreachable = deadKind == RoomIssueWire.DeadUnreachable;
        switch (code)
        {
            case RoomIssueWire.NoShowFetch:
                return new(code, "Never joined", "This player never joined the room.", you ? "Your game never joined the room" : $"{name} never joined");
            case RoomIssueWire.NoShowRelay:
                return new(code, "Never reached relay", "This player never connected to the relay, so nobody could reach them.",
                    you ? "Your game never connected to the relay" : $"{name} never connected to the relay");
            case RoomIssueWire.NoRelaySupport:
                return new(code, "Older hook", "This player's hook is older than the room needs.", you ? "Your hook is out of date" : $"{name} is on an older hook");
            case RoomIssueWire.Dead when unreachable:
                return new(code, "Couldn't be reached", "Other players could not get any data from this player.",
                    you ? "Your connection couldn't be reached" : $"{name} couldn't be reached");
            case RoomIssueWire.Dead:
                return new(code, "Stopped responding", "This player stopped sending data to the other players.",
                    you ? "Your game stopped responding" : $"{name} stopped responding");
            case RoomIssueWire.PortClosed:
                return new(code, "Port closed", you ? "Your router isn't letting other players connect to your game port." : "This player's router isn't letting other players connect to their game port, so a direct connection may fail.",
                    you ? "Your router isn't opening your game port" : $"{name}'s router isn't opening their game port");
            default:   // port_remapped
                return new(code, "Port changed", you ? "Your router changed your game port, so other players may not reach you directly." : "This player's router changed their game port, so a direct connection may fail.",
                    you ? "Your router changed your game port" : $"{name}'s router changed their game port");
        }
    }

    /// <summary>The router word of a seat as its own pill and line when the seat's primary word is another one (so a player who also
    /// stopped responding still shows the router problem), else null.</summary>
    public static SeatIssue? DescribePort(string name, bool you, IEnumerable<string> codes, string? primary)
    {
        var port = Sorted(codes).FirstOrDefault(RoomIssueWire.IsPort);
        return port is null || primary == port ? null : Describe(name, you, new[] { port }, null);
    }

    /// <summary>One line of advice for the player's own connection after a port word on their seat. Recommends IPv6 first when this PC
    /// has none, and always names UPnP and a forwarded UDP port. <paramref name="v6"/>: "none" | "active" | "unknown".</summary>
    public static string SelfPortHint(string v6) => v6 switch
    {
        "none" => "Your connection couldn't be reached — enable IPv6 (the best fix), turn on UPnP, or forward your UDP port.",
        "active" => "Your connection couldn't be reached — turn on UPnP or forward your UDP port (IPv6 is on, but both players need it).",
        _ => "Your connection couldn't be reached — enable IPv6, turn on UPnP, or forward your UDP port.",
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
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    if (IsGlobalV6(ua.Address)) { has = true; break; }
                if (has == true) break;
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException) { has = null; }
        _hostV6 = (now, has);
        return has;
    }

    /// <summary>A routable address: 2000::/3, not a tunnel (Teredo, 6to4) address.</summary>
    public static bool IsGlobalV6(System.Net.IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetworkV6 || a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6Multicast || a.IsIPv6Teredo || System.Net.IPAddress.IsLoopback(a)) return false;
        var b = a.GetAddressBytes();
        if (b[0] < 0x20 || b[0] > 0x3F) return false;           // not 2000::/3 (also leaves out fc00::/7 unique-local)
        return !(b[0] == 0x20 && b[1] == 0x02);                   // 6to4
    }

    /// <summary>
    /// What the hooks here say about a room's seats, as words on the seats of the matchmaker's view. A FastRoomFail line names
    /// seats by relay slot + 1; they are matched by the room view's <c>RelaySlot</c>. Returns the words by per-room pilot key and
    /// whether some named seat could not be matched (an older matchmaker sends no slots).
    /// </summary>
    public static (Dictionary<string, (List<string> Codes, string? DeadKind)> BySeat, bool Unmatched) LocalIssues(
        RoomSnap room, IEnumerable<HookRoomMemo> memos)
    {
        var map = new Dictionary<string, (List<string>, string?)>(StringComparer.Ordinal);
        var unmatched = false;
        foreach (var m in memos)
            foreach (var f in m.Fails)
                foreach (var n in f.Seats)
                {
                    var seat = room.Seats.FirstOrDefault(s => !s.Cpu && !s.You && s.RelaySlot == n - 1 && s.Pk is not null && s.Sk != m.OwnSk);
                    if (seat?.Pk is not { } pk) { unmatched = true; continue; }
                    var code = f.Kind == "never" ? RoomIssueWire.NoShowRelay : RoomIssueWire.Dead;
                    var kind = code == RoomIssueWire.Dead ? (f.Kind == "unreachable" ? RoomIssueWire.DeadUnreachable : RoomIssueWire.DeadSilent) : null;
                    if (!map.TryGetValue(pk, out var have)) map[pk] = have = (new List<string>(), null);
                    if (!have.Item1.Contains(code)) have.Item1.Add(code);
                    if (kind is not null && have.Item2 is null) map[pk] = (have.Item1, kind);
                }
        return (map, unmatched);
    }

    /// <summary>The line for a room where a cab here heard a seat drop out but the seat can't be named (no slot from the matchmaker).</summary>
    public const string UnnamedLine = "A player stopped responding";
}
