using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Local.Net;

/// <summary>
/// [2026-11-27] What a new Linux (or one-adapter) player needs after copying a game folder from another PC:
/// point the cab at an address this PC already has, give the LM its own address, and open the LM UDP ports.
/// Pure: adapters, folders and a firewall snapshot in, a view out. The Client never runs sudo.
/// </summary>
public sealed record LanSetupHint(
    bool CabIpNotOnThisPc,
    string? SuggestedCabIp,
    string? CurrentCabIp,
    string? Folder,
    bool LmNeedsSecondAddress,
    string? SuggestedLmIp,
    string? AddAddressCommand,
    string? Adapter,
    int Prefix,
    LinuxFirewallHint Firewall,
    bool NoCabHello,
    IReadOnlyList<string> Messages)
{
    public bool Any => CabIpNotOnThisPc || LmNeedsSecondAddress || Firewall.LikelyBlocked || NoCabHello || CabNotSeen || CabLmSplit;

    /// <summary>[2026-12-14] The cab has been running a while, but this Client's card server never saw it register: the game itself is
    /// stuck (loading, a black screen) or something is holding it, so the LM's UDP ports are not the problem yet.</summary>
    public bool CabNotSeen { get; init; }
    /// <summary>Short heading for the banner, or null for the default "This PC's network needs a change..." line.</summary>
    public string? Title => CabNotSeen && !CabIpNotOnThisPc && !LmNeedsSecondAddress && !CabLmSplit && !Firewall.LikelyBlocked && !NoCabHello ? NotSeenTitle : null;

    /// <summary>[2026-12-03] One side is on loopback ("Only this computer") and the other on the LAN: the cab can't reach the LM.</summary>
    public bool CabLmSplit { get; init; }
    public const string Split =
        "This cab and the stand-in LM are on different networks (one uses this computer only, the other your LAN), so the cab can't find the LM. Close the cab, open Setup, and set up the game folder again.";

    public const string UseThisPcAddress = "Use this PC's address";
    public const string CabNotHere =
        "The cab (PCB) IP isn't an address of this PC right now. Press Use this PC's address to point it at an address this PC already has (the change is previewed and the file is backed up first).";
    public const string LmNeedsOwn =
        "The cab and the LM can't share one address (the cab would show 21-01). Add a second IPv4 to this PC, then press Start LM. This command lasts until reboot or a Wi-Fi reconnect (it doesn't change your DHCP address):";
    /// <summary>[2026-12-14] Said only when this Client's card server really saw the cab register (so the game is up) and the LM
    /// still heard nothing. The old text claimed the card server had been reached whether or not it had.</summary>
    public const string NoHello =
        "The game started and reached the Client, but the LM hasn't heard from it (error 21-31). A firewall or a VPN is usually in the way.";
    public const string NoHelloStepWindows =
        "Next: turn off any VPN, then allow vsac29_Release.exe and exvs2-client.exe through Windows Firewall on both Private and Public networks (Windows Security › Firewall & network protection › Allow an app through firewall). Then close the game and press Play again.";
    public const string NoHelloStepOther =
        "Next: turn off any VPN. If your firewall blocks UDP ports 48000 and 49000–49015, allow them (the commands show below when the Client can see your firewall). Then close the game and press Play again.";
    /// <summary>The registration check was not available (older callers): say only what is known, never that the card server was reached.</summary>
    public const string NoHelloUnchecked =
        "The LM hasn't heard from the cab (error 21-31). A firewall or a VPN is usually in the way.";

    /// <summary>[2026-12-14] The cab runs, but the card server never saw it register.</summary>
    public const string NotSeenTitle = "The game hasn't contacted the Client yet.";
    public const string NotSeen =
        "The game started but hasn't contacted the Client yet. It may be stuck loading (a black screen), or security software may be holding it.";
    public const string NotSeenStep =
        "Next: close the game and press Play again. If it keeps happening, allow the game and this Client in your antivirus, then use Settings › Export logs and send the file to whoever is helping you.";

    public static string NoHelloStep(bool windows) => windows ? NoHelloStepWindows : NoHelloStepOther;

    /// <summary>Why the cab and the LM never met, for a cab that has run a while with no LM contact.</summary>
    public enum HelloState
    {
        /// <summary>Nothing to say yet (LM not running, a cab already heard, no cab running, or still within the grace time).</summary>
        None,
        /// <summary>The card server never saw this cab register: the game is not up.</summary>
        CabNotSeen,
        /// <summary>The card server saw the cab, but the LM heard nothing from it.</summary>
        LmNotHeard,
    }

    /// <param name="linux">When true, include an <c>ip addr add</c> command. Tests set this; production uses the OS.</param>
    public static LanSetupHint Build(
        IReadOnlyList<LmLanCandidate> adapters,
        IReadOnlyList<LmFolderLan> folders,
        string? lmBound,
        bool linux,
        LinuxFirewallHint? firewall = null,
        bool noCabHello = false,
        Func<LinuxFirewallSnapshot>? firewallSnap = null,
        bool cabNotSeen = false,
        bool? cardServerSawCab = null)
    {
        var usable = LmLanPick.WithoutVpn(adapters).Where(LmLanPick.Usable).ToList();   // [2026-12-09] a VPN address is never this PC's cab address
        var local = usable.Select(c => c.Address).ToHashSet();
        // [2026-12-03] "Only this computer" cabs sit on loopback (127.0.0.3 and up) on purpose: they are on this PC, so they
        // never get the Use this PC's address hint. Moving only the cab to the LAN left the LM on 127.0.0.2 and the cab
        // could not reach it (Linux new-player test). Loopback cabs are left out of the LAN address checks below.
        static bool Lo(string? ip) => LmLanPick.ParseV4(ip) is { } a && IPAddress.IsLoopback(a);
        var lmLoop = lmBound is not null && LmLanPick.ParseV4(lmBound) is not null ? Lo(lmBound) : (bool?)null;
        var split = folders.Any(f => LmLanPick.ParseV4(f.PcbIp) is not null
            && (lmLoop is bool ll ? Lo(f.PcbIp) != ll : LmLanPick.ParseV4(f.LmIp) is not null && Lo(f.PcbIp) != Lo(f.LmIp)));
        folders = folders.Where(f => !Lo(f.PcbIp)).ToList();
        var cabs = folders.Select(f => LmLanPick.ParseV4(f.PcbIp)).OfType<IPAddress>().ToHashSet();
        var primary = PrimaryOf(usable);
        var folder = folders.FirstOrDefault(f => { var ip = LmLanPick.ParseV4(f.PcbIp); return ip is not null && !local.Contains(ip); })
            ?? folders.FirstOrDefault();
        var currentCab = LmLanPick.ParseV4(folder?.PcbIp)?.ToString();
        var cabNotHere = folder is not null && LmLanPick.ParseV4(folder.PcbIp) is { } pcb && !local.Contains(pcb);
        var freeLocal = usable.Where(c => !cabs.Contains(c.Address) || (cabNotHere && currentCab == c.Address.ToString())).ToList();
        // After pointing a copied cab at this PC's address, that address is taken by the cab.
        IPAddress? suggestedCab = null;
        if (cabNotHere)
        {
            suggestedCab = usable.Where(c => !cabs.Contains(c.Address)).OrderBy(LmLanPick.IsVirtual).ThenByDescending(c => c.HasGateway).ThenBy(c => c.Order).Select(c => c.Address).FirstOrDefault()
                ?? primary?.Address;
            if (suggestedCab is not null && currentCab == suggestedCab.ToString()) suggestedCab = null;
        }
        var proposedCabs = new HashSet<IPAddress>(cabs);
        if (cabNotHere && LmLanPick.ParseV4(currentCab) is { } old) proposedCabs.Remove(old);
        if (suggestedCab is not null) proposedCabs.Add(suggestedCab);
        var freeAfter = usable.Where(c => !proposedCabs.Contains(c.Address)).ToList();
        var lmNeeds = (proposedCabs.Count > 0 && freeAfter.Count == 0 && primary is not null)
            || (lmBound is not null && LmLanPick.ParseV4(lmBound) is { } bound && proposedCabs.Contains(bound) && freeAfter.Count == 0);
        // One local address and at least one cab will use it: the LM needs another.
        if (usable.Count > 0 && proposedCabs.Count > 0 && usable.All(c => proposedCabs.Contains(c.Address))) lmNeeds = true;
        // [2026-12-03] Single-IP mode ("This computer, one cab"): one cab and the stand-in LM share this PC's address on
        // purpose, so don't ask for a second address.
        if (!cabNotHere && folders.Count == 1 && LmLanPick.ParseV4(folders[0].PcbIp) is { } one
            && LmLanPick.ParseV4(folders[0].LmIp) is { } oneLm && one.Equals(oneLm) && local.Contains(one))
            lmNeeds = false;
        // [2026-12-05] Several cabs on Windows: the stand-in LM shares the address of the one cab whose lmnfig.ini names its own
        // address; the other cabs have their own. No second LM address needed.
        var lmIni = folders.Select(f => LmLanPick.ParseV4(f.LmIp)).OfType<IPAddress>().Distinct().ToList();
        if (!linux && !cabNotHere && folders.Count > 1 && lmIni.Count == 1 && local.Contains(lmIni[0])
            && (lmBound is null || LmLanPick.ParseV4(lmBound)?.Equals(lmIni[0]) == true)
            && LmLanPick.SharesWithOneCab(lmIni[0], folders, true))
            lmNeeds = false;

        string? suggestedLm = null; string? addCmd = null; string? iface = null; var prefix = 24;
        if (lmNeeds && primary is not null)
        {
            prefix = primary.PrefixLength is > 0 and <= 32 ? primary.PrefixLength : 24;
            iface = primary.Interface;
            var used = local.Concat(proposedCabs).ToHashSet();
            suggestedLm = SuggestSecondary(primary.Address, prefix, used)?.ToString();
            if (linux && suggestedLm is not null && !string.IsNullOrWhiteSpace(iface))
                addCmd = $"sudo ip addr add {suggestedLm}/{prefix} dev {iface} noprefixroute";
        }

        var cidr = primary is null ? null : LinuxFirewall.CidrOf(primary.Address, primary.PrefixLength is > 0 and <= 32 ? primary.PrefixLength : 24);
        var fw = firewall ?? (linux ? LinuxFirewall.Inspect((firewallSnap ?? LinuxFirewall.ReadHost)(), cidr) : LinuxFirewallHint.None);

        var msgs = new List<string>();
        if (split) msgs.Add(Split);
        if (cabNotHere) msgs.Add(CabNotHere);
        if (lmNeeds && addCmd is not null) msgs.Add(LmNeedsOwn);
        else if (lmNeeds) msgs.Add("The cab and the LM can't share one address (the cab would show 21-01). Add a second IPv4 address to this PC's network adapter, then press Start LM.");
        if (fw.LikelyBlocked) msgs.Add(fw.Message);
        // [2026-12-14] Card server first: a cab it never saw is a stuck game, not a blocked port. noCabHello means the LM heard
        // nothing; it is only blamed on the firewall / a VPN when the card server did see the cab (cardServerSawCab null = not checked).
        if (cabNotSeen) { msgs.Add(NotSeen); msgs.Add(NotSeenStep); noCabHello = false; }
        else if (noCabHello)
        {
            if (cardServerSawCab == true) { msgs.Add(NoHello); msgs.Add(NoHelloStep(!linux)); }
            else msgs.Add(NoHelloUnchecked);
        }

        return new(
            cabNotHere, suggestedCab?.ToString(), currentCab, folder?.Name,
            lmNeeds, suggestedLm, addCmd, iface, prefix,
            fw, noCabHello, msgs) { CabLmSplit = split, CabNotSeen = cabNotSeen };
    }

    /// <summary>This PC's main LAN address: a real adapter with a gateway first.</summary>
    public static LmLanCandidate? PrimaryOf(IReadOnlyList<LmLanCandidate> usable) =>
        usable.Where(c => !LmLanPick.IsVirtual(c)).OrderByDescending(c => c.HasGateway).ThenBy(c => c.Order).FirstOrDefault()
        ?? usable.OrderBy(c => c.Order).FirstOrDefault();

    /// <summary>How long a running cab may go unheard by the LM before the banner speaks.</summary>
    public static readonly TimeSpan LmHelloAfter = TimeSpan.FromSeconds(12);
    /// <summary>How long a running cab may go unseen by the card server before the banner speaks (a slow first load is not a hang).</summary>
    public static readonly TimeSpan CabSeenAfter = TimeSpan.FromSeconds(30);

    /// <summary>A cab process has been up long enough, the card server has seen it, but the LM still has no cab.
    /// <paramref name="cardServerSawCabAt"/>: when a cab last registered with this Client's card server (null = never);
    /// <paramref name="registrationKnown"/> false means the caller can't tell, so only the old LM-only rule applies.</summary>
    public static bool HelloMissing(bool lmRunning, int lmCabs, bool cabRunning, DateTimeOffset? cabSince, DateTimeOffset now,
        DateTimeOffset? cardServerSawCabAt = null, bool registrationKnown = false) =>
        Hello(lmRunning, lmCabs, cabRunning, cabSince, now, cardServerSawCabAt, registrationKnown) == HelloState.LmNotHeard;

    /// <summary>[2026-12-14] The card server is checked first. A cab it never saw register this launch is <see cref="HelloState.CabNotSeen"/>
    /// (after <see cref="CabSeenAfter"/>); a cab it saw that the LM never heard is <see cref="HelloState.LmNotHeard"/> (after <see cref="LmHelloAfter"/>).</summary>
    public static HelloState Hello(bool lmRunning, int lmCabs, bool cabRunning, DateTimeOffset? cabSince, DateTimeOffset now,
        DateTimeOffset? cardServerSawCabAt = null, bool registrationKnown = false)
    {
        if (!(lmRunning && lmCabs == 0 && cabRunning && cabSince is { } t)) return HelloState.None;
        var up = now - t;
        if (!registrationKnown) return up >= LmHelloAfter ? HelloState.LmNotHeard : HelloState.None;
        if (SawCab(cardServerSawCabAt, t)) return up >= LmHelloAfter ? HelloState.LmNotHeard : HelloState.None;
        return up >= CabSeenAfter ? HelloState.CabNotSeen : HelloState.None;
    }

    /// <summary>The card server saw a cab register at or after this launch (two seconds of slack: the cab can't register before it exists,
    /// but the Client stamps its start a moment late).</summary>
    public static bool SawCab(DateTimeOffset? registeredAt, DateTimeOffset cabSince) =>
        registeredAt is { } r && r >= cabSince - TimeSpan.FromSeconds(2);

    /// <summary>Pick a free IPv4 on the same subnet (.250 first, then .249, .248, .200, then 254 down to 2, skipping the
    /// network, broadcast, .1, and addresses already on this PC or used by a cab).</summary>
    public static IPAddress? SuggestSecondary(IPAddress primary, int prefix, IReadOnlyCollection<IPAddress> used)
    {
        if (primary.AddressFamily != AddressFamily.InterNetwork) return null;
        prefix = prefix is > 0 and <= 32 ? prefix : 24;
        if (prefix >= 31) return null;
        var b = primary.GetAddressBytes();
        uint ip = (uint)((b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]);
        uint mask = prefix == 32 ? uint.MaxValue : uint.MaxValue << (32 - prefix);
        uint net = ip & mask;
        uint bcast = net | ~mask;
        var taken = new HashSet<uint> { net, bcast, net + 1, ip };
        foreach (var u in used)
        {
            if (u.AddressFamily != AddressFamily.InterNetwork) continue;
            var x = u.GetAddressBytes();
            taken.Add((uint)((x[0] << 24) | (x[1] << 16) | (x[2] << 8) | x[3]));
        }
        uint At(byte last) => (net & 0xFFFFFF00u) | last;
        foreach (var last in new byte[] { 250, 249, 248, 200, 2, 10, 20, 50 })
        {
            var cand = At(last);
            if (cand != net && cand != bcast && (cand & mask) == net && !taken.Contains(cand)) return ToIp(cand);
        }
        for (var host = bcast - 1; host > net + 1; host--)
            if (!taken.Contains(host)) return ToIp(host);
        return null;
    }

    private static IPAddress ToIp(uint v) => new(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
}
