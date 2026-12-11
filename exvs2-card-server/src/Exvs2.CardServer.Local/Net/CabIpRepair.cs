using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2LmStandin.Config;

namespace Exvs2.CardServer.Local.Net;

/// <summary>One cab's config.ini IpAddress as the Client read it (<see cref="Ip"/> null or blank = the key is missing).</summary>
public sealed record RepairCab(string Name, string? Ip, int? Seat);
/// <summary>An IPv4 address this PC already has (any adapter), with the prefix of the network it sits on.</summary>
public sealed record PresentIp(string Ip, int Prefix);
/// <summary><see cref="Why"/> is "duplicate", "missing" or "invalid". <see cref="SharedWith"/> is the cab that keeps the address.</summary>
public sealed record CabIpMove(string Name, string? From, string To, string? SharedWith, string Why);
public sealed record CabIpRepairPlan(IReadOnlyList<CabIpMove> Moves, IReadOnlyList<string> Waiting)
{
    public static readonly CabIpRepairPlan None = new(Array.Empty<CabIpMove>(), Array.Empty<string>());
    public bool Any => Moves.Count > 0;
}

/// <summary>
/// [2026-12-04] Multi-cab IPs are automatic: when two or more cabs share an address, or one has none or a broken one, the Client
/// gives each affected cab its own free address and never asks the player to type one. Pure core (tested without a PC).
/// Only the affected cabs move. A valid address that no earlier cab uses is never touched, and for a duplicate the first cab
/// (lowest seat, then list order) keeps the address while the later ones move.
/// A new address is, in this order: one this PC already has that no cab and no LM uses (the same network as the address first,
/// so nothing has to be added and no admin prompt is needed), else the next free address on the same /24 the way a new linked
/// cab gets one (<see cref="NewCabSlots.Ips"/>; Multi-cab IPs On adds it). A loopback cab ("Only this computer") gets the next
/// free 127.0.0.x. Never hardcodes a network: every address comes from the cabs' files or this PC.
/// </summary>
public static class CabIpRepair
{
    public const string MovedDuplicate = "{0} was moved to {1} because it shared an address with {2}.";
    public const string MovedMissing = "{0} had no address, so it was given {1}.";
    public const string MovedInvalid = "{0} had an address that isn't valid, so it was moved to {1}.";
    public const string MovedNotOnPc = "{0} had an address that isn't on this PC, so it was moved to {1}.";
    public const string MovedVpn = "{0} was set to a VPN address (Radmin, Hamachi or similar), so it was moved to {1}.";
    public const string WaitingForGame = "{0} shares an address with {1}. It gets its own address as soon as its game is closed.";

    /// <summary>An address a cab can bind: IPv4, not 0.x, not multicast or broadcast, not link-local, not loopback
    /// (Windows only lists 127.0.0.1 on the loopback adapter, so 127.0.0.2 and .3 fail with "failed to find interface").</summary>
    public static IPAddress? Valid(string? ip)
    {
        var a = LmLanPick.ParseV4(ip);
        if (a is null) return null;
        if (IPAddress.IsLoopback(a)) return null;
        var b = a.GetAddressBytes();
        if (b[0] == 0 || b[0] >= 224 || (b[0] == 169 && b[1] == 254)) return null;
        return a;
    }

    static string N(IPAddress a) => a.ToString();

    /// <summary>[2026-12-09] An address in a VPN program's range (Radmin 26/8, Hamachi 25/8, Tailscale and CGNAT 100.64/10). Never a cab address.</summary>
    public static bool IsVpnAddress(string? ip) => LmLanPick.ParseV4(ip) is { } a && LanAddress.IsVpnRange(a);

