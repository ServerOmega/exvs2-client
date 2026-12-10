using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Exvs2LmStandin.Config;

namespace Exvs2.CardServer.Local.Lm;

/// <summary>One IPv4 on this PC, with the adapter's prefix so we can tell what is on the same subnet.</summary>
public sealed record LmLanCandidate(string Interface, IPAddress Address, int PrefixLength, bool HasGateway, bool IsUp, bool IsLoopbackOrTunnel, int Order, string? Description = null);

/// <summary>Cab (config.ini) and LM (lmnfig.ini) addresses from one configured game folder. <c>Play</c> = ticked to launch with Play.
/// <c>KeepsPlaying</c> (2026-12-05) = the folder's hook DLL is on and a free play session never ends (FreePlayNoEnd or FreePlayNoLimit),
/// so the cab goes on without reading the card again and the LM must not wipe the player's name after a loss.</summary>
public sealed record LmFolderLan(string? PcbIp, string? LmIp, string? Name = null, bool Play = true, bool KeepsPlaying = false);

public enum LmLanPickKind { Manual, PreferredLmIni, SameSubnet, Primary, None }

/// <summary>Outcome of <see cref="LmLanPick.Choose"/>. <see cref="StatusWhy"/> is a short phrase for the LM status line.</summary>
public sealed record LmLanPickResult(IPAddress? Address, LmLanPickKind Kind, string StatusWhy, string Message, bool WarnsCabCollision)
{
    /// <summary>[2026-11-19] Set when the game folders' lmnfig.ini IpAddress values disagree (each folder with its LM IP).</summary>
    public IReadOnlyList<LmFolderLan> Disagree { get; init; } = Array.Empty<LmFolderLan>();
    /// <summary>[2026-12-02 auto network] One plain line when the LM address saved in Settings was ignored (a cab's own
    /// address), so the pick below it is the automatic one. Null = nothing was ignored.</summary>
    public string? Ignored { get; init; }
}

/// <summary>
/// Picks the stand-in LM's LAN IPv4. Auto must never bind an address used as a cab's <c>config.ini</c> IpAddress
/// (that cab then cannot connect and shows 21-01), except the one-cab setup where that cab and the stand-in LM
/// share this PC's network address on purpose. Prefer the address already in <c>lmnfig.ini</c> when it is
/// assigned to this PC; otherwise a free local address on the same subnet; otherwise fail with a clear error.
/// </summary>
public static class LmLanPick
{
    public const string Auto = "auto";
    public const string CabCollisionWarn =
        "The LM IP in Settings is also a cab's config.ini IpAddress. That cab may fail to connect (21-01). Pick a different address, or add an extra IPv4 address to the adapter and use that for the LM.";
    public const string NeedsOwnIp =
        "The stand-in LM needs its own IP; auto-pick cannot use a cab's IpAddress from config.ini. Add an extra IPv4 address to this PC's network adapter (the address in lmnfig.ini is the usual choice), set the LM IP in Settings to that address, then press Start LM.";
    public const string NoLan =
        "No LAN address found for the stand-in LM. Connect to your network or pick this PC's IP in Settings.";
    public const string IgnoredCab = "The saved LM address is a cab's own address, so the Client ignored it and picked the LM's address itself.";
    public const string BadManual = "The LM IP in Settings isn't a valid IPv4 address.";
    /// <summary>[2026-12-08] One plain line when the LM address saved in Settings isn't on this PC any more.</summary>
    public const string IgnoredGone = "The saved LM address isn't on this PC any more, so the Client picked the LM's address itself.";
    /// <summary>[2026-12-09] One plain line when the only address this PC has belongs to a VPN program, so no cab or LM address can be picked.</summary>
    public const string OnlyVpn = "This PC only has a VPN address (Radmin, Hamachi or similar), which a cab can't use. Connect it to your router and the Client sets the cab up by itself.";
    public const string WhyLmIni = "from a game folder's lmnfig.ini (the LM address those cabs already use)";
    public const string WhyShared = "this PC's network address, shared with this cab";
    public const string WhySubnet = "auto-picked a free address on the cab subnet (not used by any cab)";
    public const string WhyPrimary = "this PC's primary LAN address";
    public const string WhyManual = "set in Settings";

