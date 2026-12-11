using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Local.Net;

public enum LmNetworkMode { Lan, ThisPcOnly, SingleIp }

public sealed record QuickFolderIn(string Path, string Name, bool Listed, string? PcbIp, string? LmIp, string? Server, int? Seat);

public sealed record QuickFolderPlan(string Path, string Name, bool AlreadyListed, int Seat, string PcbIp, string LmIp, string Server, bool IpChanged, bool SeatChanged, bool ServerChanged);

public sealed record QuickStartPlan(
    LmNetworkMode Mode,
    string? Adapter,
    int Prefix,
    string LmIp,
    string Server,
    IReadOnlyList<QuickFolderPlan> Folders,
    IReadOnlyList<string> AddressesToAdd,
    bool AdminNeeded,
    bool FirewallLikelyBlocked,
    IReadOnlyList<string> FirewallCommands,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> Problems,
    bool ConvertDhcp,
    bool Windows = false,
    bool SharedIpReuse = false,
    bool DhcpConvertNeeded = false)
{
    public bool CanApply => Problems.Count == 0 && Folders.Count > 0;
    public bool ElevateAddresses => Windows && AddressesToAdd.Count > 0;
}

/// <summary>
/// [2026-11-30] Pure planner for Quick start: pick LAN vs this-PC-only, assign unique seats and IPs, and list
/// the adapter and firewall work that apply will do. No files or adapters are changed here.
/// </summary>
public static class LmQuickStart
{
    public const string LoopbackLm = "127.0.0.2";
    public const string ThisPcHost = "127.0.0.1";

    public const string SingleIpNote =
        "The stand-in LM and this cab use this PC's network address. No extra address is added.";
    public const string SingleIpRiskNote =
        "The stand-in LM and this cab use this PC's network address. No extra address is added.";
    public const string SingleIpOnlyOneCab =
        "A shared network address only works with one cab on this PC. With two or more cabs, each one needs its own address.";

    public const string AdminWarnWinAddr =
        "Windows will ask for administrator rights once (one UAC prompt). That's needed to add the LM and cab addresses to this PC's network adapter; they stay after a reboot. The Client itself stays unelevated. If you decline the prompt, nothing is changed and you can try again.";
    public const string AdminWarnWinAddrDhcp =
        "Windows will ask for administrator rights once (one UAC prompt). That's needed to add the LM and cab addresses to this PC's network adapter (they stay after a reboot), and to switch this adapter from DHCP to the same address as a fixed one, with the same gateway and DNS, so the extra addresses can be added. Your connection may drop briefly. Off puts DHCP back. The Client itself stays unelevated. If you decline the prompt, nothing is changed and you can try again.";
    public const string AdminWarnWinFw =
        "Windows will ask for administrator rights once (one UAC prompt). That's needed to add a scoped firewall allow rule for the LM's UDP ports. The Client itself stays unelevated. If you decline the prompt, nothing is changed and you can try again.";
    public const string AdminWarnWinBoth =
        "Windows will ask for administrator rights twice (possibly two UAC prompts). The first is to add the LM and cab addresses to this PC's network adapter; they stay after a reboot. The second is to add a scoped firewall allow rule for the LM's UDP ports. The Client itself stays unelevated. If you decline a prompt, nothing is changed and you can try again.";
    public const string AdminWarnWinBothDhcp =
        "Windows will ask for administrator rights twice (possibly two UAC prompts). The first is to add the LM and cab addresses to this PC's network adapter (they stay after a reboot), and to switch this adapter from DHCP to the same address as a fixed one, with the same gateway and DNS, so the extra addresses can be added. Your connection may drop briefly. Off puts DHCP back. The second is to add a scoped firewall allow rule for the LM's UDP ports. The Client itself stays unelevated. If you decline a prompt, nothing is changed and you can try again.";
    public const string AdminWarnLinuxFw =
        "Linux will ask for your system password once (one pkexec prompt). That's needed to add a scoped firewall allow rule for the LM's UDP ports. The Client itself stays unelevated. If you decline the prompt, nothing is changed and you can try again.";
    public const string AdminWarnLinuxFwAddrs =
        "Linux will ask for your system password once (one pkexec prompt). That's needed to add a scoped firewall allow rule for the LM's UDP ports. Adding the extra addresses usually doesn't need a password. The Client itself stays unelevated. If you decline the prompt, nothing is changed and you can try again.";

