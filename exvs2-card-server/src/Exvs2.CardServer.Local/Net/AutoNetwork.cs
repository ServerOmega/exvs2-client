using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2LmStandin.Config;

namespace Exvs2.CardServer.Local.Net;

/// <summary>This PC's current main network: the adapter, its address, the router and (Wi-Fi) the saved connection's name.
/// <see cref="Key"/> changes when the player moves to another network, even one with the same Wi-Fi name (a phone
/// hotspot gets a new address range each time).</summary>
public sealed record NetSnapshot(string Interface, string Address, int Prefix, string Gateway, string Profile)
{
    public string Subnet => IPAddress.TryParse(Address, out var a) ? LinuxFirewall.CidrOf(a, Prefix) ?? Address : Address;
    public string Key => string.Join("|", Interface, Subnet, Gateway, Profile);
}

/// <summary>An address the Client added to a network connection, so it can be taken back when that network is gone.</summary>
public sealed record AddedAddress(string Ip, string Interface, string Profile, string Subnet, int Prefix, DateTimeOffset At);

/// <summary>data/network-auto.json: the network the cab and LM were last set up for and what the Client added to it.</summary>
public sealed class AutoNetworkState
{
    public string? Key { get; set; }
    public List<AddedAddress> Added { get; set; } = new();
    /// <summary>[2026-12-03] One game folder was set up on loopback only because this PC had no network address at the time
    /// (not because the player picked "Only this computer"). The Client moves it to single IP by itself once a network shows up.</summary>
    public bool LoopbackFallback { get; set; }
}

public sealed record AutoNetworkInput(
    NetSnapshot? Snapshot,
    IReadOnlyList<LmLanCandidate> Adapters,
    AutoNetworkState State,
    IReadOnlyList<QuickFolderIn> Folders,
    string? SavedLanIp,
    string? LmBound,
    int CardServerPort,
    bool Windows,
    LinuxFirewallHint LinuxFirewall,
    WindowsFirewallHint WindowsFirewall,
    bool AdapterDhcp = false);

public sealed record AutoNetworkDecision(
    bool Applicable,
    bool NetworkChanged,
    QuickStartPlan? Plan,
    bool NeedsFolderWrite,
    bool NeedsAddresses,
    bool ResetLanIp,
    bool NeedsLmRebind,
    IReadOnlyList<AddedAddress> StaleToRemove,
    bool FirewallBlocked,
    IReadOnlyList<string> FirewallCommands,
    bool NeedsAdmin,
    string? Line)
{
    /// <summary>[2026-12-02] Every cab's and the LM's address is already on the adapter auto setup chose, the LM has its own address
    /// and every cab agrees on it. A consistent setup is never rewritten, whatever the network did, and never blocks Play.</summary>
    public bool Consistent { get; init; }
    /// <summary>[2026-12-09] A saved cab, LM or LM-setting address was a VPN address (Radmin, Hamachi, Tailscale) while this PC has an
    /// ordinary one, so it is moved to the ordinary address. The Client says so in one plain line instead of "your network changed".</summary>
    public bool VpnRepair { get; init; }
    /// <summary>[2026-12-09] The only addresses this PC has belong to a VPN, so no cab or LM address can be chosen.</summary>
    public bool OnlyVpn { get; init; }
    /// <summary>Something has to be written, added, removed or restarted for the cab and LM to work on this network.</summary>
    public bool Needed => NeedsFolderWrite || NeedsAddresses || NeedsLmRebind || StaleToRemove.Count > 0;

    public static readonly AutoNetworkDecision Nothing = new(false, false, null, false, false, false, false, Array.Empty<AddedAddress>(), false, Array.Empty<string>(), false, null);
}