    /// <summary>One line naming each folder's LM IP, for the WARN when lmnfig.ini files disagree.</summary>
    /// <summary>[2026-11-19] Log line: which folders disagree, never the addresses (the Cabs / Status banner shows those).</summary>
    public static string DisagreeWarn(IReadOnlyList<LmFolderLan> folders, IPAddress? picked) =>
        "The game folders' lmnfig.ini disagree on the LM IP: " + string.Join(", ", folders.Select((f, i) => f.Name ?? "folder " + (i + 1)))
        + (picked is null ? "." : ". Picked one of them for the built-in LM.") + " Set them all to one address (banner on Status or Cabs), or choose the LM IP in Settings.";

    /// <summary>VPN / virtual adapters (N2N, TAP/TUN, ZeroTier, Tailscale, Hyper-V, VMware…) are only used when chosen in Settings.</summary>
    public static bool IsVirtual(LmLanCandidate c)
    {
        if (LanAddress.IsLinkLocal(c.Address) || LanAddress.IsVpnRange(c.Address)) return true;
        var s = (c.Interface + " " + c.Description).ToLowerInvariant();
        string[] marks = { "n2n", "tap", "tun", "vpn", "virtual", "vethernet", "hyper-v", "vmware", "virtualbox", "vbox", "zerotier", "tailscale", "wireguard", "wg", "hamachi", "radmin", "openvpn", "docker", "wsl", "loopback", "npcap" };
        return s.Split(new[] { ' ', '-', '_', '(', ')', '#', '.', ',' }, StringSplitOptions.RemoveEmptyEntries).Any(w => marks.Any(m => w == m || (m.Length > 3 && w.StartsWith(m, StringComparison.Ordinal))))
            || s.Contains("hyper-v") || s.Contains("tap-windows") || s.Contains("wintun");
    }

    /// <summary>[2026-12-09] A VPN address by its number (Radmin 26/8, Hamachi 25/8, Tailscale and CGNAT 100.64/10). A cab or LM never uses one.
    /// Other VPNs (ZeroTier, WireGuard, OpenVPN) use any range, so they stay under <see cref="IsVirtual"/>'s older rule: last choice, used only when
    /// picked in Settings or when the cabs already sit on them.</summary>
    public static bool IsVpnAdapter(LmLanCandidate c) => LanAddress.IsVpnRange(c.Address);

    /// <summary>[2026-12-09] The adapter list without VPN addresses, whenever this PC has any ordinary address. A PC that has only VPN
    /// addresses keeps the list as it is (<see cref="OnlyVpn"/> says why nothing is picked).</summary>
    public static IReadOnlyList<LmLanCandidate> WithoutVpn(IReadOnlyList<LmLanCandidate> adapters) =>
        adapters.Any(c => Usable(c) && !IsVpnAdapter(c)) ? adapters.Where(c => !IsVpnAdapter(c)).ToList() : adapters;

    /// <summary>[2026-12-09] This PC has at least one address and every one of them is a VPN's.</summary>
    public static bool OnlyVpnAddresses(IReadOnlyList<LmLanCandidate> adapters)
    {
        var u = adapters.Where(Usable).ToList();
        return u.Count > 0 && u.All(IsVpnAdapter);
    }

    public static bool IsAuto(string? lanIp) =>
        string.IsNullOrWhiteSpace(lanIp) || string.Equals(lanIp.Trim(), Auto, StringComparison.OrdinalIgnoreCase);

    public static IPAddress? ParseV4(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return IPAddress.TryParse(s.Trim(), out var a) && a.AddressFamily == AddressFamily.InterNetwork ? a : null;
    }

    public static bool OnSubnet(IPAddress address, IPAddress other, int prefixLength)
    {
        var a = address.GetAddressBytes();
        var b = other.GetAddressBytes();
        if (a.Length != 4 || b.Length != 4) return false;
        var n = prefixLength is > 0 and <= 32 ? prefixLength : 24;
        uint ai = (uint)((a[0] << 24) | (a[1] << 16) | (a[2] << 8) | a[3]);
        uint bi = (uint)((b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]);
        uint mask = n == 32 ? uint.MaxValue : uint.MaxValue << (32 - n);
        return (ai & mask) == (bi & mask);
    }

