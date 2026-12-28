using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Local.Net;

public enum LmHealthLevel { Ok, Warn, Bad }

/// <summary>One line of the stand-in LM health checklist. <see cref="Fix"/> is a stable action id the page can offer, or null.</summary>
public sealed record LmHealthItem(string Id, LmHealthLevel Level, string Message, string? Fix = null);

/// <summary>
/// [2026-11-30] A single checklist for Quick start and the Status page: is the card server up, is the stand-in LM
/// bound to its own address, do the cab folders agree, and would a cab be able to reach it. Pure: folders, adapters
/// and an LM snapshot in, a report out. Messages never include card ids or secrets; addresses are named only when
/// the operator needs them to fix something (the same rule as the existing LAN banners).
/// </summary>
public sealed record LmHealthReport(bool Ready, IReadOnlyList<LmHealthItem> Items)
{
    public bool AnyProblem => Items.Any(i => i.Level is LmHealthLevel.Bad or LmHealthLevel.Warn);
}

/// <summary>One configured cab, as the health check sees it (already-read ini values, never card data).</summary>
public sealed record LmHealthFolder(string Name, string? PcbIp, string? LmIp, string? Server, int? Seat, bool Exists = true, string? ReadProblem = null, bool Play = true);

/// <summary>Live Client / LM snapshot the health check cannot derive from folders alone.</summary>
public sealed record LmHealthSnapshot(
    bool CardServerRunning,
    string? CardServer,
    LmMode LmMode,
    LmState LmState,
    string? LmBoundIp,
    bool OtherLmOnLan,
    int CabsHeard,
    bool CabRunning,
    DateTimeOffset? CabSince,
    DateTimeOffset Now,
    LinuxFirewallHint? LinuxFirewall = null,
    WindowsFirewallHint? WindowsFirewall = null,
    bool SharedIpReuse = false,
    bool ShareHookMissing = false,
    IReadOnlyCollection<int>? GamePorts = null,
    string? CabOnlineProblem = null,
    DateTimeOffset? CabRegisteredAt = null,
    bool CabRegisteredKnown = false,
    bool IgnoreOtherLms = false);

public static class LmHealthCheck
{
    public const string FixRestartCardServer = "restart_card_server";
    public const string FixStartLm = "start_lm";
    public const string FixUnifyLmIp = "unify_lm_ip";
    public const string FixAssignIps = "assign_ips";
    public const string FixWriteServer = "write_server";
    public const string FixAssignSeats = "assign_seats";
    public const string FixFirewall = "apply_firewall";
    public const string FixRecheck = "recheck";

    public const string MultiShareOk = "The stand-in LM shares one cab's address; every other cab has its own.";
    public const string MultiShareStart = "The stand-in LM is set to share one cab's address. Start the stand-in LM.";
    public const string LmNotOnThisPc = "The cabs look for an LM address that isn't on this PC. Press Fix to update the game folders.";
    /// <summary>[2026-12-09] A cab's address is a VPN's (Radmin, Hamachi, Tailscale range).</summary>
    public const string VpnCab = "A cab is set to a VPN address (Radmin, Hamachi or similar), which other players can't reach. Press Fix and the Client moves it to your real network address.";
    public static string UnreadableFolder(string name, string why) => $"{name} couldn't be read: {why}";