/// <summary>
/// [2026-12-02 auto network] The cab and LM addresses follow the network by themselves. Pure core (tested without a PC):
/// notice the network moved, plan the LAN setup for the new network (cab = this PC's current address, LM = a free second
/// address on the same subnet), say which saved values are stale, which Client-added addresses belong to a network that is
/// gone, and whether the firewall blocks the LM there. A player never types an address.
/// Only a LAN setup follows the network: when every cab is on a loopback address ("Only this computer") the network
/// doesn't matter and nothing is touched.
/// </summary>
public static class AutoNetwork
{
    public const string StateFile = "network-auto.json";

    public const string NoNetwork = "This PC isn't on a network yet, so the cab and LM can't use it. Connect, and the Client sets them up by itself.";
    public const string NeedsAdminWindows = "Your network changed. Press Fix to update the cab and LM addresses (one administrator prompt).";
    public const string NeedsSetupWindows = "The cab and LM addresses don't fit this PC's network. Press Fix to set them up (one administrator prompt).";
    public const string FirewallBlockedLinux = "This PC's firewall blocks the LM on this network, so the cab would show 21-01. Press Fix and approve the password prompt.";
    public const string FirewallBlockedWindows = "This PC's firewall blocks the LM on this network, so the cab would show 21-01. Press Fix and approve the administrator prompt.";
    public const string Updated = "Your network changed. The cab and LM addresses were updated to match.";
    public const string NoNetworkFallback = "No network found, so the cab and the stand-in LM use this computer only. They switch to your network by themselves once you connect.";
    public const string GameRunningChanged = "Your network address changed, but the game is running so nothing was touched. Close it and the cab and the stand-in LM update by themselves.";
    public const string GameRunningSetup = "The game is running so nothing was touched. Close it and the cab and the stand-in LM are set up by themselves.";
    /// <summary>[2026-12-09] Shown once after a saved cab or LM address that belonged to a VPN was moved to this PC's real network address.</summary>
    public const string VpnFixed = "The cab was set to a VPN address (Radmin, Hamachi or similar), which other players can't reach. It was moved to your real network address.";
    public const string StaleRemoved = "Addresses the Client added for a network you're no longer on were taken back.";

    public static string FirewallLine(bool windows) => windows ? FirewallBlockedWindows : FirewallBlockedLinux;

    // ---- state file ----

    public static string StatePath(string dataDir) => Path.Combine(dataDir, StateFile);