    /// <summary>Shown when Windows would convert a DHCP adapter and the player has not confirmed the brief drop yet.</summary>
    public const string ConfirmDhcpNeeded =
        "Tick the box to confirm your connection may drop briefly, then set up these folders.";

    /// <summary>
    /// How many elevated prompts apply will show for the current selection: Windows address add, firewall apply, or both.
    /// Linux address add usually needs no prompt (NetworkManager). Returns 0 when no elevated step will run.
    /// </summary>
    public static int AdminPromptCount(bool windows, bool addAddresses, bool applyFirewall)
    {
        var n = 0;
        if (windows && addAddresses) n++;
        if (applyFirewall) n++;
        return n;
    }

    /// <summary>
    /// User-facing warning shown on the Quick start preview before Apply. Null when no elevated step will run.
    /// <paramref name="addAddresses"/> is true when apply will add adapter addresses (any OS);
    /// they only elevate on Windows. <paramref name="applyFirewall"/> is true when the user confirmed
    /// the firewall rule and the firewall is likely blocked.
    /// </summary>
    public static string? AdminWarning(bool windows, bool addAddresses, bool applyFirewall, bool convertDhcp)
    {
        var addr = windows && addAddresses;
        var fw = applyFirewall;
        if (!addr && !fw) return null;
        if (windows && addr && fw && convertDhcp) return AdminWarnWinBothDhcp;
        if (windows && addr && fw) return AdminWarnWinBoth;
        if (windows && addr && convertDhcp) return AdminWarnWinAddrDhcp;
        if (windows && addr) return AdminWarnWinAddr;
        if (windows && fw) return AdminWarnWinFw;
        if (!windows && fw && addAddresses) return AdminWarnLinuxFwAddrs;
        if (!windows && fw) return AdminWarnLinuxFw;
        return null;
    }

    public static string? AdminWarning(QuickStartPlan p, bool applyFirewall) =>
        AdminWarning(p.Windows, p.AddressesToAdd.Count > 0, applyFirewall && p.FirewallLikelyBlocked, p.DhcpConvertNeeded || p.ConvertDhcp);

    /// <summary>i18n key for <see cref="AdminWarning(QuickStartPlan, bool)"/>, or null when no elevated step will run.</summary>
    public static string? AdminWarningKey(QuickStartPlan p, bool applyFirewall)
    {
        var text = AdminWarning(p, applyFirewall);
        if (text is null) return null;
        if (text == AdminWarnWinBothDhcp) return "setup.admin_prompt_win_both_dhcp";
        if (text == AdminWarnWinBoth) return "setup.admin_prompt_win_both";
        if (text == AdminWarnWinAddrDhcp) return "setup.admin_prompt_win_addr_dhcp";
        if (text == AdminWarnWinAddr) return "setup.admin_prompt_win_addr";
        if (text == AdminWarnWinFw) return "setup.admin_prompt_win_fw";
        if (text == AdminWarnLinuxFwAddrs) return "setup.admin_prompt_linux_fw_addrs";
        if (text == AdminWarnLinuxFw) return "setup.admin_prompt_linux_fw";
        return null;
    }

    public static int AdminPromptCount(QuickStartPlan p, bool applyFirewall) =>
        AdminPromptCount(p.Windows, p.AddressesToAdd.Count > 0, applyFirewall && p.FirewallLikelyBlocked);

    /// <summary>First-run default: one cab shares this PC's network address; two or more cabs use "Also other cabinets on my network".
    /// "Only this computer" (loopback 127.0.0.x) is never the default: the game cannot bind those addresses.</summary>
    public static LmNetworkMode DefaultMode(IReadOnlyList<LmLanCandidate> adapters) => DefaultMode(adapters, 0);

    /// <summary>One cab uses this PC's existing address (Single IP). Several cabs use LAN mode. With no network, Single IP
    /// is still the plan (apply then explains that a network is needed). Never defaults to loopback.</summary>
    public static LmNetworkMode DefaultMode(IReadOnlyList<LmLanCandidate> adapters, int folderCount) =>
        folderCount >= 2 && adapters.Any(LmLanPick.Usable) ? LmNetworkMode.Lan : LmNetworkMode.SingleIp;