    public static CabIpRepairPlan Plan(IReadOnlyList<RepairCab> cabs, IReadOnlyCollection<string> lmIps, IReadOnlyList<PresentIp> present)
    {
        if (cabs.Count == 0) return CabIpRepairPlan.None;
        var order = cabs.Select((c, i) => (c, i)).OrderBy(x => x.c.Seat ?? 99).ThenBy(x => x.i).Select(x => x.c).ToList();
        var presentAll = present.Select(p => (Ip: Valid(p.Ip), p.Prefix)).Where(p => p.Ip is not null && !IPAddress.IsLoopback(p.Ip!))
            .Select(p => (Ip: p.Ip!, p.Prefix)).DistinctBy(p => N(p.Ip)).ToList();
        // [2026-12-09] Never hand a cab a VPN address: while this PC has an ordinary one, VPN-range addresses are not candidates, and a cab
        // already on one is moved. A PC with only VPN addresses keeps them (nothing better exists).
        var presentOk = presentAll.Any(p => !LanAddress.IsVpnRange(p.Ip)) ? presentAll.Where(p => !LanAddress.IsVpnRange(p.Ip)).ToList() : presentAll;
        var vpnMoves = presentOk.Count > 0 && !presentOk.All(p => LanAddress.IsVpnRange(p.Ip));
        var presentSet = presentOk.Select(p => N(p.Ip)).ToHashSet(StringComparer.Ordinal);
        var lm = lmIps.Select(Valid).OfType<IPAddress>().Select(N).ToHashSet(StringComparer.Ordinal);

        // pass 1: the first cab on each bindable address that is actually on this PC keeps it
        var claimed = new Dictionary<string, RepairCab>(StringComparer.Ordinal);
        var movers = new List<(RepairCab Cab, string Why, string? SharedWith)>();
        foreach (var c in order)
        {
            var a = Valid(c.Ip);
            if (a is null)
            {
                var parsed = LmLanPick.ParseV4(c.Ip);
                var why = string.IsNullOrWhiteSpace(c.Ip) ? "missing" : parsed is not null && System.Net.IPAddress.IsLoopback(parsed) ? "not-on-pc" : "invalid";
                movers.Add((c, why, null));
                continue;
            }
            // Loopback or a single cab off this PC must move. A unique LAN address on a multi-cab PC is left
            // for Multi-cab IPs to add; only a second cab sharing it is a duplicate.
            if (vpnMoves && LanAddress.IsVpnRange(a))
            { movers.Add((c, "vpn", null)); continue; }
            if (!presentSet.Contains(N(a)) && (cabs.Count == 1 || IPAddress.IsLoopback(a)))
            { movers.Add((c, "not-on-pc", null)); continue; }
            if (claimed.TryGetValue(N(a), out var first)) movers.Add((c, "duplicate", first.Name));
            else claimed[N(a)] = c;
        }
        if (movers.Count == 0) return CabIpRepairPlan.None;

        var used = new HashSet<string>(claimed.Keys, StringComparer.Ordinal);
        used.UnionWith(lm);
        var moves = new List<CabIpMove>();
        foreach (var (cab, why, sharedWith) in movers)
        {
            var own = Valid(cab.Ip) is { } o && !(why == "vpn") ? o : null;
            // Never assign 127.0.0.x. Prefer an address this PC already has (no admin prompt), else the next free one on the subnet.
            var baseIp = own is not null ? own : claimed.Keys.Select(IPAddress.Parse).FirstOrDefault(a => !IPAddress.IsLoopback(a)) ?? presentOk.FirstOrDefault().Ip;
            var pick = PickPresent(baseIp, presentOk, used) ?? PickFree(baseIp, presentOk, used);
            if (pick is null) continue;
            used.Add(pick);
            moves.Add(new(cab.Name, cab.Ip, pick, sharedWith, why));
        }
        return new(moves, Array.Empty<string>());
    }

    /// <summary>An address this PC already has that nobody uses: the cab's own network first, then the PC's adapter order.</summary>
    static string? PickPresent(IPAddress? baseIp, IReadOnlyList<(IPAddress Ip, int Prefix)> present, HashSet<string> used)
    {
        var free = present.Where(p => !used.Contains(N(p.Ip))).ToList();
        if (free.Count == 0) return null;
        bool Near((IPAddress Ip, int Prefix) p) => baseIp is not null && p.Prefix is > 0 and <= 32 && MultiCabIps.OnSubnet(p.Ip, baseIp, p.Prefix);
        var best = free.Where(Near).Concat(free.Where(p => !Near(p))).First();
        return N(best.Ip);
    }

    /// <summary>The next free address on the /24 after <paramref name="baseIp"/>, like a new linked cab gets one.</summary>
    static string? PickFree(IPAddress? baseIp, IReadOnlyList<(IPAddress Ip, int Prefix)> present, HashSet<string> used)
    {
        if (baseIp is null || baseIp.AddressFamily != AddressFamily.InterNetwork) return null;
        var taken = used.Concat(present.Select(p => N(p.Ip))).Cast<string?>();
        var next = NewCabSlots.Ips(N(baseIp), taken, 1);
        return next.Count == 0 ? null : next[0];
    }

    static uint Num(IPAddress a) { var b = a.GetAddressBytes(); return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3]; }

    /// <summary>The addresses this PC has on Windows (PowerShell adapter read): real adapters with a router first.</summary>
    public static List<PresentIp> PresentFrom(IReadOnlyList<NicInfo> nics) => nics
        .OrderBy(n => n.Virtual).ThenByDescending(n => n.Gateway.Count > 0).ThenBy(n => n.Index)
        .SelectMany(n => n.Addresses.Where(a => a.State is "" or "Preferred" && MultiCabIps.V4(a.Ip) is not null)
            .OrderBy(a => Num(MultiCabIps.V4(a.Ip)!)).Select(a => new PresentIp(a.Ip, a.Prefix))).ToList();

    /// <summary>The addresses this PC has on Linux (and anywhere <see cref="LmLanPick.Enumerate"/> works).</summary>
    public static List<PresentIp> PresentFrom(IReadOnlyList<LmLanCandidate> adapters) => LmLanPick.WithoutVpn(adapters).Where(LmLanPick.Usable)
        .OrderBy(c => LmLanPick.IsVirtual(c)).ThenByDescending(c => c.HasGateway).ThenBy(c => c.Order).ThenBy(c => Num(c.Address))
        .Select(c => new PresentIp(c.Address.ToString(), c.PrefixLength)).ToList();

    /// <summary>The one plain line shown on the section ("Cab 4 was moved to 10.245.0.72 because ..."). Several moves share one line.</summary>
    public static string? Line(CabIpRepairPlan p)
    {
        var parts = p.Moves.Select(m => string.Format(m.Why switch { "duplicate" => MovedDuplicate, "missing" => MovedMissing, "not-on-pc" => MovedNotOnPc, "vpn" => MovedVpn, _ => MovedInvalid }, m.Name, m.To, m.SharedWith))
            .Concat(p.Waiting).ToList();
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }
}