    public static AutoNetworkState LoadState(string dataDir)
    {
        try
        {
            return File.Exists(StatePath(dataDir))
                ? JsonSerializer.Deserialize<AutoNetworkState>(File.ReadAllText(StatePath(dataDir)), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return new(); }
    }

    public static void SaveState(string dataDir, AutoNetworkState s)
    {
        Directory.CreateDirectory(dataDir);
        var tmp = StatePath(dataDir) + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.Move(tmp, StatePath(dataDir), true);
    }

    // ---- what network is this PC on ----

    /// <summary>The main network. Prefers a real adapter that has a router, and on it the address that sits on the router's
    /// own subnet (a stale address left on the adapter from another network never counts).</summary>
    public static NetSnapshot? Take(IReadOnlyList<LmLanCandidate> adapters, IReadOnlyDictionary<string, IPAddress> gateways, Func<string, string?> profileOf,
        IReadOnlySet<string>? clientAdded = null)
    {
        var usableAll = LmLanPick.WithoutVpn(adapters).Where(LmLanPick.Usable).ToList();
        if (usableAll.Count == 0) return null;
        // Prefer a physical adapter. A virtual adapter is used only when it is this PC's only working connection
        // (Hyper-V external switch, a VM guest, or a similar host NIC named as virtual).
        var physical = usableAll.Where(c => !LmLanPick.IsVirtual(c) && !LmLanPick.IsVpnAdapter(c)).ToList();
        var usable = physical.Count > 0 ? physical : usableAll;
        var withRouter = usable.Where(c => gateways.ContainsKey(c.Interface)).ToList();
        LmLanCandidate? pick = null;
        // [2026-12-03] Deterministic when an adapter holds several addresses (the PC's own plus ones the Client added for a second
        // address): an address the Client added never wins, then the listing order, then the lowest address number.
        IOrderedEnumerable<LmLanCandidate> Rank(IEnumerable<LmLanCandidate> l) => l
            .OrderBy(c => clientAdded is not null && clientAdded.Contains(c.Address.ToString()) ? 1 : 0)
            .ThenBy(c => c.Order)
            .ThenBy(c => BitConverter.ToUInt32(c.Address.GetAddressBytes().Reverse().ToArray(), 0));
        if (withRouter.Count > 0)
        {
            var onLink = Rank(withRouter.Where(c => OnLink(c, gateways[c.Interface]))).ToList();
            pick = onLink.FirstOrDefault() ?? Rank(withRouter).First();
        }
        pick ??= Rank(LanSetupHint.PrimaryOf(usable) is { } pr ? usable.Where(c => c.Interface == pr.Interface) : usable).FirstOrDefault();
        if (pick is null) return null;
        var gw = gateways.TryGetValue(pick.Interface, out var g) ? g.ToString() : "";
        var prefix = pick.PrefixLength is > 0 and <= 32 ? pick.PrefixLength : 24;
        return new NetSnapshot(pick.Interface, pick.Address.ToString(), prefix, gw, profileOf(pick.Interface) ?? "");
    }

    static bool OnLink(LmLanCandidate c, IPAddress gateway) =>
        LmLanPick.OnSubnet(gateway, c.Address, c.PrefixLength is > 0 and <= 32 ? c.PrefixLength : 24);

    static bool PhysicalAdapter(LmLanCandidate c) =>
        LmLanPick.Usable(c) && !LmLanPick.IsVirtual(c) && !LmLanPick.IsVpnAdapter(c);

    static IReadOnlyList<LmLanCandidate> AddressesOn(IReadOnlyList<LmLanCandidate> adapters, LmLanCandidate pick, Func<LmLanCandidate, bool> keep) =>
        adapters.Where(c => c.Interface == pick.Interface && keep(c))
            .Select(c => c.Address.Equals(pick.Address) ? c with { Order = -1 } : c).ToList();

    static bool HasDefaultGateway(LmLanCandidate c, IReadOnlyDictionary<string, IPAddress>? gateways) =>
        c.HasGateway || (gateways is not null && gateways.ContainsKey(c.Interface));

    /// <summary>
    /// The adapter auto setup should use. Prefers the physical adapter that holds the OS default Internet route.
    /// When that route is a VPN or virtual adapter, a physical adapter with a default gateway is used instead.
    /// A virtual adapter is kept when it is this PC's only working connection. The list is empty only when no
    /// usable adapter exists.
    /// </summary>
    public static IReadOnlyList<LmLanCandidate> RoutedAdapters(IReadOnlyList<LmLanCandidate> adapters, IPAddress? routedAddress,
        IReadOnlyDictionary<string, IPAddress>? gateways = null)
    {
        var route = adapters.FirstOrDefault(c => routedAddress is not null && c.Address.Equals(routedAddress) && PhysicalAdapter(c));
        if (route is not null) return AddressesOn(adapters, route, PhysicalAdapter);

        var physical = adapters.Where(PhysicalAdapter).ToList();
        if (physical.Count > 0)
        {
            var withGateway = physical.Where(c => HasDefaultGateway(c, gateways)).ToList();
            var pick = (withGateway.Count > 0 ? withGateway : physical)
                .OrderBy(c => c.Order)
                .ThenBy(c => BitConverter.ToUInt32(c.Address.GetAddressBytes().Reverse().ToArray(), 0))
                .First();
            return AddressesOn(adapters, pick, PhysicalAdapter);
        }

        var virtualRoute = adapters.FirstOrDefault(c => routedAddress is not null && c.Address.Equals(routedAddress) && LmLanPick.Usable(c));
        if (virtualRoute is not null) return AddressesOn(adapters, virtualRoute, LmLanPick.Usable);

        var any = adapters.Where(LmLanPick.Usable).OrderBy(c => c.Order).FirstOrDefault();
        return any is null ? Array.Empty<LmLanCandidate>() : AddressesOn(adapters, any, LmLanPick.Usable);
    }

    /// <summary>Addresses still on the main adapter that don't belong to the router's subnet: left over from another network.</summary>
    public static IReadOnlyList<LmLanCandidate> StaleOnLink(IReadOnlyList<LmLanCandidate> adapters, NetSnapshot snap)
    {
        if (!IPAddress.TryParse(snap.Gateway, out var gw)) return Array.Empty<LmLanCandidate>();
        return adapters.Where(LmLanPick.Usable)
            .Where(c => string.Equals(c.Interface, snap.Interface, StringComparison.Ordinal) && !OnLink(c, gw))
            .ToList();
    }

    /// <summary>The adapter list the planner should see: stale addresses dropped, the current main address first.</summary>
    public static IReadOnlyList<LmLanCandidate> Clean(IReadOnlyList<LmLanCandidate> adapters, NetSnapshot snap)
    {
        var stale = StaleOnLink(adapters, snap).Select(c => c.Address).ToHashSet();
        var onSnap = adapters.Where(c => c.Interface == snap.Interface && LmLanPick.Usable(c) && !stale.Contains(c.Address)).ToList();
        var physical = onSnap.Where(PhysicalAdapter).ToList();
        var keep = physical.Count > 0 ? physical : onSnap;
        return keep.Select(c => c.Address.ToString() == snap.Address && c.Interface == snap.Interface ? c with { Order = -1 } : c)
            .ToList();
    }

    public static bool IsLoopbackOrEmpty(string? ip) => LmLanPick.ParseV4(ip) is not { } a || IPAddress.IsLoopback(a);

    /// <summary>A LAN setup: some cab or LM address (or the saved LM address) is a real network address, not loopback.</summary>
    public static bool IsLanSetup(IReadOnlyList<QuickFolderIn> folders, string? savedLanIp) =>
        folders.Count > 0 && (folders.Any(f => !IsLoopbackOrEmpty(f.PcbIp) || !IsLoopbackOrEmpty(f.LmIp))
                              || (!LmLanPick.IsAuto(savedLanIp) && !IsLoopbackOrEmpty(savedLanIp)));

    // ---- the decision ----

    /// <summary>
    /// [2026-12-02] True when the cab and LM files already fit this PC: every cab address and the LM address is an address this PC has
    /// (loopback always counts), all cabs name the same LM address, that address isn't any cab's (the cab would show 21-01), and no two
    /// cabs share one. This is what Play needs, so a setup that passes is left exactly as it is: no first-run rewrite, no "network
    /// changed" prompt. <paramref name="local"/> is the PC's own addresses (stale ones from another network already left out).
    /// </summary>
    public static bool IsConsistent(IReadOnlyList<QuickFolderIn> folders, IReadOnlySet<string> local, bool windows = false)
    {
        if (folders.Count == 0) return true;
        bool Here(string? ip) => LmLanPick.ParseV4(ip) is { } a && local.Contains(a.ToString());
        if (!folders.All(f => Here(f.PcbIp) && Here(f.LmIp))) return false;
        var lms = folders.Select(f => LmLanPick.ParseV4(f.LmIp)!.ToString()).Distinct().ToList();
        if (lms.Count != 1) return false;
        var cabs = folders.Select(f => LmLanPick.ParseV4(f.PcbIp)!.ToString()).ToList();
        var sharedOneCab = folders.Count == 1 && cabs[0] == lms[0];
        // [2026-12-05] Several cabs on Windows: the LM may share the address of exactly one of them (the others keep their own).
        var sharedMulti = windows && folders.Count > 1 && cabs.Count(c => c == lms[0]) == 1;
        if (!sharedOneCab && !sharedMulti && cabs.Contains(lms[0])) return false;
        return cabs.Distinct().Count() == cabs.Count;
    }

    /// <summary>One cab shares its address with the local LM, or both addresses are loopback.</summary>
    static bool OneCabOnThisPc(QuickFolderIn f)
    {
        var p = LmLanPick.ParseV4(f.PcbIp); var l = LmLanPick.ParseV4(f.LmIp);
        return p is not null && l is not null && (p.Equals(l) || (IPAddress.IsLoopback(p) && IPAddress.IsLoopback(l)));
    }

    public static AutoNetworkDecision Decide(AutoNetworkInput i)
    {
        var snap = i.Snapshot;
        var changed = snap is not null && i.State.Key is not null && !string.Equals(i.State.Key, snap.Key, StringComparison.Ordinal);

        // [2026-12-09] A VPN address (Radmin 26/8, Hamachi 25/8, Tailscale 100.64/10) is never
        // "this PC's address" for a cab or LM while this PC has an ordinary one: a saved cab or LM address on it counts as not on this PC, so the
        // normal re-plan below moves it to the real LAN address. A copied install with a VPN address in config.ini heals itself this way.
        var onlyVpn = LmLanPick.OnlyVpnAddresses(i.Adapters);
        var vpnAddrs = onlyVpn ? new HashSet<string>() : i.Adapters.Where(c => LmLanPick.Usable(c) && LmLanPick.IsVpnAdapter(c)).Select(c => c.Address.ToString()).ToHashSet(StringComparer.Ordinal);
        bool OnVpn(string? ip) => LmLanPick.ParseV4(ip) is { } a && (LanAddress.IsVpnRange(a) || vpnAddrs.Contains(a.ToString()));
        var vpnSaved = !onlyVpn && i.Adapters.Any(c => LmLanPick.Usable(c) && !LmLanPick.IsVpnAdapter(c))
                       && (i.Folders.Any(f => OnVpn(f.PcbIp) || OnVpn(f.LmIp)) || OnVpn(i.SavedLanIp));
        var adaptersAll = LmLanPick.WithoutVpn(i.Adapters);
        var physicalNow = adaptersAll.Where(PhysicalAdapter).ToList();
        var adaptersNow = snap is null
            ? (physicalNow.Count > 0 ? physicalNow : adaptersAll.Where(LmLanPick.Usable).ToList())
            : Clean(adaptersAll, snap);
        var local = adaptersNow.Where(LmLanPick.Usable).Select(c => c.Address.ToString()).ToHashSet(StringComparer.Ordinal);
        var consistent = IsConsistent(i.Folders, local, i.Windows);
        // A one-folder setup on loopback (or any address not on an adapter) moves to this PC's address once a network exists.
        // "Only this computer" used to leave a chosen 127.0.0.x setup alone; the game cannot bind those addresses.
        var fallbackUp = snap is not null && i.Folders.Count == 1 && adaptersNow.Any(LmLanPick.Usable)
                         && (IsLoopbackOrEmpty(i.Folders[0].PcbIp) || IsLoopbackOrEmpty(i.Folders[0].LmIp)
                             || !consistent);
        if (fallbackUp) consistent = false;
        var used = i.Folders.SelectMany(f => new[] { LmLanPick.ParseV4(f.PcbIp)?.ToString(), LmLanPick.ParseV4(f.LmIp)?.ToString() }).OfType<string>().ToHashSet(StringComparer.Ordinal);

        // Addresses the Client added for a network (or address range) this PC is no longer on. Only with a known network, and
        // never one the cab or LM files will still use (the current files when they're kept, the new plan's when they're rewritten).
        List<AddedAddress> Stale(ISet<string> keep) => snap is null ? new List<AddedAddress>()
            : i.State.Added.Where(a => a.Profile.Length > 0 && !keep.Contains(a.Ip)
                                       && (!string.Equals(a.Profile, snap.Profile, StringComparison.Ordinal)
                                           || !string.Equals(a.Subnet, snap.Subnet, StringComparison.Ordinal))).ToList();
        var stale = Stale(used);

        if (!IsLanSetup(i.Folders, i.SavedLanIp) && !fallbackUp)
            return AutoNetworkDecision.Nothing with { NetworkChanged = changed, StaleToRemove = stale };
        // [2026-12-09] Every address this PC has belongs to a VPN: nothing real to move the cab or LM to. One plain line, nothing is rewritten.
        if (onlyVpn)
            return AutoNetworkDecision.Nothing with { Applicable = true, StaleToRemove = stale, Line = LmLanPick.OnlyVpn, OnlyVpn = true, Consistent = true };
        if (snap is null)
            return consistent
                ? AutoNetworkDecision.Nothing with { Applicable = true, StaleToRemove = stale }
                : AutoNetworkDecision.Nothing with { Applicable = true, StaleToRemove = stale, Line = NoNetwork, Consistent = false };

        var preferLm = LmLanPick.ParseV4(i.SavedLanIp) is { } preferred && local.Contains(preferred.ToString()) ? i.SavedLanIp : null;
        var plan = LmQuickStart.Plan(i.Folders, adaptersNow, $"{LmQuickStart.ThisPcHost}:{i.CardServerPort}", LmNetworkMode.Lan,
            i.LinuxFirewall, i.WindowsFirewall, i.Windows, i.AdapterDhcp, preferLm);
        var fwBlocked = i.LinuxFirewall.LikelyBlocked || i.WindowsFirewall.LikelyBlocked;
        var fwCmds = i.LinuxFirewall.LikelyBlocked ? i.LinuxFirewall.Commands : i.WindowsFirewall.LikelyBlocked ? i.WindowsFirewall.Commands : Array.Empty<string>();
        // [2026-12-03] One cab (single IP, or loopback): the cab and the LM are on this PC, so there is no firewall or admin work here.
        // (An inconsistent one-cab setup is re-planned as single IP below.)
        if (i.Folders.Count == 1 && (!consistent || OneCabOnThisPc(i.Folders[0])))
        { fwBlocked = false; fwCmds = Array.Empty<string>(); }

        // A saved LM address that is a cab's own, or one this PC doesn't have, is never reused: back to Auto.
        var lmBound = LmLanPick.ParseV4(i.LmBound)?.ToString();
        var saved = LmLanPick.ParseV4(i.SavedLanIp);
        var staleSaved = !LmLanPick.IsAuto(i.SavedLanIp)
                         && (saved is null || (!IPAddress.IsLoopback(saved) && !local.Contains(saved.ToString()))
                             || LmLanPick.IsCabAddress(i.SavedLanIp, i.Folders.Select(f => new LmFolderLan(f.PcbIp, f.LmIp, f.Name)).ToList(), i.Windows));

        if (consistent)
        {
            // Nothing to rewrite. Only the firewall can still need the player; a stale saved LM address is reset quietly, and an LM
            // that is running on a cab's own address is moved off it. A one-cab setup that already shares this PC's LAN address is left as is.
            var onCab = lmBound is not null && LmLanPick.IsCabAddress(lmBound, i.Folders.Select(f => new LmFolderLan(f.PcbIp, f.LmIp, f.Name)).ToList(), i.Windows);
            // [2026-12-08] The files fit this PC, but the running stand-in LM is still on an address this PC no longer has, or on
            // another address than the one every cab's lmnfig.ini names (Multi-cab IPs or the network moved the addresses while the
            // Client ran). Move the stand-in to the cabs' LM address; it is on this PC because the setup is consistent.
            var folderLm = i.Folders.Select(f => LmLanPick.ParseV4(f.LmIp)?.ToString()).OfType<string>().Distinct().ToList();
            var boundGone = lmBound is not null && !IPAddress.IsLoopback(IPAddress.Parse(lmBound)) && !local.Contains(lmBound);
            var boundDiffers = lmBound is not null && folderLm.Count == 1 && local.Contains(folderLm[0]) && !string.Equals(lmBound, folderLm[0], StringComparison.Ordinal);
            // A saved LM address that is still on this PC is the player's pick: never move the LM off it here.
            var savedKeepsBound = !LmLanPick.IsAuto(i.SavedLanIp) && !staleSaved;
            var rebindConsistent = onCab || (!savedKeepsBound && (boundGone || boundDiffers));
            return new(true, changed, plan, false, false, staleSaved, rebindConsistent, stale, fwBlocked, fwCmds, !i.Windows && fwBlocked,
                fwBlocked ? FirewallLine(i.Windows) : null) { Consistent = true, VpnRepair = vpnSaved };
        }

        // One cab: share this PC's ordinary LAN address. No extra address and no administrator prompt for addressing.
        if (i.Folders.Count == 1)
            plan = LmQuickStart.Plan(i.Folders, adaptersNow, $"{LmQuickStart.ThisPcHost}:{i.CardServerPort}", LmNetworkMode.SingleIp,
                i.LinuxFirewall, i.WindowsFirewall, i.Windows, i.AdapterDhcp, preferLm);

        if (plan.Problems.Count > 0)
            return new(true, changed, plan, false, false, false, false, stale, fwBlocked, fwCmds, false, plan.Problems[0]) { Consistent = false };

        stale = Stale(plan.Folders.SelectMany(f => new[] { f.PcbIp, f.LmIp }).Append(plan.LmIp).ToHashSet(StringComparer.Ordinal));
        var needsFolders = plan.Folders.Any(f => f.IpChanged);
        var needsAddresses = plan.AddressesToAdd.Count > 0;
        var rebind = lmBound is not null && !string.Equals(lmBound, plan.LmIp, StringComparison.Ordinal);
        var resetLanIp = !LmLanPick.IsAuto(i.SavedLanIp)
                         && (needsFolders || needsAddresses || !string.Equals(saved?.ToString(), plan.LmIp, StringComparison.Ordinal));
        var needsAdmin = i.Windows && (needsAddresses || fwBlocked) || !i.Windows && fwBlocked;

        string? line = null;
        if (i.Windows && needsAddresses) line = changed ? NeedsAdminWindows : NeedsSetupWindows;
        else if (fwBlocked) line = FirewallLine(i.Windows);

        return new(true, changed, plan, needsFolders, needsAddresses, resetLanIp, rebind, stale, fwBlocked, fwCmds, needsAdmin, line) { Consistent = false, VpnRepair = vpnSaved };
    }

    // ---- small parsers for the probes ----

    /// <summary>The saved connection's name on an adapter, from <c>nmcli -t -f NAME,DEVICE connection show --active</c>.</summary>
    public static string? ParseNmcliProfile(string stdout, string iface)
    {
        foreach (var line in (stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = LmAddressSetup.SplitEscaped(line.TrimEnd('\r'));
            if (f.Count >= 2 && f[1] == iface) return f[0];
        }
        return null;
    }

    /// <summary>The Wi-Fi name from <c>netsh wlan show interfaces</c> (null when not on Wi-Fi). BSSID lines are not SSID lines.</summary>
    public static string? ParseNetshSsid(string output)
    {
        foreach (var raw in (output ?? "").Split('\n'))
        {
            var m = Regex.Match(raw.TrimEnd('\r'), @"^\s*SSID\s*:\s*(.+?)\s*$");
            if (m.Success) return m.Groups[1].Value;
        }
        return null;
    }

    /// <summary>Wi-Fi profiles backed up by Quick start are named nm-NAME-bak-yyyyMMdd-HHmmss[-off].txt; the original address list is in the earliest one.</summary>
    public static (string Safe, DateTime At, bool Off)? ParseBackupName(string fileName)
    {
        var m = Regex.Match(Path.GetFileName(fileName), @"^nm-(.+)-bak-(\d{8}-\d{6})(-off)?\.txt$");
        if (!m.Success || !DateTime.TryParseExact(m.Groups[2].Value, "yyyyMMdd-HHmmss", null, System.Globalization.DateTimeStyles.None, out var at)) return null;
        return (m.Groups[1].Value, at, m.Groups[3].Success);
    }
}