    static readonly object EnumMu = new();
    static long _enumAt;
    static IReadOnlyList<LmLanCandidate>? _enumList;
    /// <summary>How long <see cref="EnumerateCached"/> may reuse one answer.</summary>
    public static TimeSpan CacheFor { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// [2026-12-05 settings freeze] The adapter list for pages and status answers. Windows needs tens of milliseconds, sometimes
    /// seconds, for every <see cref="Enumerate"/>, and one status answer asked for it five times. Reused for a moment;
    /// <see cref="InvalidateCache"/> (a network change) drops it. Code that changes or checks addresses keeps using <see cref="Enumerate"/>.
    /// </summary>
    public static IReadOnlyList<LmLanCandidate> EnumerateCached()
    {
        lock (EnumMu)
        {
            if (_enumList is not null && System.Diagnostics.Stopwatch.GetElapsedTime(_enumAt) < CacheFor) return _enumList;
        }
        var fresh = Enumerate();
        lock (EnumMu) { _enumList = fresh; _enumAt = System.Diagnostics.Stopwatch.GetTimestamp(); }
        return fresh;
    }

    public static void InvalidateCache() { lock (EnumMu) _enumList = null; }

    public static IReadOnlyList<LmLanCandidate> Enumerate()
    {
        return WithoutVpn(EnumerateAll());
    }

    /// <summary>Every address on this PC, VPN ones included (diagnostics only; <see cref="Enumerate"/> leaves VPN addresses out when a real one exists).</summary>
    public static IReadOnlyList<LmLanCandidate> EnumerateAll()
    {
        var list = new List<LmLanCandidate>();
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); } catch { return list; }
        var order = 0;
        foreach (var nic in nics)
        {
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); } catch { continue; }
            var gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            var skip = nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel;
            foreach (var u in props.UnicastAddresses)
            {
                var prefix = u.PrefixLength;
                if ((prefix is <= 0 or > 32) && u.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    try
                    {
                        var mask = u.IPv4Mask?.GetAddressBytes();
                        if (mask is { Length: 4 }) prefix = PrefixFromMask(mask);
                    }
                    catch (PlatformNotSupportedException) { }
                }
                string? desc = null; try { desc = nic.Description; } catch (PlatformNotSupportedException) { }
                list.Add(new LmLanCandidate(nic.Name, u.Address, prefix, gw, nic.OperationalStatus == OperationalStatus.Up, skip, order++, desc));
            }
        }
        return list;
    }

    private static int PrefixFromMask(byte[] mask)
    {
        uint m = (uint)((mask[0] << 24) | (mask[1] << 16) | (mask[2] << 8) | mask[3]);
        var n = 0;
        for (var i = 31; i >= 0 && (m & (1u << i)) != 0; i--) n++;
        return n;
    }

    public static bool Usable(LmLanCandidate c) =>
        c.IsUp && !c.IsLoopbackOrTunnel && c.Address.AddressFamily == AddressFamily.InterNetwork
        && !LanAddress.IsLinkLocal(c.Address) && !IPAddress.IsLoopback(c.Address);

    public static LmLanPickResult Choose(string? lanIpSetting, IReadOnlyList<LmLanCandidate> adapters, IReadOnlyList<LmFolderLan> folders, bool? windows = null)
    {
        // [2026-12-04] Only the folders ticked to launch with Play count (none ticked means none count).
        folders = folders.Where(f => f.Play).ToList();
        var r = ChooseCore(lanIpSetting, adapters, folders, windows ?? OperatingSystem.IsWindows());
        var lmIps = folders.Select(f => ParseV4(f.LmIp)?.ToString()).OfType<string>().Distinct().Count();
        return lmIps > 1 ? r with { Disagree = folders.Where(f => ParseV4(f.LmIp) is not null).ToList() } : r;
    }

    /// <summary>
    /// [2026-11-19] Auto order (item 34): never a cab's own IP (except one cab sharing this PC's address), never an address not on this PC.
    /// 1. an lmnfig.ini address on this PC on the cabs' network (config.ini IpAddress subnet);
    /// 2. a free address on this PC on the cabs' network (real adapters before VPN / virtual ones);
    /// 3. an lmnfig.ini address on this PC on a real adapter (most folders, then first folder);
    /// 4. a free address on the subnet of any lmnfig.ini address;
    /// 4b. (Windows) no free address: the lmnfig.ini address when exactly one cab uses it too (the LM shares it with that cab);
    /// 5. this PC's primary real LAN address. VPN / virtual adapters only when the cabs themselves are on them.
    /// </summary>
    private static LmLanPickResult ChooseCore(string? lanIpSetting, IReadOnlyList<LmLanCandidate> adapters, IReadOnlyList<LmFolderLan> folders, bool windows)
    {
        adapters = WithoutVpn(adapters);   // [2026-12-09] never a VPN address for the LM
        var usable = adapters.Where(Usable).ToList();
        var local = new HashSet<IPAddress>(usable.Select(c => c.Address));
        var cabs = new HashSet<IPAddress>(folders.Select(f => ParseV4(f.PcbIp)).OfType<IPAddress>());
        var preferred = folders.Select(f => ParseV4(f.LmIp)).OfType<IPAddress>().ToList();

        if (!IsAuto(lanIpSetting))
        {
            var manual = ParseV4(lanIpSetting);
            if (manual is null)
                return new LmLanPickResult(null, LmLanPickKind.None, "", BadManual, false);
            // [2026-12-02 auto network] The LM is never bound to a cab's own address (the cab would show 21-01): a saved
            // value that is one is ignored with one plain line and the automatic pick below is used. Exception: the one-cab "no extra address" setup, where the lone
            // cab's own address is the LM's address on purpose (its lmnfig.ini says the same).
            var clash = cabs.Contains(manual) && !SharesWithOneCab(manual, folders, windows);
            // [2026-12-08] A saved LM address this PC no longer has (Multi-cab IPs or the network moved this PC's addresses)
            // can't be bound: ignore it and pick automatically, which follows the address the cabs' lmnfig.ini files name.
            // Only when this PC lists some address, so a PC with no network keeps the saved value.
            var gone = usable.Count > 0 && !IPAddress.IsLoopback(manual) && !usable.Any(c => c.Address.Equals(manual));
            if (!clash && !gone) return new LmLanPickResult(manual, LmLanPickKind.Manual, WhyManual, WhyManual, false);
            if (!clash)
            {
                var autoGone = ChooseAuto(usable, local, cabs, preferred, folders, windows);
                return autoGone with { Ignored = IgnoredGone, StatusWhy = autoGone.Address is null ? autoGone.StatusWhy : autoGone.StatusWhy + ". " + IgnoredGone };
            }
            var auto = ChooseAuto(usable, local, cabs, preferred, folders, windows);
            return auto with { Ignored = IgnoredCab, StatusWhy = auto.Address is null ? auto.StatusWhy : auto.StatusWhy + ". " + IgnoredCab };
        }
        return ChooseAuto(usable, local, cabs, preferred, folders, windows);
    }

    /// <summary>[2026-12-04] "used by Cab 1" (and "Cab 1 and Cab 2") from the folder list order, for LM address dropdowns.</summary>
    public static string? UsedByLabel(IReadOnlyList<LmFolderLan> folders, string? ip)
    {
        var a = ParseV4(ip);
        if (a is null) return null;
        var names = new List<string>();
        for (var i = 0; i < folders.Count; i++)
            if (ParseV4(folders[i].PcbIp)?.Equals(a) == true) names.Add("Cab " + (i + 1));
        if (names.Count == 0) return null;
        if (names.Count == 1) return "used by " + names[0];
        if (names.Count == 2) return "used by " + names[0] + " and " + names[1];
        return "used by " + string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
    }

    /// <summary>[2026-12-04] One plain line when this LM address would actually clash: Official/Lite/Custom LM on a
    /// ticked cab's address, or more than one ticked cab already on that address. Null = no warning (including one
    /// ticked cab sharing the address with the stand-in).</summary>
    public static string? ClashWarning(LmMode mode, IReadOnlyList<LmFolderLan> folders, string? ip)
    {
        var a = ParseV4(ip);
        if (a is null || IPAddress.IsLoopback(a)) return null;
        var play = folders.Where(f => f.Play).ToList();
        var users = play.Count(f => ParseV4(f.PcbIp)?.Equals(a) == true);
        if (users >= 2) return "That address is used by more than one cab, so the LM can't share it.";
        if (users == 1 && mode is LmMode.Official or LmMode.Lite or LmMode.Custom)
            return mode switch
            {
                LmMode.Official => "The Official LM can't use a cab's own address.",
                LmMode.Lite => "Lite Monitor can't use a cab's own address.",
                _ => "A custom LM can't use a cab's own address.",
            };
        return null;
    }

    /// <summary>[2026-12-02 auto network] True when <paramref name="ip"/> is a ticked cab's own address (config.ini IpAddress), so the LM must
    /// never use it. Unticked folders do not count. The one-cab "no extra address" setup, where the one ticked cab already
    /// shares the address with the LM, is not a clash (Single IP).</summary>
    public static bool IsCabAddress(string? ip, IReadOnlyList<LmFolderLan> folders, bool? windows = null)
    {
        if (ParseV4(ip) is not { } a || IPAddress.IsLoopback(a)) return false;
        var play = folders.Where(f => f.Play).ToList();
        return !SharesWithOneCab(a, play, windows ?? OperatingSystem.IsWindows()) && play.Any(f => ParseV4(f.PcbIp)?.Equals(a) == true);
    }

    /// <summary>[2026-12-05 multi-cab, no extra LM address] True when the stand-in LM may use <paramref name="a"/> although a
    /// cab uses it too: exactly one of <paramref name="folders"/> (already the ticked ones) has it as its config.ini IpAddress
    /// and that folder's lmnfig.ini says the same. One cab: always (Single IP). Several cabs: Windows only, and every other cab
    /// keeps its own address. The LM then listens for discovery on wildcard binds next to the cab's own bind, as with one cab;
    /// under Wine/Proton that sharing needs the hook's alt port, which only the sharing cab would send to, so it stays refused.</summary>
    public static bool SharesWithOneCab(IPAddress a, IReadOnlyList<LmFolderLan> folders, bool windows)
    {
        var users = folders.Where(f => ParseV4(f.PcbIp)?.Equals(a) == true).ToList();
        if (users.Count != 1 || ParseV4(users[0].LmIp)?.Equals(a) != true) return false;
        if (folders.Count == 1) return true;
        return windows && !IPAddress.IsLoopback(a);
    }

    private static LmLanPickResult ChooseAuto(List<LmLanCandidate> usable, HashSet<IPAddress> local, HashSet<IPAddress> cabs, List<IPAddress> preferred,
        IReadOnlyList<LmFolderLan> folders, bool windows)
    {
        if (usable.Count > 0 && usable.All(IsVpnAdapter)) return new LmLanPickResult(null, LmLanPickKind.None, "", OnlyVpn, false);
        LmLanCandidate? Nic(IPAddress ip) => usable.FirstOrDefault(c => c.Address.Equals(ip));
        bool OnCabNet(LmLanCandidate c) => cabs.Any(cab => OnSubnet(c.Address, cab, EffectivePrefix(c.PrefixLength)));
        var cabNics = new HashSet<string>(usable.Where(c => cabs.Contains(c.Address)).Select(c => c.Interface), StringComparer.OrdinalIgnoreCase);

        // One cab sharing this PC's address: the stand-in LM binds that same address (SO_REUSEADDR on the hook).
        if (cabs.Count == 1 && preferred.FirstOrDefault(p => cabs.Contains(p)) is { } shared && Nic(shared) is not null)
            return Ok(shared, LmLanPickKind.PreferredLmIni, WhyShared);

        var preferredLocal = preferred
            .Select((ip, i) => (Ip: ip, Index: i, Nic: Nic(ip)))
            .Where(x => x.Nic is not null && !cabs.Contains(x.Ip))
            .GroupBy(x => x.Ip.ToString())
            .Select(g => (g.First().Ip, Nic: g.First().Nic!, Count: g.Count(), First: g.Min(x => x.Index)))
            .ToList();

        // 1. lmnfig.ini address on the cabs' network
        var onNet = preferredLocal.Where(x => OnCabNet(x.Nic)).OrderByDescending(x => x.Count).ThenBy(x => x.First).ToList();
        if (onNet.Count > 0) return Ok(onNet[0].Ip, LmLanPickKind.PreferredLmIni, WhyLmIni);

        IPAddress? FreeOn(IEnumerable<IPAddress> anchors)
        {
            var a = anchors.ToList();
            return usable
                .Where(c => !cabs.Contains(c.Address))
                .Where(c => a.Any(x => OnSubnet(c.Address, x, EffectivePrefix(c.PrefixLength))))
                .OrderBy(IsVirtual)
                .ThenByDescending(c => cabNics.Contains(c.Interface))
                .ThenByDescending(c => c.HasGateway)
                .ThenByDescending(c => LanAddress.IsPrivate(c.Address))
                .ThenBy(c => c.Order)
                .Select(c => c.Address)
                .FirstOrDefault();
        }

        // 2. free address on the cabs' network
        if (cabs.Count > 0 && FreeOn(cabs) is { } cabNet) return Ok(cabNet, LmLanPickKind.SameSubnet, WhySubnet);

        // 3. lmnfig.ini address on a real adapter (the cabs' network isn't on this PC, or there are no cab IPs)
        var real = preferredLocal.Where(x => !IsVirtual(x.Nic)).OrderByDescending(x => x.Count).ThenBy(x => x.First).ToList();
        if (real.Count > 0) return Ok(real[0].Ip, LmLanPickKind.PreferredLmIni, WhyLmIni);

        // 4. free address next to an lmnfig.ini address
        if (preferred.Count > 0 && FreeOn(preferred) is { } near)
            return Ok(near, LmLanPickKind.SameSubnet, WhySubnet);

        // 4b. [2026-12-05] Several cabs and no free address: share the lmnfig.ini address with the one cab that uses it
        // (Windows), like the one-cab setup. No extra address and no admin prompt for the LM.
        var sharedMulti = preferred
            .Where(ip => Nic(ip) is not null && cabs.Contains(ip) && SharesWithOneCab(ip, folders, windows))
            .GroupBy(ip => ip.ToString()).OrderByDescending(g => g.Count()).Select(g => g.First()).FirstOrDefault();
        if (sharedMulti is not null) return Ok(sharedMulti, LmLanPickKind.PreferredLmIni, WhyShared);

        if (cabs.Count > 0 || preferred.Count > 0)
        {
            var missingLm = preferred.FirstOrDefault(ip => !local.Contains(ip));
            var extra = missingLm is null ? "" : " lmnfig.ini lists an LM address that is not assigned to this PC.";
            return new LmLanPickResult(null, LmLanPickKind.None, "", NeedsOwnIp + extra, false);
        }

        // 5. primary, real adapters first
        var realUsable = usable.Where(c => !IsVirtual(c)).ToList();
        var primary = LanAddress.Pick((realUsable.Count > 0 ? realUsable : usable).Select(ToLan));
        if (primary is not null) return Ok(primary, LmLanPickKind.Primary, WhyPrimary);
        return new LmLanPickResult(null, LmLanPickKind.None, "", NoLan, false);
    }

    private static int EffectivePrefix(int prefix) => prefix is > 0 and <= 32 ? prefix : 24;

    private static LanAddress.Candidate ToLan(LmLanCandidate c) =>
        new(c.Interface, c.Address, c.HasGateway, c.IsUp, c.IsLoopbackOrTunnel, c.Order);

    private static LmLanPickResult Ok(IPAddress ip, LmLanPickKind kind, string why) =>
        new(ip, kind, why, why, false);
}