    public const string LabelThisPcOnly = "Only this computer";
    public const string LabelLan = "Also other cabinets on my network";
    public const string LabelSingleIp = "This computer, one cab";
    public static string Label(LmNetworkMode m) => m switch { LmNetworkMode.Lan => LabelLan, LmNetworkMode.SingleIp => LabelSingleIp, _ => LabelThisPcOnly };

    public static QuickStartPlan Plan(
        IReadOnlyList<QuickFolderIn> folders,
        IReadOnlyList<LmLanCandidate> adapters,
        string cardServer,
        LmNetworkMode? mode = null,
        LinuxFirewallHint? linuxFirewall = null,
        WindowsFirewallHint? windowsFirewall = null,
        bool windows = false,
        bool adapterDhcp = false,
        string? preferredLm = null,
        bool confirmDhcp = true)
    {
        adapters = LmLanPick.WithoutVpn(adapters);   // [2026-12-09] a cab or LM address is never a VPN address
        var problems = new List<string>();
        var notes = new List<string>();
        var chosen = mode ?? DefaultMode(adapters, folders.Count);
        // Saved or typed "Only this computer" is folded so no plan ever writes 127.0.0.x (the game cannot bind those).
        // One cab shares this PC's address; several cabs get real adapter IPs the same way LAN mode does.
        if (chosen == LmNetworkMode.ThisPcOnly)
            chosen = folders.Count == 1 ? LmNetworkMode.SingleIp : LmNetworkMode.Lan;
        var server = GameOptions.NormalizeServer(cardServer) ?? $"{ThisPcHost}:28080";

        if (folders.Count == 0)
            problems.Add("Tick at least one cab folder, or browse to one.");

        // [2026-12-06 first run] Cab and LM files that already work on this PC are adopted, never rewritten: a first Quick start
        // (fresh data folder) used to move working cabs to new addresses. Kept when every address is this PC's own, all cabs name
        // one LM, no two cabs share an address, and the shape matches the mode (one shared address for Single IP).
        if (folders.Count > 0 && AdoptExisting(folders, adapters, chosen, windows) is { } adopt)
        {
            var seatsTaken = new HashSet<int>();
            var kept = new List<QuickFolderPlan>();
            foreach (var f in folders)
            {
                var seat = KeepSeat(f.Seat, seatsTaken) ?? NextSeat(seatsTaken);
                seatsTaken.Add(seat);
                kept.Add(new(f.Path, f.Name, f.Listed, seat, adopt.Cabs[kept.Count], adopt.Lm, server,
                    false, f.Seat != seat, !SameServer(f.Server, server)));
            }
            var keptShare = chosen == LmNetworkMode.SingleIp && kept.Count == 1 && kept[0].PcbIp == adopt.Lm;
            // The firewall check is the same as for any plan (Single IP: none needed).
            var kfLinux = chosen == LmNetworkMode.SingleIp ? LinuxFirewallHint.None : linuxFirewall ?? LinuxFirewallHint.None;
            var kfWin = chosen == LmNetworkMode.SingleIp ? WindowsFirewallHint.None : windowsFirewall ?? WindowsFirewallHint.None;
            var kfBlocked = kfLinux.LikelyBlocked || kfWin.LikelyBlocked || kfWin.Unknown;
            var kfCmds = kfLinux.LikelyBlocked ? kfLinux.Commands : (kfWin.LikelyBlocked || kfWin.Unknown) ? kfWin.Commands : Array.Empty<string>();
            var keptNotes = new List<string> { AdoptedNote };
            if (kfBlocked)
                keptNotes.Add("The firewall may block the LM's UDP ports. After you confirm, Quick start can add a scoped allow rule (one administrator or system-password prompt).");
            return new QuickStartPlan(chosen, adopt.Adapter, adopt.Prefix, adopt.Lm, server, kept, Array.Empty<string>(), kfBlocked, kfBlocked,
                kfCmds, keptNotes, Array.Empty<string>(), false, windows, keptShare);
        }

        string lmIp;
        string? adapter = null;
        var prefix = 24;
        var toAdd = new List<string>();
        var planned = new List<QuickFolderPlan>();
        var usedIps = new HashSet<string>(StringComparer.Ordinal);
        var usedSeats = new HashSet<int>();

        if (chosen == LmNetworkMode.SingleIp)
        {
            if (folders.Count != 1)
                problems.Add(SingleIpOnlyOneCab);
            var usable = adapters.Where(LmLanPick.Usable).ToList();
            var primary = LanSetupHint.PrimaryOf(usable);
            if (primary is null)
            {
                problems.Add("This PC isn't on a network. Connect it, then try again.");
                lmIp = "";
            }
            else
            {
                // [2026-12-03] Reuse the current setup: a cab that already shares one of this PC's addresses with the LM keeps it.
                var keep = folders.Count == 1 && LmLanPick.ParseV4(folders[0].PcbIp) is { } cur && SameIp(folders[0].PcbIp, folders[0].LmIp)
                    ? usable.FirstOrDefault(c => c.Address.Equals(cur)) : null;
                var use = keep ?? primary;
                adapter = use.Interface;
                prefix = use.PrefixLength is > 0 and <= 32 ? use.PrefixLength : 24;
                lmIp = use.Address.ToString();
                foreach (var f in folders)
                {
                    var seat = KeepSeat(f.Seat, usedSeats) ?? NextSeat(usedSeats);
                    usedSeats.Add(seat);
                    var pcb = lmIp;
                    planned.Add(new(f.Path, f.Name, f.Listed, seat, pcb, lmIp, server,
                        !SameIp(f.PcbIp, pcb) || !SameIp(f.LmIp, lmIp), f.Seat != seat, !SameServer(f.Server, server)));
                }
                notes.Add(SingleIpNote);
            }
        }
        else
        {
            var usable = adapters.Where(LmLanPick.Usable).ToList();
            var primary = LanSetupHint.PrimaryOf(usable);
            if (primary is null)
            {
                problems.Add("This PC isn't on a network. Connect it, then try again.");
                lmIp = "";
            }
            else
            {
                adapter = primary.Interface;
                prefix = primary.PrefixLength is > 0 and <= 32 ? primary.PrefixLength : 24;
                var local = usable.Select(c => c.Address.ToString()).ToHashSet(StringComparer.Ordinal);
                // Keep unique existing cab IPs that are already on this subnet (and not the one we'll need for the LM).
                var reserved = new HashSet<string>(StringComparer.Ordinal);
                foreach (var f in folders)
                {
                    var ip = LmLanPick.ParseV4(f.PcbIp)?.ToString();
                    if (ip is null) continue;
                    if (!LmLanPick.OnSubnet(IPAddress.Parse(ip), primary.Address, prefix)) continue;
                    if (!reserved.Add(ip)) continue; // duplicate: assign later
                }

                lmIp = PickLanLm(folders, primary.Address, prefix, reserved, local, preferredLm, usable) ?? "";
                if (lmIp.Length == 0)
                    problems.Add("Couldn't find a free address on this network for the LM.");
                else
                    reserved.Add(lmIp);

                var taken = new HashSet<string>(StringComparer.Ordinal);
                if (lmIp.Length > 0) taken.Add(lmIp);
                foreach (var f in folders)
                {
                    var seat = KeepSeat(f.Seat, usedSeats) ?? NextSeat(usedSeats);
                    usedSeats.Add(seat);
                    string pcb;
                    var existing = LmLanPick.ParseV4(f.PcbIp)?.ToString();
                    if (existing is not null && !taken.Contains(existing) && existing != lmIp
                        && LmLanPick.OnSubnet(IPAddress.Parse(existing), primary.Address, prefix)
                        && folders.Count(x => SameIp(x.PcbIp, existing)) == 1)
                    {
                        pcb = existing;
                    }
                    // [2026-12-02 auto network] A cab address that isn't usable on this network (an old network's, or one used twice)
                    // takes this PC's own current address when it is free, so the first cab follows the network by itself.
                    else if (!taken.Contains(primary.Address.ToString()) && primary.Address.ToString() != lmIp
                             && (existing is null || existing == primary.Address.ToString() || !reserved.Contains(primary.Address.ToString())))
                    {
                        pcb = primary.Address.ToString();
                    }
                    else
                    {
                        // Prefer an unused address this PC already has on this subnet, so a loopback cab can move with no administrator prompt.
                        var already = usable.Select(c => c.Address.ToString()).FirstOrDefault(ip =>
                            !taken.Contains(ip) && ip != lmIp && LmLanPick.OnSubnet(IPAddress.Parse(ip), primary.Address, prefix));
                        if (already is not null) pcb = already;
                        else
                        {
                            var next = NewCabSlots.Ips(primary.Address.ToString(), taken, 1);
                            if (next.Count == 0) { problems.Add("Couldn't find a free cab address on this network for " + f.Name + "."); pcb = existing ?? ""; }
                            else pcb = next[0];
                        }
                    }
                    if (pcb.Length > 0) taken.Add(pcb);
                    planned.Add(new(f.Path, f.Name, f.Listed, seat, pcb, lmIp, server,
                        !SameIp(f.PcbIp, pcb) || !SameIp(f.LmIp, lmIp), f.Seat != seat, !SameServer(f.Server, server)));
                }

                foreach (var ip in planned.Select(p => p.PcbIp).Concat(new[] { lmIp }).Where(ip => ip.Length > 0).Distinct())
                    if (!local.Contains(ip)) toAdd.Add(ip);

                if (toAdd.Count > 0)
                {
                    notes.Add(windows
                        ? "The missing addresses are added to this PC's adapter (one administrator prompt). They stay after a reboot. The Client itself is not run as administrator."
                        : "The missing addresses are added to your network connection in NetworkManager (usually no password) and stay after a reboot.");
                    if (windows && adapterDhcp)
                    {
                        notes.Add("This adapter gets its address from the router (DHCP). Windows will switch it to the same address as a fixed one, with the same gateway and DNS, so the extra addresses can be added. Your connection may drop briefly. Off puts DHCP back.");
                    }
                }
            }
        }

        var fwLinux = linuxFirewall ?? LinuxFirewallHint.None;
        var fwWin = windowsFirewall ?? WindowsFirewallHint.None;
        // [2026-12-03] Single IP: the cab and the LM are on this PC. No firewall rule and no admin prompt.
        if (chosen == LmNetworkMode.SingleIp) { fwLinux = LinuxFirewallHint.None; fwWin = WindowsFirewallHint.None; }
        var fwBlocked = fwLinux.LikelyBlocked || fwWin.LikelyBlocked || fwWin.Unknown;
        var fwCmds = fwLinux.LikelyBlocked ? fwLinux.Commands
            : (fwWin.LikelyBlocked || fwWin.Unknown) ? fwWin.Commands
            : Array.Empty<string>();
        if (fwBlocked)
            notes.Add("The firewall may block the LM's UDP ports. After you confirm, Quick start can add a scoped allow rule (one administrator or system-password prompt).");

        var admin = (windows && (toAdd.Count > 0 || fwBlocked)) || (!windows && fwBlocked);
        var dhcpNeeded = windows && toAdd.Count > 0 && adapterDhcp;
        if (dhcpNeeded && !confirmDhcp)
            problems.Add(ConfirmDhcpNeeded);

        if (usedSeats.Count != planned.Select(p => p.Seat).Distinct().Count())
            problems.Add("Two cabs would share the same seat.");
        var pcbDups = planned.Where(p => p.PcbIp.Length > 0).GroupBy(p => p.PcbIp).Where(g => g.Count() > 1).ToList();
        if (pcbDups.Count > 0) problems.Add("Two cabs would share the same IP.");
        if (chosen != LmNetworkMode.SingleIp && planned.Any(p => p.PcbIp.Length > 0 && p.PcbIp == p.LmIp))
            problems.Add("A cab would share the LM's address (that cab would show 21-01).");

        var share = chosen == LmNetworkMode.SingleIp && planned.Count == 1 && planned[0].PcbIp.Length > 0 && planned[0].PcbIp == (lmIp ?? "");
        return new QuickStartPlan(chosen, adapter, prefix, lmIp ?? "",
            server, planned, toAdd, admin, fwBlocked, fwCmds, notes, problems, dhcpNeeded && confirmDhcp, windows, share, dhcpNeeded);
    }