    public static LmHealthReport Run(
        IReadOnlyList<LmHealthFolder> folders,
        IReadOnlyList<LmLanCandidate> adapters,
        LmHealthSnapshot snap,
        bool thisPcOnly = false,
        bool windows = false)
    {
        // [2026-12-04] Only the folders ticked to launch with Play are checked (none ticked means none count): an unticked cab is not in play.
        folders = folders.Where(f => f.Play).ToList();
        var items = new List<LmHealthItem>();
        var usable = adapters.Where(c => thisPcOnly ? LoopbackUsable(c) : LmLanPick.Usable(c)).ToList();
        if (thisPcOnly && usable.Count == 0)
            usable = adapters.Where(LoopbackUsable).ToList();
        var local = usable.Select(c => c.Address.ToString()).ToHashSet(StringComparer.Ordinal);
        // Loopback /8: binding 127.0.0.2 works when 127.0.0.1/8 is present, even if .2 itself is not listed.
        var loopbackPresent = adapters.Any(c => c.IsUp && IPAddress.IsLoopback(c.Address));
        bool OnThisPc(string? ip)
        {
            var a = LmLanPick.ParseV4(ip);
            if (a is null) return false;
            if (local.Contains(a.ToString())) return true;
            return thisPcOnly && loopbackPresent && IPAddress.IsLoopback(a);
        }

        items.Add(snap.CardServerRunning
            ? new("card_server", LmHealthLevel.Ok, "The card server is running.")
            : new("card_server", LmHealthLevel.Bad, "The card server isn't running, so cabs can't sign in or start.", FixRestartCardServer));

        var standIn = snap.LmMode is LmMode.Local or LmMode.Relay;
        if (snap.LmMode == LmMode.Off)
            items.Add(new("lm_running", LmHealthLevel.Warn, "The built-in LM is Off. Cabs will have no LM unless one is running elsewhere.", FixStartLm));
        else if (!snap.IgnoreOtherLms && (snap.OtherLmOnLan || snap.LmState == LmState.Blocked))
            items.Add(new("other_lm", LmHealthLevel.Bad, "Another LM is already running on this network, so the built-in LM stays off (two LMs make cabs show 21-11). Close the other one, or keep using it.", FixRecheck));
        else if (!standIn && snap.LmState != LmState.Running)
            items.Add(new("lm_running", LmHealthLevel.Warn, "The built-in stand-in LM isn't the one in use. Start it, or keep the LM you picked in Settings.", FixStartLm));
        else if (snap.LmState == LmState.Running)
            items.Add(new("lm_running", LmHealthLevel.Ok, standIn ? "The stand-in LM is running." : "An LM is running."));
        else if (snap.LmState == LmState.Error)
            items.Add(new("lm_running", LmHealthLevel.Bad, "The LM isn't ready (" + snap.LmState.ToString().ToLowerInvariant() + "). Check Settings → Stand-in LM, then try again.", FixStartLm));
        else if (snap.LmState == LmState.Checking)
            items.Add(new("lm_running", LmHealthLevel.Warn, "The LM is still checking the network. Wait a moment, then check again.", FixRecheck));
        else
            items.Add(new("lm_running", LmHealthLevel.Bad, "The stand-in LM isn't running. Start it after the addresses are in place.", FixStartLm));

        // Only folders that exist and can be read count: a leftover, missing, or unused (already dropped by Play) cab
        // must not turn a one-cab stand-in setup into a "two cabs share an IP" problem.
        var readyCabs = folders.Where(f => f.Exists && f.ReadProblem is null).ToList();
        var cabIps = readyCabs.Select(f => LmLanPick.ParseV4(f.PcbIp)?.ToString()).OfType<string>().ToList();
        var bound = LmLanPick.ParseV4(snap.LmBoundIp)?.ToString();
        var sharePcb = readyCabs.Count == 1 ? LmLanPick.ParseV4(readyCabs[0].PcbIp)?.ToString() : null;
        var shareLmIni = readyCabs.Count == 1 ? LmLanPick.ParseV4(readyCabs[0].LmIp)?.ToString() : null;
        // [2026-12-05] Several cabs on Windows: the stand-in may share the address of exactly one of them (that cab's
        // lmnfig.ini names it too); every other cab keeps its own address.
        var multiShare = false;
        if (windows && readyCabs.Count > 1)
        {
            var lmAgreed = readyCabs.Select(f => LmLanPick.ParseV4(f.LmIp)?.ToString()).Distinct().ToList();
            var candidate = bound ?? (lmAgreed.Count == 1 ? lmAgreed[0] : null);
            var users = candidate is null ? new List<LmHealthFolder>() : readyCabs.Where(f => LmLanPick.ParseV4(f.PcbIp)?.ToString() == candidate).ToList();
            if (users.Count == 1 && LmLanPick.ParseV4(users[0].LmIp)?.ToString() == candidate)
            {
                sharePcb = candidate;
                shareLmIni = candidate;
                multiShare = true;
            }
        }
        // Stand-in LM (Local) with one cab may share this PC's address. Official / Relay / Lite / Custom, and
        // multi-cab setups on this PC, still need a distinct LM address.
        var allowShare = snap.LmMode == LmMode.Local && sharePcb is not null && (bound is not null ? sharePcb == bound : shareLmIni is not null && sharePcb == shareLmIni);
        // [2026-12-03] Single IP on Linux: the cab's hook needs LmDiscoveryAltPort, or the cab never reaches the LM on its address.
        if (allowShare && snap.ShareHookMissing)
            items.Add(new("lm_own_address", LmHealthLevel.Bad, SingleIpShare.NoHookKey, FixUnifyLmIp));
        else if (snap.LmState == LmState.Running && bound is not null)
        {
            if (cabIps.Contains(bound) && allowShare)
                items.Add(new("lm_own_address", LmHealthLevel.Ok, multiShare ? MultiShareOk : "The stand-in LM and this cab use this PC's network address."));
            else if (cabIps.Contains(bound))
                items.Add(new("lm_own_address", LmHealthLevel.Bad, "The LM is bound to a cab's own address. That cab may show 21-01. Give the LM its own IPv4, then start it again.", FixAssignIps));
            else
                items.Add(new("lm_own_address", LmHealthLevel.Ok, "The LM is bound to its own address, not a cab's."));
        }
        else if (standIn && snap.LmMode != LmMode.Off && !snap.OtherLmOnLan && allowShare)
            items.Add(new("lm_own_address", LmHealthLevel.Warn, multiShare ? MultiShareStart : "The stand-in LM and this cab are set to this PC's network address. Start the stand-in LM.", FixStartLm));
        else if (standIn && snap.LmMode != LmMode.Off && !snap.OtherLmOnLan)
            items.Add(new("lm_own_address", LmHealthLevel.Warn, "The LM doesn't have its own address yet. Add a second IPv4 (or use This PC only), then start the stand-in LM.", FixAssignIps));

        // [2026-12-02 item 27] A listed folder that can't be read is said by name, never as "no folders".
        var unreadable = folders.Where(f => f.ReadProblem is not null).ToList();
        if (unreadable.Count > 0)
            items.Add(new("folders_read", LmHealthLevel.Bad, UnreadableFolder(unreadable[0].Name, unreadable[0].ReadProblem!), FixRecheck));
        bool LmHere(string ip) => OnThisPc(ip) || (loopbackPresent && LmLanPick.ParseV4(ip) is { } a && IPAddress.IsLoopback(a));
        var lmIni = folders.Where(f => f.ReadProblem is null).Select(f => LmLanPick.ParseV4(f.LmIp)?.ToString()).OfType<string>().Distinct().ToList();
        if (folders.Count > 0 && unreadable.Count == folders.Count)
            { /* said above */ }
        else if (folders.Count == 0)
            items.Add(new("lm_ini_agrees", LmHealthLevel.Warn, "No game folders are listed yet. Add a cab folder so the Client can write the LM address the cab will look for.", FixAssignIps));
        else if (lmIni.Count == 0)
            items.Add(new("lm_ini_agrees", LmHealthLevel.Warn, "The cab folders have no LM address in lmnfig.ini. Write one (the files are backed up first).", FixUnifyLmIp));
        else if (lmIni.Count > 1)
            items.Add(new("lm_ini_agrees", LmHealthLevel.Bad, "The game folders disagree on the LM address in lmnfig.ini. Set them all to one address on this PC (previewed and backed up first).", FixUnifyLmIp));
        else if (standIn && !LmHere(lmIni[0]))
            items.Add(new("lm_ini_agrees", LmHealthLevel.Bad, LmNotOnThisPc, FixUnifyLmIp));
        else if (bound is not null && lmIni[0] != bound)
            items.Add(new("lm_ini_agrees", LmHealthLevel.Warn, "The LM address in lmnfig.ini doesn't match the address the stand-in LM is using. Set the folders to that address, then the cabs will find it.", FixUnifyLmIp));
        else
            items.Add(new("lm_ini_agrees", LmHealthLevel.Ok, "Every cab folder's lmnfig.ini points at the same LM address."));

        var existing = folders.Where(f => f.Exists && f.ReadProblem is null).ToList();
        var pcbValues = existing.Select(f => (f.Name, Ip: LmLanPick.ParseV4(f.PcbIp)?.ToString())).ToList();
        var missingPcb = existing.Where(f => string.IsNullOrWhiteSpace(f.PcbIp) || LmLanPick.ParseV4(f.PcbIp) is null).Select(f => f.Name).ToList();
        var notHere = pcbValues.Where(x => x.Ip is not null && !OnThisPc(x.Ip)).Select(x => x.Name).ToList();
        var dups = pcbValues.Where(x => x.Ip is not null).GroupBy(x => x.Ip, StringComparer.Ordinal).Where(g => g.Count() > 1).ToList();
        var clashLm = bound is not null && pcbValues.Any(x => x.Ip == bound) && !allowShare;
        if (existing.Count == 0)
            items.Add(new("cab_ips", LmHealthLevel.Warn, "No cab folder is ready yet, so there is no cab IP to check.", FixAssignIps));
        else if (existing.Any(f => CabIpRepair.IsVpnAddress(f.PcbIp)))
            items.Add(new("cab_ips", LmHealthLevel.Bad, VpnCab, FixAssignIps));
        else if (dups.Count > 0 || clashLm || missingPcb.Count > 0 || notHere.Count > 0)
        {
            var bits = new List<string>();
            if (dups.Count > 0) bits.Add("two cabs share the same IP");
            if (clashLm) bits.Add("a cab uses the LM's address (21-01)");
            if (missingPcb.Count > 0) bits.Add("a folder has no cab IP");
            if (notHere.Count > 0) bits.Add("a cab IP isn't an address of this PC");
            items.Add(new("cab_ips", LmHealthLevel.Bad, "The cab IPs aren't ready: " + string.Join("; ", bits) + ". Each cab needs its own address on this PC, different from the LM.", FixAssignIps));
        }
        else if (allowShare)
            items.Add(new("cab_ips", LmHealthLevel.Ok, multiShare ? MultiShareOk : "The stand-in LM and this cab use this PC's network address."));
        else
            items.Add(new("cab_ips", LmHealthLevel.Ok, "Each cab has its own IP on this PC, different from the LM."));

        var expectedPort = PortOf(snap.CardServer) ?? 28080;
        var serverBad = new List<string>();
        foreach (var f in existing)
        {
            var n = GameOptions.NormalizeServer(f.Server);
            if (n is null) { serverBad.Add(f.Name); continue; }
            // [2026-12-05] A cab routed to another matchmaking server uses one of this Client's extra game ports: that is this Client too.
            if (!ServerPointsHere(n, expectedPort, local, thisPcOnly)
                && !(snap.GamePorts ?? Array.Empty<int>()).Any(p => p != expectedPort && ServerPointsHere(n, p, local, thisPcOnly)))
                serverBad.Add(f.Name);
        }
        if (existing.Count == 0)
            items.Add(new("server_url", LmHealthLevel.Warn, "No cab folder is ready, so the card server address isn't set yet.", FixWriteServer));
        else if (serverBad.Count > 0)
            items.Add(new("server_url", LmHealthLevel.Bad, "A cab's Server= address doesn't point at this Client. It should be this PC (usually 127.0.0.1 and this Client's card server port). The change is previewed and backed up first.", FixWriteServer));
        else
            items.Add(new("server_url", LmHealthLevel.Ok, "Each cab's Server= address points at this Client."));

        var seats = existing.Select(f => f.Seat).ToList();
        var seatDups = seats.OfType<int>().GroupBy(s => s).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        var missingSeat = existing.Where(f => f.Seat is null or < 1 or > 16).Select(f => f.Name).ToList();
        if (existing.Count == 0)
            items.Add(new("seats", LmHealthLevel.Warn, "No cab folder is ready, so seats aren't assigned yet.", FixAssignSeats));
        else if (seatDups.Count > 0 || missingSeat.Count > 0)
            items.Add(new("seats", LmHealthLevel.Bad, seatDups.Count > 0
                ? "Two cabs have the same cab number (seat). Each cab needs its own TERMINAL No."
                : "A cab has no seat (TERMINAL No.). Give each cab its own number from 1 to 16.", FixAssignSeats));
        else
            items.Add(new("seats", LmHealthLevel.Ok, "Each cab has its own seat (TERMINAL No.)."));

        var fwLinux = snap.LinuxFirewall;
        var fwWin = snap.WindowsFirewall;
        if (allowShare && snap.LmState == LmState.Running && snap.CabsHeard > 0)
            items.Add(new("firewall", LmHealthLevel.Ok, "The cab reached the LM, so the firewall isn't in the way."));
        else if (fwLinux is { LikelyBlocked: true })
            items.Add(new("firewall", LmHealthLevel.Bad, fwLinux.Message, FixFirewall));
        else if (fwWin is { LikelyBlocked: true })
            items.Add(new("firewall", LmHealthLevel.Bad, fwWin.Message, FixFirewall));
        else if (fwWin is { Unknown: true })
            items.Add(new("firewall", LmHealthLevel.Warn, fwWin.Message, FixFirewall));
        else
            items.Add(new("firewall", LmHealthLevel.Ok, "The firewall does not look like it will block the LM's UDP ports."));

        if (snap.IgnoreOtherLms && items.All(i => i.Id != "other_lm"))
            items.Add(new("other_lm", LmHealthLevel.Ok, "Other LMs on this network are ignored. The built-in LM stays on. A cab that hears two LMs can still show 21-11."));
        else if (snap.OtherLmOnLan && items.All(i => i.Id != "other_lm"))
            items.Add(new("other_lm", LmHealthLevel.Bad, "Another LM is already running on this network (two LMs make cabs show 21-11). Close the other one, or keep using it.", FixRecheck));
        else if (!snap.OtherLmOnLan && snap.LmState != LmState.Blocked)
            items.Add(new("other_lm", LmHealthLevel.Ok, "No other LM is answering on this network."));

        // [2026-12-03] Single IP: green only once the cab has really found the LM (both share one address, so nothing else proves it).
        // [2026-12-14] The card server is asked first: a cab it never saw register is a game that hasn't come up (stuck loading, or held by
        // security software), which no firewall rule fixes. Only a cab it did see that the LM never heard gets the firewall / VPN advice.
        var hello = LanSetupHint.Hello(snap.LmState == LmState.Running, snap.CabsHeard, snap.CabRunning, snap.CabSince, snap.Now, snap.CabRegisteredAt, snap.CabRegisteredKnown);
        var sawCab = snap.CabRegisteredKnown && snap.CabSince is { } since0 && LanSetupHint.SawCab(snap.CabRegisteredAt, since0);
        if (allowShare && snap.LmState == LmState.Running && snap.CabsHeard > 0)
            items.Add(new("cab_hello", LmHealthLevel.Ok, SingleIpShare.CabFound));
        else if (hello == LanSetupHint.HelloState.CabNotSeen)
            items.Add(new("cab_hello", LmHealthLevel.Bad, LanSetupHint.NotSeen + " " + LanSetupHint.NotSeenStep, FixRecheck));
        else if (allowShare && hello == LanSetupHint.HelloState.LmNotHeard)
            items.Add(new("cab_hello", LmHealthLevel.Bad, sawCab ? SingleIpShare.NoLmHello(windows) : SingleIpShare.NoCabHello, FixUnifyLmIp));
        else if (allowShare && snap.LmState == LmState.Running)
            items.Add(new("cab_hello", LmHealthLevel.Warn, SingleIpShare.WaitingForCab));
        else if (hello == LanSetupHint.HelloState.LmNotHeard)
            items.Add(new("cab_hello", LmHealthLevel.Bad, sawCab ? LanSetupHint.NoHello + " " + LanSetupHint.NoHelloStep(windows) : LanSetupHint.NoHelloUnchecked, FixFirewall));
        else if (snap.LmState == LmState.Running && snap.CabsHeard > 0)
            items.Add(new("cab_hello", LmHealthLevel.Ok, "The LM has heard from a cab."));
        else
            items.Add(new("cab_hello", LmHealthLevel.Ok, "No cab is waiting on the LM yet. After Play, this line checks that the LM heard the cab (a miss often means the firewall blocked UDP)."));

        // [2026-12-09] The cab booted but can't reach the matchmaker's network check from its address, so it would never queue for Online.
        if (!string.IsNullOrWhiteSpace(snap.CabOnlineProblem))
            items.Add(new("cab_online", LmHealthLevel.Bad, snap.CabOnlineProblem!, FixRecheck));

        var ready = items.All(i => i.Level == LmHealthLevel.Ok);
        return new LmHealthReport(ready, items);
    }

    public static bool LoopbackUsable(LmLanCandidate c) =>
        c.IsUp && c.Address.AddressFamily == AddressFamily.InterNetwork && IPAddress.IsLoopback(c.Address);

    public static int? PortOf(string? server)
    {
        var n = GameOptions.NormalizeServer(server);
        if (n is null) return null;
        var i = n.LastIndexOf(':');
        return i > 0 && int.TryParse(n[(i + 1)..], out var p) ? p : 28080;
    }

    public static bool ServerPointsHere(string normalized, int port, IReadOnlyCollection<string> localIps, bool thisPcOnly)
    {
        var i = normalized.LastIndexOf(':');
        if (i <= 0) return false;
        if (!int.TryParse(normalized[(i + 1)..], out var p) || p != port) return false;
        var host = normalized[..i];
        if (host.Equals("127.0.0.1", StringComparison.Ordinal) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (IPAddress.TryParse(host, out var a) && IPAddress.IsLoopback(a)) return true;
        if (thisPcOnly) return false;
        return localIps.Contains(host);
    }
}