    static string? PickLanLm(IReadOnlyList<QuickFolderIn> folders, IPAddress primary, int prefix, HashSet<string> reservedCabs, HashSet<string> local, string? preferredLm, IReadOnlyList<LmLanCandidate> usable)
    {
        bool Ok(string? ip)
        {
            if (string.IsNullOrWhiteSpace(ip) || reservedCabs.Contains(ip)) return false;
            var a = LmLanPick.ParseV4(ip);
            return a is not null && !IPAddress.IsLoopback(a) && LmLanPick.OnSubnet(a, primary, prefix) && local.Contains(a.ToString());
        }
        var existing = folders.Select(f => LmLanPick.ParseV4(f.LmIp)?.ToString()).OfType<string>().Distinct();
        foreach (var ip in existing)
            if (Ok(ip)) return ip;
        if (Ok(preferredLm)) return LmLanPick.ParseV4(preferredLm)!.ToString();
        foreach (var c in usable)
        {
            var ip = c.Address.ToString();
            if (Ok(ip)) return ip;
        }
        var used = reservedCabs.Select(IPAddress.Parse).Concat(local.Select(IPAddress.Parse)).ToList();
        return LanSetupHint.SuggestSecondary(primary, prefix, used)?.ToString();
    }

    public const string AdoptedNote = "Your cab and LM addresses already work on this PC, so they are kept as they are.";

    sealed record Adopted(string Lm, IReadOnlyList<string> Cabs, string? Adapter, int Prefix);

    /// <summary>[2026-12-06] The folders' current cab and LM addresses when they already fit this PC (see
    /// <see cref="AutoNetwork.IsConsistent"/>) and the requested mode; otherwise null and the normal plan runs.</summary>
    static Adopted? AdoptExisting(IReadOnlyList<QuickFolderIn> folders, IReadOnlyList<LmLanCandidate> adapters, LmNetworkMode mode, bool windows)
    {
        var usable = adapters.Where(LmLanPick.Usable).ToList();
        if (usable.Count == 0) return null;
        var local = usable.Select(c => c.Address.ToString()).ToHashSet(StringComparer.Ordinal);
        if (!AutoNetwork.IsConsistent(folders, local, windows)) return null;
        var lm = LmLanPick.ParseV4(folders[0].LmIp)!.ToString();
        var cabs = folders.Select(f => LmLanPick.ParseV4(f.PcbIp)!.ToString()).ToList();
        if (mode == LmNetworkMode.SingleIp && !(cabs.Count == 1 && cabs[0] == lm)) return null;
        if (mode != LmNetworkMode.SingleIp && cabs.Count == 1 && cabs[0] == lm) return null;
        var nic = usable.FirstOrDefault(c => c.Address.ToString() == lm);
        return new Adopted(lm, cabs, nic?.Interface, nic?.PrefixLength is > 0 and <= 32 ? nic.PrefixLength : 24);
    }

    static int? KeepSeat(int? seat, HashSet<int> used) =>
        seat is >= 1 and <= 16 && !used.Contains(seat.Value) ? seat : null;

    static int NextSeat(HashSet<int> used)
    {
        var s = NewCabSlots.Seats(used.Select(i => (int?)i), 1);
        if (s.Count == 0) throw new InvalidOperationException("no free seat");
        return s[0];
    }

    static string? KeepLoopbackCab(string? ip, HashSet<string> used)
    {
        var a = LmLanPick.ParseV4(ip);
        if (a is null || !IPAddress.IsLoopback(a)) return null;
        var s = a.ToString();
        if (s is ThisPcHost or LoopbackLm) return null;
        return used.Contains(s) ? null : s;
    }

    static string NextLoopbackCab(HashSet<string> used)
    {
        for (var last = 3; last <= 254; last++)
        {
            var ip = "127.0.0." + last;
            if (!used.Contains(ip)) return ip;
        }
        throw new InvalidOperationException("no free loopback address");
    }

    static bool SameIp(string? a, string? b)
    {
        var x = LmLanPick.ParseV4(a); var y = LmLanPick.ParseV4(b);
        return x is not null && y is not null && x.Equals(y);
    }

    static bool SameServer(string? a, string? b) =>
        string.Equals(GameOptions.NormalizeServer(a), GameOptions.NormalizeServer(b), StringComparison.OrdinalIgnoreCase);
}
