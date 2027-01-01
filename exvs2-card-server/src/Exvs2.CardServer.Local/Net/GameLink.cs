using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Management;

namespace Exvs2.CardServer.Local.Net;

/// <summary>
/// What we know about one adapter, for <see cref="GameLink.Classify"/>. Never leaves this process: only the
/// resulting kind ("wired" / "wifi" / "unknown") is reported, never names, descriptions, SSIDs, MACs or IPs.
/// [2026-11-22] <paramref name="IfType"/> is the IANA ifType (6 = Ethernet, 71 = 802.11, 0 = not known),
/// <paramref name="Medium"/> the NDIS physical medium (14 = 802.3, 9 = native 802.11, -1 = not known) and
/// <paramref name="Hardware"/> the OS's "this is a real NIC" flag (null = not known).
/// <paramref name="Media"/> is the NDIS media type (0 = 802.3, 16 = native 802.11, -1 = not read). It is separate from
/// <paramref name="Medium"/>: a 0 there means "unspecified", not "802.3".
/// </summary>
public sealed record NicFacts(NetworkInterfaceType Type, string Description, bool IsWlan = false, bool IsVirtual = false, bool IsTether = false,
    int IfType = 0, int Medium = -1, bool? Hardware = null, int Media = -1);

/// <summary>
/// [2026-11-22] One adapter on this PC, so a virtual adapter (Hyper-V switch, bridge, VPN / N2N / TAP tunnel) can be
/// followed to the real NIC under it. <paramref name="Id"/> is a local key (the interface index); nothing here leaves
/// the process. <paramref name="Members"/> are the ids of a bridge's / bond's ports when the OS says so (Linux), or
/// the physical NIC a Hyper-V external switch is bound to (Windows). An empty list means the switch has no external
/// NIC (Default Switch / internal). Null means the binding is not known.
/// <paramref name="AdminOff"/> is true when the adapter is disabled. <paramref name="RadioOff"/> is true when Native
/// Wi-Fi reports the radio off. <paramref name="Name"/> is the local adapter name (never sent).
/// </summary>
public sealed record AdapterInfo(string Id, NicFacts Facts, bool Up = true, bool HasIp = true, bool HasGateway = false, IReadOnlyList<string>? Members = null,
    // [2026-12-20 VPN tag] the adapter's IPv4 addresses, to spot a Radmin / Hamachi address on the route (never sent anywhere)
    IReadOnlyList<IPAddress>? Addresses = null, bool AdminOff = false, bool RadioOff = false, string? Name = null);

/// <summary>One route the game uses and the kind of adapter that carries it (local display only).</summary>
public sealed record GameRoute(string Target, string Kind);

/// <summary>
/// [2026-11-20] The adapter that actually carries the game's traffic (docs: ONLINE_MATCHMAKING.md "Connection filter"
/// in exvs2-lobbies). Checks the route to the matchmaker, to the relay hub (relay mode) and the default internet route
/// that direct peer traffic takes, and reports the WORST of them: wifi &lt; unknown &lt; wired.
/// [2026-11-22] The route's adapter comes from the OS route lookup (Windows GetBestInterfaceEx), and is classified by
/// its ifType, NDIS physical medium, hardware flag, the Native Wi-Fi list and description words. A virtual adapter is
/// followed to the real NIC under it: a Hyper-V switch / bridge to the NIC bound to it, a VPN / N2N / TAP tunnel to the
/// NIC holding the default gateway. Tethering, mobile broadband and powerline stay unknown. A lookup that fails (adapter
/// coming up, DNS hiccup) keeps the last real answer for <see cref="KeepLastGoodFor"/> instead of dropping to unknown.
/// Results are cached for <see cref="CacheFor"/> and dropped on any address / availability change.
/// [2026-12-17] The read is loose on purpose. Ethernet is still Ethernet when ifType is not 6, when the hardware flag
/// is missing, or when the physical medium is only "802.3" or the NDIS media type. A virtual switch, bridge or tunnel
/// is followed to the physical NIC under it, and if only one physical adapter is up it is used. Wi-Fi is the wireless
/// medium, Native Wi-Fi, or on Linux <c>/sys/class/net/&lt;if&gt;/wireless</c> or <c>DEVTYPE=wlan</c> (also under Wine,
/// where the interface name is the description). Unknown is only when nothing physical can be resolved (a VPN with no
/// NIC under it, mobile tethering, mobile broadband, powerline). Unknown is not cached, so a late network-up is
/// re-read on the next check. <see cref="Why"/> is a fixed local phrase for the log: no adapter name, SSID or address.
/// </summary>
public sealed class GameLink : IDisposable
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan KeepLastGoodFor = TimeSpan.FromMinutes(10);

    /// <summary>A documentation address (TEST-NET-1) used only to ask the OS which adapter has the default route.
    /// Nothing is sent to it.</summary>
    public static readonly IPAddress DefaultRouteProbe = IPAddress.Parse("192.0.2.1");

    private readonly object _gate = new();
    private (string Key, string Kind, IReadOnlyList<GameRoute> Routes, DateTimeOffset At)? _cache;
    private (string Kind, DateTimeOffset At)? _lastGood;

    /// <summary>Why the last <see cref="Detect"/> was unknown, as a fixed phrase. Empty when the kind is wired or Wi-Fi.
    /// Never an adapter name, SSID or address.</summary>
    public string Why { get; private set; } = "";
    /// <summary>Local diagnostics phrase for how the last wired / Wi-Fi answer was reached (for example
    /// "Hyper-V switch on Ethernet"). Empty when the route adapter was already the physical NIC. Never sent.</summary>
    public string Detail { get; private set; } = "";
    private readonly Func<IPAddress, IPAddress?> _localFor;
    private readonly Func<IPAddress, NicFacts?> _factsFor;
    private readonly Func<string, IPAddress?> _resolve;
    private readonly Func<IPAddress, string?>? _routeFor;
    private readonly Func<IReadOnlyList<AdapterInfo>>? _nics;
    private readonly Func<DateTimeOffset> _now;

    /// <summary>Raised (on a thread-pool thread) when the OS reports an address or availability change.</summary>
    public event Action? Changed;

    /// <param name="routeFor">[2026-11-22] remote → id of the adapter the OS routes it out of (tests); with
    /// <paramref name="nics"/> this replaces <paramref name="localFor"/> / <paramref name="factsFor"/>.</param>
    /// <param name="nics">[2026-11-22] every adapter on this PC (tests).</param>
    public GameLink(Func<IPAddress, IPAddress?>? localFor = null, Func<IPAddress, NicFacts?>? factsFor = null, Func<string, IPAddress?>? resolve = null, bool watch = true,
        Func<IPAddress, string?>? routeFor = null, Func<IReadOnlyList<AdapterInfo>>? nics = null, Func<DateTimeOffset>? now = null)
    {
        _localFor = localFor ?? LocalAddressFor;
        _factsFor = factsFor ?? FactsForLocal;
        _resolve = resolve ?? Resolve;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        if (routeFor is not null || nics is not null) { _routeFor = routeFor; _nics = nics; }
        else if (localFor is null && factsFor is null) { _routeFor = OsNics.RouteFor; _nics = OsNics.All; }
        if (watch)
        {
            try
            {
                NetworkChange.NetworkAddressChanged += OnNetChange;
                NetworkChange.NetworkAvailabilityChanged += OnAvail;
            }
            catch (Exception) { }
        }
    }

    private void OnNetChange(object? s, EventArgs e) { Invalidate(); try { Changed?.Invoke(); } catch { } }
    private void OnAvail(object? s, NetworkAvailabilityEventArgs e) => OnNetChange(s, e);

    public void Invalidate() { lock (_gate) _cache = null; }

    public void Dispose()
    {
        try
        {
            NetworkChange.NetworkAddressChanged -= OnNetChange;
            NetworkChange.NetworkAvailabilityChanged -= OnAvail;
        }
        catch (Exception) { }
    }

    /// <summary>The worst kind over the game's routes; <paramref name="routes"/> lists each one (local UI only).</summary>
    public string Detect(IEnumerable<(string Target, string? Host)> targets, out IReadOnlyList<GameRoute> routes)
    {
        var list = targets.Where(t => !string.IsNullOrWhiteSpace(t.Host)).Select(t => (t.Target, Host: t.Host!.Trim())).ToList();
        var key = string.Join("|", list.Select(t => t.Target + "=" + t.Host));
        var now = _now();
        lock (_gate)
            // [2026-12-17] unknown is not cached: a NIC that comes up late must not stick
            if (_cache is { } c && c.Key == key && c.Kind is "wired" or "wifi" && now - c.At < CacheFor) { routes = c.Routes; return c.Kind; }
        IReadOnlyList<AdapterInfo>? all = null;
        if (_nics is not null) try { all = _nics(); } catch (Exception) { all = null; }
        var found = new List<(GameRoute Route, string Why, string Detail)>();
        foreach (var (target, host) in list)
        {
            string kind, why = "", detail = "";
            try
            {
                var ip = IPAddress.TryParse(host.Trim('[', ']'), out var a) ? a : _resolve(host);
                if (ip is null) { kind = "unresolved"; why = "no route"; }
                else
                {
                    var got = KindFor(ip, all, out why, out detail);
                    kind = got ?? "no route";
                    if (got is null && why.Length == 0) why = "no route";
                }
            }
            catch (Exception) { kind = "no route"; why = "no route"; }
            found.Add((new GameRoute(target, kind), why, detail));
        }
        // a route the OS couldn't answer for right now (DNS, adapter coming up) is skipped, not counted as unknown
        var known = found.Where(r => r.Route.Kind is not ("unresolved" or "no route")).Select(r => r.Route.Kind).ToList();
        string worst;
        lock (_gate)
        {
            if (known.Count > 0)
            {
                worst = Worst(known);
                // only a real wired / Wi-Fi answer is kept across a later lookup failure
                if (worst is "wired" or "wifi") { _lastGood = (worst, now); Why = ""; Detail = FirstDetail(found, worst); }
                else { Why = FirstWhy(found, "could not tell wired from Wi-Fi"); Detail = ""; }
            }
            else
            {
                worst = _lastGood is { } g && now - g.At < KeepLastGoodFor ? g.Kind : "unknown";
                Why = worst == "unknown" ? FirstWhy(found, "no route") : "";
                if (worst == "unknown") Detail = "";
            }
            routes = found.Select(r => r.Route.Kind == "no route" ? r.Route with { Kind = "unknown" } : r.Route).ToList();
            if (worst is "wired" or "wifi") _cache = (key, worst, routes, now);
            else _cache = null;
        }
        return worst;
    }

    private static string FirstWhy(List<(GameRoute Route, string Why, string Detail)> found, string fallback)
    {
        foreach (var r in found)
            if (r.Route.Kind == "unknown" && r.Why.Length > 0) return r.Why;
        foreach (var r in found)
            if (r.Why.Length > 0) return r.Why;
        return fallback;
    }

    private static string FirstDetail(List<(GameRoute Route, string Why, string Detail)> found, string worst)
    {
        foreach (var r in found)
            if (r.Route.Kind == worst && r.Detail.Length > 0) return r.Detail;
        return "";
    }

    /// <summary>The kind for one remote, or null when the OS lookup itself failed (no adapter found for the route).
    /// <paramref name="why"/> is a fixed phrase when the kind is unknown, else empty.</summary>
    private string? KindFor(IPAddress remote, IReadOnlyList<AdapterInfo>? all, out string why)
        => KindFor(remote, all, out why, out _);

    private string? KindFor(IPAddress remote, IReadOnlyList<AdapterInfo>? all, out string why, out string detail)
    {
        why = "";
        detail = "";
        if (_routeFor is not null && all is not null)
        {
            string? id;
            try { id = _routeFor(remote); } catch (Exception) { why = "no route"; return null; }
            if (id is null) { why = "no route"; return null; }
            var nic = all.FirstOrDefault(n => n.Id == id);
            if (nic is null)
            {
                // the route index is not in the adapter list (a filter, or Proton/Wine returning a bad index)
                var live = all.Where(n => n.Up && IsPhysicalLastHop(n) && Classify(n.Facts) is "wired" or "wifi").ToList();
                if (live.Count == 1) return Classify(live[0].Facts);
                why = "the route did not match an adapter";
                return null;
            }
            var kind = Follow(nic, all, out detail);
            if (kind == "unknown") { why = ExplainUnknown(nic.Facts); detail = ""; }
            return kind;
        }
        IPAddress? local;
        try { local = _localFor(remote); } catch (Exception) { why = "no route"; return null; }
        if (local is null) { why = "no route"; return null; }
        NicFacts? f;
        try { f = _factsFor(local); } catch (Exception) { why = "could not tell wired from Wi-Fi"; return null; }
        if (f is null) { why = "could not tell wired from Wi-Fi"; return null; }
        var one = Classify(f);
        if (one == "unknown") why = ExplainUnknown(f);
        return one;
    }

    /// <summary>[2026-12-20 VPN tag] True when any of the game's routes (matchmaker, relay hub, default internet route) goes out of a
    /// VPN / tunnel adapter. Looks at the route's own adapter before <see cref="Follow"/> looks under it. False when it can't tell.</summary>
    public bool DetectVpn(IEnumerable<(string Target, string? Host)> targets)
    {
        IReadOnlyList<AdapterInfo>? all = null;
        if (_nics is not null) try { all = _nics(); } catch (Exception) { all = null; }
        foreach (var (_, host) in targets)
        {
            if (string.IsNullOrWhiteSpace(host)) continue;
            try
            {
                var h = host.Trim();
                var ip = IPAddress.TryParse(h.Trim('[', ']'), out var a) ? a : _resolve(h);
                if (ip is null) continue;
                if (_routeFor is not null && all is not null)
                {
                    string? id;
                    try { id = _routeFor(ip); } catch (Exception) { continue; }
                    if (VpnDetect.RouteIsVpn(id, all)) return true;
                    continue;
                }
                // no route lookup: the local address the OS would send from
                var local = _localFor(ip);
                if (local is null) continue;
                if (VpnDetect.VpnAddress(local)) return true;
                var f = _factsFor(local);
                if (f is not null && VpnDetect.IsVpnAdapter(new AdapterInfo("local", f))) return true;
            }
            catch (Exception) { }
        }
        return false;
    }

    public string KindForRemote(IPAddress remote)
    {
        IReadOnlyList<AdapterInfo>? all = null;
        if (_nics is not null) try { all = _nics(); } catch (Exception) { }
        return KindFor(remote, all, out _) ?? "unknown";
    }

    /// <summary>wifi &lt; unknown &lt; wired.</summary>
    public static string Worst(IEnumerable<string> kinds)
    {
        var best = 2;
        foreach (var k in kinds) best = Math.Min(best, k switch { "wired" => 2, "wifi" => 0, _ => 1 });
        return best switch { 2 => "wired", 0 => "wifi", _ => "unknown" };
    }

    private static readonly string[] WifiWords = { "wi-fi", "wifi", "wireless", "wlan", "wlp", "wlx", "802.11", "airport" };
    private static readonly string[] VirtualWords =
    {
        "virtual", "vpn", "tap-", "tap ", "tap0", "wintun", "wireguard", "tailscale", "zerotier", "hamachi", "openvpn", "hyper-v",
        "vmware", "virtualbox", "vethernet", "npcap", "loopback", "teredo", "isatap", "6to4", "anyconnect", "fortinet", "globalprotect",
        "nordlynx", "radmin", "softether", "parsec", "pangp", "cloudflare warp", "protonvpn", "proton vpn", "mullvad", "expressvpn", "n2n", "network bridge",
        "mac bridge", "multiplexor", "kernel debug",
    };
    private static readonly string[] BridgeWords = { "hyper-v virtual ethernet", "vethernet", "network bridge", "mac bridge", "virtual switch", "multiplexor" };
    private static readonly string[] TetherWords = { "remote ndis", "rndis", "apple mobile device ethernet", "iphone", "android", "mobile broadband", "wwan" };
    private static readonly string[] PowerlineWords = { "powerline", "homeplug" };

    // IANA ifType values that are never a wired / Wi-Fi last hop. ifType 1 (other) is NOT here: some Ethernet and
    // Wi-Fi drivers report it, and the medium below still decides.
    private static readonly int[] NonLinkIfTypes = { 23 /*ppp*/, 24 /*loopback*/, 28 /*slip*/, 37 /*atm*/, 63 /*isdn*/, 131 /*tunnel*/, 243, 244 /*wwan*/ };
    private const int IfWifi = 71, IfPropVirtual = 53;
    // NDIS_PHYSICAL_MEDIUM
    private const int MedUnspecified = 0, MedWirelessLan = 1, MedPowerLine = 4, MedWirelessWan = 8, MedNative80211 = 9, MedBluetooth = 10, MedWiMax = 12, Med8023 = 14;
    // NDIS_MEDIUM (not the physical medium). 0 is 802.3 only when this field was actually read.
    private const int MediaNative80211 = 16, MediaWirelessWan = 9;

    /// <summary>Ethernet-family ifTypes. 6 is the common one; 7/11/26/62/69/117 show up on older and multi-gig drivers,
    /// and 161 is a link-aggregation team of Ethernet ports.</summary>
    private static bool EthernetIf(int ifType) => ifType is 6 or 7 or 11 or 26 or 62 or 69 or 117 or 161;

    private static bool EthernetType(NetworkInterfaceType t) => t is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
        or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.Ethernet3Megabit;

    /// <summary>The classification rules for ONE adapter (pure; see the class summary). A virtual adapter is unknown
    /// here; <see cref="Follow"/> looks under it.</summary>
    public static string Classify(NicFacts f)
    {
        if (f.Type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp
            or NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 or NetworkInterfaceType.Slip or NetworkInterfaceType.Isdn
            or NetworkInterfaceType.BasicIsdn or NetworkInterfaceType.PrimaryIsdn or NetworkInterfaceType.GenericModem or NetworkInterfaceType.Atm)
            return "unknown";
        if (NonLinkIfTypes.Contains(f.IfType)) return "unknown";
        var d = (f.Description ?? "").ToLowerInvariant();
        // Wi-Fi Direct / hosted-network virtual adapters are not a last hop
        if (IsWifiDirect(f)) return "unknown";
        // Wi-Fi from the OS, the wireless medium, or the NDIS media type, before any Ethernet guess
        if (f.IsWlan || f.Type == NetworkInterfaceType.Wireless80211 || f.IfType == IfWifi || f.Medium is MedWirelessLan or MedNative80211 || f.Media == MediaNative80211)
            return "wifi";
        if (f.Medium is MedWirelessWan or MedBluetooth or MedWiMax or MedPowerLine || f.Media == MediaWirelessWan) return "unknown";
        if (f.IsTether || f.IsVirtual) return "unknown";
        if (WifiWords.Any(d.Contains)) return "wifi";
        if (VirtualWords.Any(d.Contains) || TetherWords.Any(d.Contains) || PowerlineWords.Any(d.Contains)) return "unknown";
        if (f.IfType == IfPropVirtual) return "unknown";
        // A clear 802.3 medium is wired even when ifType is "other" (1) or the hardware flag was left unset.
        if (f.Medium == Med8023) return "wired";
        // Ethernet ifType and not a known non-Ethernet medium (those returned above). An unspecified or "other"
        // medium still counts. Hardware false with no 802.3 medium stays unknown (WAN Miniport).
        if (EthernetIf(f.IfType) && f.Hardware != false) return "wired";
        if (f.Hardware == false) return "unknown";
        if ((f.IfType == 0 || f.IfType == 1) && EthernetType(f.Type)) return "wired";
        // NDIS says 802.3 and nothing above called it a tunnel, tether or virtual adapter
        if (f.Media == 0 && (f.Medium is MedUnspecified or < 0) && f.IfType is 0 or 1) return "wired";
        return "unknown";
    }

    /// <summary>A fixed phrase for an adapter that classified as unknown. No names, SSIDs or addresses.</summary>
    public static string ExplainUnknown(NicFacts f)
    {
        var d = (f.Description ?? "").ToLowerInvariant();
        if (IsWifiDirect(f)) return "could not tell wired from Wi-Fi";
        if (f.IsTether || TetherWords.Any(d.Contains)) return "mobile tethering";
        if (f.Type is NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 || f.IfType is 243 or 244
            || f.Medium is MedWirelessWan or MedBluetooth or MedWiMax || f.Media == MediaWirelessWan)
            return "mobile broadband";
        if (f.Medium == MedPowerLine || PowerlineWords.Any(d.Contains)) return "powerline";
        if (IsLayer(f)) return "virtual adapter with no physical adapter under it";
        return "could not tell wired from Wi-Fi";
    }

    /// <summary>A virtual adapter worth looking under: a switch / bridge / VPN / TAP / tunnel, but not tethering, mobile
    /// broadband, loopback or Wi-Fi (those are answers, not layers).</summary>
    public static bool IsLayer(NicFacts f)
    {
        var d = (f.Description ?? "").ToLowerInvariant();
        if (f.IsTether || TetherWords.Any(d.Contains) || PowerlineWords.Any(d.Contains)) return false;
        if (f.Type == NetworkInterfaceType.Loopback || f.IfType == 24 || d.Contains("loopback")) return false;
        if (f.Type is NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 || f.IfType is 243 or 244 || f.Medium is MedWirelessWan or MedBluetooth or MedWiMax || f.Media == MediaWirelessWan) return false;
        if (IsWifiDirect(f)) return false;
        // a real wired or Wi-Fi answer is the NIC itself, even when the hardware flag is missing
        if (Classify(f) is "wired" or "wifi") return false;
        return f.IsVirtual || f.Hardware == false || f.IfType is IfPropVirtual or 131 or 23 || f.Type is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp
            || VirtualWords.Any(d.Contains);
    }

    /// <summary>A switch / bridge (its real NIC is bound under it and has no address of its own).</summary>
    public static bool IsBridge(AdapterInfo n) =>
        n.Members is { Count: > 0 } || BridgeWords.Any((n.Facts.Description ?? "").ToLowerInvariant().Contains)
        || BridgeWords.Any((n.Name ?? "").ToLowerInvariant().Contains);

    private static bool IsHyperVSwitch(AdapterInfo n)
    {
        var s = ((n.Name ?? "") + " " + (n.Facts.Description ?? "")).ToLowerInvariant();
        return s.Contains("vethernet") || s.Contains("hyper-v virtual ethernet");
    }

    /// <summary>Wi-Fi Direct / hosted-network virtual adapters. Never a wired / Wi-Fi last hop.</summary>
    public static bool IsWifiDirect(NicFacts f)
    {
        var d = (f.Description ?? "").ToLowerInvariant();
        return d.Contains("wi-fi direct") || d.Contains("wifi direct") || d.Contains("wifi-direct")
            || d.Contains("hosted network virtual adapter");
    }

    /// <summary>A Default Switch, WSL or internal Hyper-V switch: no physical NIC is bound under it.</summary>
    public static bool IsNatOrInternalSwitch(AdapterInfo n)
    {
        if (IsHyperVSwitch(n) && n.Members is { Count: 0 }) return true;
        var s = ((n.Name ?? "") + " " + (n.Facts.Description ?? "")).ToLowerInvariant();
        return s.Contains("default switch") || s.Contains("wsl") || s.Contains("(internal");
    }

    private static bool IsPhysicalLastHop(AdapterInfo n) =>
        !IsWifiDirect(n.Facts) && !IsLayer(n.Facts) && Classify(n.Facts) is "wired" or "wifi";

    private static bool WifiIsOff(AdapterInfo n) =>
        Classify(n.Facts) == "wifi" && (n.AdminOff || n.RadioOff || !n.Up);

    /// <summary>When the Hyper-V binding is unknown, keep Ethernet over Wi-Fi, and drop a Wi-Fi adapter that is
    /// disabled or has its radio off when a wired candidate exists.</summary>
    private static List<AdapterInfo> PreferWiredWhenUnknown(List<AdapterInfo> cands)
    {
        if (cands.Any(n => Classify(n.Facts) == "wired"))
        {
            cands = cands.Where(n => Classify(n.Facts) != "wifi" || !WifiIsOff(n)).ToList();
            if (cands.Any(n => Classify(n.Facts) == "wired") && cands.Any(n => Classify(n.Facts) == "wifi"))
                cands = cands.Where(n => Classify(n.Facts) == "wired").ToList();
        }
        return cands;
    }

    /// <summary>Physical NICs that can answer for a route. Bound members keep a down NIC; Wi-Fi Direct never counts.</summary>
    private static List<AdapterInfo> UnderBridge(AdapterInfo route, IReadOnlyList<AdapterInfo> all)
    {
        bool Answer(AdapterInfo n) => n.Id != route.Id && IsPhysicalLastHop(n);
        if (route.Members is { Count: > 0 } m)
            return all.Where(n => m.Contains(n.Id) && Answer(n)).ToList();
        // Linux bridges keep the original no-address / gateway lookup
        if (!IsHyperVSwitch(route))
        {
            var under = all.Where(n => Answer(n) && !n.HasIp).ToList();
            if (under.Count == 0) under = all.Where(n => Answer(n) && n.Up && n.HasGateway).ToList();
            return under;
        }
        if (IsNatOrInternalSwitch(route))
        {
            var gw = PreferWiredWhenUnknown(all.Where(n => Answer(n) && n.Up && n.HasGateway).ToList());
            if (gw.Count > 0) return gw;
            // a lone down Ethernet still counts (same as an external switch's bound NIC)
            var wiredDown = all.Where(n => Answer(n) && Classify(n.Facts) == "wired").ToList();
            if (wiredDown.Count == 1 && all.Count(Answer) == 1) return wiredDown;
            return new List<AdapterInfo>();
        }
        // binding unknown: NICs with no address of their own (bound to an external switch), including a down Ethernet
        var noIp = PreferWiredWhenUnknown(all.Where(n => Answer(n) && !n.HasIp).ToList());
        if (noIp.Count > 0) return noIp;
        return PreferWiredWhenUnknown(all.Where(n => Answer(n) && n.Up && n.HasGateway).ToList());
    }

    /// <summary>
    /// [2026-11-22] The kind for the adapter a route goes out of. A real NIC is classified as is. A switch / bridge is
    /// followed to its ports (Linux members) or to the physical NIC bound to a Hyper-V external switch. A VPN / N2N /
    /// TAP / tunnel is followed to the real NIC(s) with a default gateway, which carry its packets. Several candidates:
    /// the worst. Nothing under it: unknown.
    /// [2026-12-17] A Hyper-V NAT switch (Default Switch, WSL) keeps the physical NIC's address, so it is not the
    /// "no address" case: the NIC that still has the gateway is used. A bound NIC the OS reports as down still counts.
    /// If that finds nothing and only one physical adapter is up, that adapter is the answer.
    /// [2027-01-01] An unrelated Wi-Fi adapter that is off, down or Wi-Fi Direct is not treated as under the switch.
    /// When the bound NIC cannot be named, Ethernet is preferred over Wi-Fi.
    /// </summary>
    public static string Follow(AdapterInfo route, IReadOnlyList<AdapterInfo> all) => Follow(route, all, out _);

    public static string Follow(AdapterInfo route, IReadOnlyList<AdapterInfo> all, out string detail)
    {
        detail = "";
        if (!IsLayer(route.Facts)) return Classify(route.Facts);
        bool Answer(AdapterInfo n) => n.Id != route.Id && IsPhysicalLastHop(n);
        List<AdapterInfo> under;
        if (IsBridge(route))
            under = UnderBridge(route, all);
        else
        {
            under = all.Where(n => Answer(n) && n.Up && n.HasGateway).ToList();
            // a VPN that is itself bridged / switched: look for the switch with the gateway, then under it
            if (under.Count == 0)
                foreach (var sw in all.Where(n => n.Id != route.Id && n.Up && n.HasGateway && IsBridge(n)))
                    under.AddRange(UnderBridge(sw, all));
        }
        if (under.Count == 0)
        {
            var live = all.Where(n => Answer(n) && n.Up).ToList();
            if (live.Count == 1) under = live;
        }
        if (under.Count == 0) return "unknown";
        var kind = Worst(under.Select(n => Classify(n.Facts)).Distinct());
        detail = FollowDetail(route, under, kind, all);
        return kind;
    }

    private static string FollowDetail(AdapterInfo route, List<AdapterInfo> under, string kind, IReadOnlyList<AdapterInfo> all)
    {
        var sw = IsHyperVSwitch(route) ? route
            : all.FirstOrDefault(n => n.Id != route.Id && n.Up && n.HasGateway && IsHyperVSwitch(n));
        if (sw is null) return "";
        var medium = kind == "wifi" ? "Wi-Fi" : "Ethernet";
        var nic = under[0];
        var nicLabel = string.IsNullOrWhiteSpace(nic.Name) ? medium : nic.Name!;
        var swLabel = string.IsNullOrWhiteSpace(sw.Name) ? "Hyper-V switch" : sw.Name!;
        return swLabel + " bound to " + nicLabel;
    }

    /// <summary>
    /// [2026-12-17] Wine and Proton report the Linux interface name as the adapter description and leave the physical
    /// medium unset, so Wi-Fi looks like Ethernet. When <paramref name="root"/> has that name, fold in sysfs
    /// (wireless / <c>DEVTYPE=wlan</c>, bridge, tether). No-op when the name is not an interface directory.
    /// The name is only used as a path on this PC.
    /// </summary>
    public static NicFacts WithLinuxName(NicFacts f, string? altName = null, string root = "/sys/class/net")
    {
        foreach (var name in new[] { f.Description, altName })
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var trimmed = name.Trim();
            if (trimmed.IndexOfAny(new[] { '/', '\\', '\0', ' ' }) >= 0 || trimmed is "." or "..") continue;
            try
            {
                if (!Directory.Exists(Path.Combine(root, trimmed))) continue;
            }
            catch (Exception) { continue; }
            var l = LinuxSysfs.Read(trimmed, root);
            if (!l.IsWlan && !l.IsVirtual && !l.IsTether) return f;
            return f with { IsWlan = f.IsWlan || l.IsWlan, IsVirtual = f.IsVirtual || l.IsVirtual, IsTether = f.IsTether || l.IsTether };
        }
        return f;
    }

    // ------------------------------------------------------------------ OS lookups

    public static IPAddress? Resolve(string host)
    {
        try
        {
            var addrs = Dns.GetHostAddresses(host);
            return addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.FirstOrDefault();
        }
        catch (Exception) { return null; }
    }

    /// <summary>The local address the OS would use to reach <paramref name="remote"/> (a UDP connect sends nothing).</summary>
    public static IPAddress? LocalAddressFor(IPAddress remote)
    {
        try
        {
            using var s = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(new IPEndPoint(remote, 9));
            return (s.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (Exception) { return null; }
    }

    public static NicFacts? FactsForLocal(IPAddress local)
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (!nic.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(local))) continue;
                return FactsOf(nic);
            }
        }
        catch (Exception) { }
        return null;
    }

    public static NicFacts FactsOf(NetworkInterface nic)
    {
        NicFacts f;
        if (OperatingSystem.IsWindows())
        {
            var row = WindowsIfTable.ForGuid(nic.Id);
            f = new NicFacts(nic.NetworkInterfaceType, nic.Description ?? "", IsWlan: WindowsWlan.Has(nic.Id),
                IfType: row?.IfType ?? 0, Medium: row?.Medium ?? -1, Hardware: row?.Hardware, Media: row?.Media ?? -1);
        }
        else if (OperatingSystem.IsLinux())
        {
            var l = LinuxSysfs.Read(nic.Name);
            // ifType / medium from sysfs so a driver .NET calls "Unknown" still classifies
            var ifType = l.IsWlan ? IfWifi : l.IsVirtual || l.IsTether ? 0 : 6;
            var medium = l.IsWlan ? MedNative80211 : l.IsVirtual || l.IsTether ? -1 : Med8023;
            f = new NicFacts(nic.NetworkInterfaceType, "", l.IsWlan, l.IsVirtual, l.IsTether, IfType: ifType, Medium: medium, Hardware: l.IsVirtual ? false : null);
        }
        else f = new NicFacts(nic.NetworkInterfaceType, nic.Description ?? "");
        return WithLinuxName(f, nic.Name);
    }
}

/// <summary>
/// [2026-11-22] The OS side of <see cref="GameLink"/>: every adapter (with what's needed to follow virtual ones) and
/// the adapter a route goes out of. Ids are interface indexes (Windows) or names (Linux); none of it leaves the PC.
/// </summary>
public static class OsNics
{
    public static string? RouteFor(IPAddress remote)
    {
        if (OperatingSystem.IsWindows() && WindowsIfTable.BestInterface(remote) is { } idx) return idx.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var local = GameLink.LocalAddressFor(remote);
        if (local is null) return null;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                if (nic.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(local)))
                    return OperatingSystem.IsWindows() ? IndexOf(nic)?.ToString(System.Globalization.CultureInfo.InvariantCulture) : nic.Name;
        }
        catch (Exception) { }
        return null;
    }

    private static int? IndexOf(NetworkInterface nic)
    {
        var p = nic.GetIPProperties();
        try { return p.GetIPv4Properties()?.Index; } catch (Exception) { }
        try { return p.GetIPv6Properties()?.Index; } catch (Exception) { }
        return null;
    }

    /// <summary>Bridge or bond ports when <paramref name="description"/> or <paramref name="alt"/> is a Linux interface name. Empty on Windows.</summary>
    private static IReadOnlyList<string> LinuxMembers(string? description, string? alt)
    {
        foreach (var name in new[] { description, alt })
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var t = name.Trim();
            if (t.IndexOfAny(new[] { '/', '\\', '\0', ' ' }) >= 0 || t is "." or "..") continue;
            var m = LinuxSysfs.Members(t);
            if (m.Count > 0) return m;
        }
        return Array.Empty<string>();
    }

    private static bool Routable(IPAddress a) =>
        !IPAddress.IsLoopback(a) && !a.IsIPv6LinkLocal && !(a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is [169, 254, ..]);

    private static IReadOnlyList<IPAddress>? V4Of(NetworkInterface? nic)
    {
        if (nic is null) return null;
        try { return nic.GetIPProperties().UnicastAddresses.Select(u => u.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList(); }
        catch (Exception) { return null; }
    }

    private static bool Gateway(NetworkInterface nic)
    {
        try { return nic.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any)); }
        catch (Exception) { return false; }
    }

    public static IReadOnlyList<AdapterInfo> All()
    {
        var list = new List<AdapterInfo>();
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); } catch (Exception) { nics = Array.Empty<NetworkInterface>(); }
        if (OperatingSystem.IsWindows())
        {
            // the NDIS table also has NICs bound only to a Hyper-V switch / bridge (no IP stack, not in the .NET list)
            var rows = WindowsIfTable.Rows();
            if (rows.Count > 0)
            {
                var byGuid = nics.Where(n => Guid.TryParse(n.Id.Trim('{', '}'), out _)).GroupBy(n => Guid.Parse(n.Id.Trim('{', '}'))).ToDictionary(g => g.Key, g => g.First());
                foreach (var r in rows)
                {
                    if (r.Filter) continue;
                    byGuid.TryGetValue(r.Guid, out var nic);
                    var facts = GameLink.WithLinuxName(new NicFacts(nic?.NetworkInterfaceType ?? NetworkInterfaceType.Unknown, r.Description, IsWlan: WindowsWlan.Has(r.Guid.ToString("D")),
                        IfType: r.IfType, Medium: r.Medium, Hardware: r.Hardware, Media: r.Media), nic?.Name);
                    bool hasIp = false;
                    try { hasIp = nic is not null && nic.GetIPProperties().UnicastAddresses.Any(u => Routable(u.Address)); } catch (Exception) { }
                    // Wine/Proton: the description is the Linux name, and bridge ports are only in sysfs
                    var members = LinuxMembers(r.Description, nic?.Name);
                    var id = r.Index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    list.Add(new AdapterInfo(id, facts, r.Up && r.Connected && r.AdminUp, hasIp, nic is not null && Gateway(nic), members.Count > 0 ? members : null, V4Of(nic),
                        AdminOff: !r.AdminUp, RadioOff: WindowsWlan.RadioOff(r.Guid.ToString("D")), Name: nic?.Name));
                }
                return WindowsHyperV.Bind(list);
            }
            // GetIfTable2 failed (older Proton / Wine). Fall through to the .NET list and sysfs.
        }
        foreach (var nic in nics)
        {
            bool hasIp = false;
            try { hasIp = nic.GetIPProperties().UnicastAddresses.Any(u => Routable(u.Address)); } catch (Exception) { }
            var members = OperatingSystem.IsLinux() || Directory.Exists("/sys/class/net") ? LinuxSysfs.Members(nic.Name) : Array.Empty<string>();
            var id = OperatingSystem.IsWindows()
                ? IndexOf(nic)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? nic.Name
                : nic.Name;
            var adminOff = nic.OperationalStatus == OperationalStatus.Down && OperatingSystem.IsWindows();
            list.Add(new AdapterInfo(id, GameLink.FactsOf(nic), nic.OperationalStatus == OperationalStatus.Up, hasIp, Gateway(nic), members, V4Of(nic),
                AdminOff: adminOff, RadioOff: OperatingSystem.IsWindows() && WindowsWlan.RadioOff(nic.Id),
                Name: OperatingSystem.IsWindows() ? nic.Name : null));
        }
        return OperatingSystem.IsWindows() ? WindowsHyperV.Bind(list) : list;
    }
}

/// <summary>
/// [2026-11-22] Windows IP Helper: GetBestInterfaceEx (which adapter the OS routes a remote out of) and GetIfTable2
/// (ifType, NDIS physical medium, hardware / filter flags). MIB_IF_ROW2 offsets are for x64 and x86 alike (no pointers).
/// </summary>
public static class WindowsIfTable
{
    public sealed record Row(int Index, Guid Guid, string Description, int IfType, int Medium, bool Hardware, bool Filter, bool Up, bool Connected, int Media = 0, bool AdminUp = true);

    private const int RowSize = 1352;
    private const int OffIndex = 8, OffGuid = 12, OffDescription = 542, OffType = 1128, OffNdisMedium = 1136, OffMedium = 1140, OffFlags = 1152, OffOper = 1156, OffAdmin = 1160, OffMedia = 1164;

    /// <summary>Parse one MIB_IF_ROW2 (pure; tests feed it bytes).</summary>
    public static Row Parse(ReadOnlySpan<byte> r)
    {
        var desc = System.Text.Encoding.Unicode.GetString(r.Slice(OffDescription, 514));
        var z = desc.IndexOf('\0');
        if (z >= 0) desc = desc[..z];
        var flags = r[OffFlags];
        return new Row(I(r, OffIndex), new Guid(r.Slice(OffGuid, 16)), desc, I(r, OffType), I(r, OffMedium),
            Hardware: (flags & 0x01) != 0, Filter: (flags & 0x02) != 0, Up: I(r, OffOper) == 1, Connected: I(r, OffMedia) != 2, Media: I(r, OffNdisMedium),
            AdminUp: I(r, OffAdmin) != 2);
    }

    private static int I(ReadOnlySpan<byte> r, int off) => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(r.Slice(off, 4));

    public static IReadOnlyList<Row> Rows()
    {
        var list = new List<Row>();
        if (!OperatingSystem.IsWindows()) return list;
        IntPtr t = IntPtr.Zero;
        try
        {
            if (GetIfTable2(out t) != 0 || t == IntPtr.Zero) return list;
            var n = Marshal.ReadInt32(t);
            var buf = new byte[RowSize];
            for (var i = 0; i < n && i < 1024; i++)
            {
                Marshal.Copy(t + 8 + i * RowSize, buf, 0, RowSize);
                list.Add(Parse(buf));
            }
        }
        catch (Exception) { }
        finally { try { if (t != IntPtr.Zero) FreeMibTable(t); } catch { } }
        return list;
    }

    public static Row? ForGuid(string? nicId) =>
        nicId is not null && Guid.TryParse(nicId.Trim('{', '}'), out var g) ? Rows().FirstOrDefault(r => r.Guid == g && !r.Filter) : null;

    /// <summary>The interface index the OS would send to <paramref name="remote"/> from (route lookup, nothing sent).</summary>
    public static int? BestInterface(IPAddress remote)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            byte[] sa;
            if (remote.AddressFamily == AddressFamily.InterNetwork)
            {
                sa = new byte[16];
                sa[0] = 2;   // AF_INET (little endian ushort)
                remote.GetAddressBytes().CopyTo(sa, 4);
            }
            else if (remote.AddressFamily == AddressFamily.InterNetworkV6)
            {
                sa = new byte[28];
                sa[0] = 23;  // AF_INET6
                remote.GetAddressBytes().CopyTo(sa, 8);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sa.AsSpan(24), (uint)remote.ScopeId);
            }
            else return null;
            return GetBestInterfaceEx(sa, out var idx) == 0 ? (int)idx : null;
        }
        catch (Exception) { return null; }
    }

    [DllImport("iphlpapi.dll")] private static extern int GetIfTable2(out IntPtr table);
    [DllImport("iphlpapi.dll")] private static extern void FreeMibTable(IntPtr memory);
    [DllImport("iphlpapi.dll")] private static extern int GetBestInterfaceEx(byte[] destAddr, out uint bestIfIndex);
}

/// <summary>Linux: /sys/class/net/&lt;if&gt; facts. Interface names never leave this class's caller.</summary>
public static class LinuxSysfs
{
    public sealed record Facts(bool IsWlan, bool IsVirtual, bool IsTether);
    private static readonly string[] TetherDrivers = { "rndis_host", "cdc_ether", "cdc_ncm", "ipheth", "qmi_wwan", "cdc_mbim", "huawei_cdc_ncm" };

    /// <summary>[2026-11-22] A bridge's ports (brif/) or a bond's slaves (bonding/slaves); empty otherwise.</summary>
    public static IReadOnlyList<string> Members(string? name, string root = "/sys/class/net")
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0 || name is "." or "..") return Array.Empty<string>();
        try
        {
            var dir = Path.Combine(root, name);
            var brif = Path.Combine(dir, "brif");
            if (Directory.Exists(brif)) return Directory.GetFileSystemEntries(brif).Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToList();
            var slaves = Path.Combine(dir, "bonding", "slaves");
            if (File.Exists(slaves)) return File.ReadAllText(slaves).Split(new[] { ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (Exception) { }
        return Array.Empty<string>();
    }

    public static Facts Read(string? name, string root = "/sys/class/net")
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0 || name is "." or "..") return new(false, true, false);
        try
        {
            var dir = Path.Combine(root, name);
            var uevent = File.Exists(Path.Combine(dir, "uevent")) ? File.ReadAllText(Path.Combine(dir, "uevent")) : "";
            var devtype = uevent.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("DEVTYPE=", StringComparison.Ordinal))?["DEVTYPE=".Length..] ?? "";
            var wlan = Directory.Exists(Path.Combine(dir, "wireless")) || Directory.Exists(Path.Combine(dir, "phy80211")) || devtype == "wlan";
            var hasDevice = Directory.Exists(Path.Combine(dir, "device"));
            var isVirtual = !hasDevice || File.Exists(Path.Combine(dir, "tun_flags")) || devtype is "bridge" or "vlan" or "wireguard" or "bond" or "macvlan" or "veth";
            var tether = devtype == "wwan";
            var drv = Path.Combine(dir, "device", "driver");
            if (hasDevice && Directory.Exists(drv))
            {
                var target = new DirectoryInfo(drv).ResolveLinkTarget(true)?.Name ?? new DirectoryInfo(drv).Name;
                if (TetherDrivers.Contains(target)) tether = true;
            }
            return new(wlan, isVirtual, tether);
        }
        // a failed read is "not known", not "virtual": calling it virtual made every adapter unknown
        catch (Exception) { return new(false, false, false); }
    }
}

/// <summary>Windows Native Wi-Fi: GUIDs of the adapters the WLAN service manages (USB dongles included).</summary>
public static class WindowsWlan
{
    private static (HashSet<string> Ids, DateTimeOffset At)? _cache;
    private static readonly object Gate = new();

    public static bool Has(string? nicId)
    {
        if (string.IsNullOrWhiteSpace(nicId) || !OperatingSystem.IsWindows()) return false;
        HashSet<string> ids;
        lock (Gate)
        {
            Refresh();
            ids = _cache!.Value.Ids;
        }
        return Guid.TryParse(nicId.Trim('{', '}'), out var g) && ids.Contains(g.ToString("D"));
    }

    /// <summary>True when Native Wi-Fi reports the software or hardware radio off for this adapter.</summary>
    public static bool RadioOff(string? nicId)
    {
        if (string.IsNullOrWhiteSpace(nicId) || !OperatingSystem.IsWindows()) return false;
        HashSet<string> off;
        lock (Gate)
        {
            Refresh();
            off = _radioOff;
        }
        return Guid.TryParse(nicId.Trim('{', '}'), out var g) && off.Contains(g.ToString("D"));
    }

    private static HashSet<string> _radioOff = new(StringComparer.OrdinalIgnoreCase);

    private static void Refresh()
    {
        if (_cache is { } c && DateTimeOffset.UtcNow - c.At <= TimeSpan.FromSeconds(30)) return;
        var (ids, radioOff) = Enumerate();
        _cache = (ids, DateTimeOffset.UtcNow);
        _radioOff = radioOff;
    }

    private static (HashSet<string> Ids, HashSet<string> RadioOff) Enumerate()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var radioOff = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IntPtr h = IntPtr.Zero, list = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out h) != 0) return (set, radioOff);
            if (WlanEnumInterfaces(h, IntPtr.Zero, out list) != 0) return (set, radioOff);
            var n = Marshal.ReadInt32(list);
            const int itemSize = 16 + 512 + 4;   // GUID + WCHAR[256] + WLAN_INTERFACE_STATE
            for (var i = 0; i < n && i < 64; i++)
            {
                var bytes = new byte[16];
                Marshal.Copy(list + 8 + i * itemSize, bytes, 0, 16);
                var guid = new Guid(bytes);
                var id = guid.ToString("D");
                set.Add(id);
                if (IsRadioOff(h, guid)) radioOff.Add(id);
            }
        }
        catch (Exception) { }   // no wlanapi.dll (Server Core) or WLAN service stopped: description rules still apply
        finally
        {
            try { if (list != IntPtr.Zero) WlanFreeMemory(list); } catch { }
            try { if (h != IntPtr.Zero) WlanCloseHandle(h, IntPtr.Zero); } catch { }
        }
        return (set, radioOff);
    }

    private static bool IsRadioOff(IntPtr handle, Guid guid)
    {
        IntPtr data = IntPtr.Zero;
        try
        {
            if (WlanQueryInterface(handle, ref guid, 4 /* wlan_intf_opcode_radio_state */, IntPtr.Zero, out _, out data, out _) != 0 || data == IntPtr.Zero)
                return false;
            var phys = Marshal.ReadInt32(data);
            const int phySize = 12;   // dwPhyIndex + software + hardware DOT11_RADIO_STATE
            for (var i = 0; i < phys && i < 64; i++)
            {
                var software = Marshal.ReadInt32(data + 4 + i * phySize + 4);
                var hardware = Marshal.ReadInt32(data + 4 + i * phySize + 8);
                if (software == 2 || hardware == 2) return true;   // dot11_radio_state_off
            }
        }
        catch (Exception) { }
        finally { try { if (data != IntPtr.Zero) WlanFreeMemory(data); } catch { } }
        return false;
    }

    [DllImport("wlanapi.dll")] private static extern int WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);
    [DllImport("wlanapi.dll")] private static extern int WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);
    [DllImport("wlanapi.dll")] private static extern int WlanQueryInterface(IntPtr hClientHandle, ref Guid pInterfaceGuid, int opCode, IntPtr pReserved, out int pdwDataSize, out IntPtr ppData, out int pWlanOpcodeValueType);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr pMemory);
    [DllImport("wlanapi.dll")] private static extern int WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);
}

/// <summary>
/// [2027-01-01] Maps each Hyper-V vEthernet adapter to the physical NIC bound to its external switch.
/// Prefers MSFT_NetAdapterBindingSettingData in root\StandardCimv2 (no admin). Falls back to
/// root\virtualization\v2 when that namespace is readable. Linux / macOS never call this.
/// </summary>
public static class WindowsHyperV
{
    public sealed record CimNic(string Id, string Name, string Description, string Guid);
    public sealed record CimBind(string AdapterName, string ComponentId, bool Enabled);

    private static (IReadOnlyList<AdapterInfo> Bound, DateTimeOffset At, int Count)? _cache;
    private static readonly object Gate = new();

    /// <summary>Fill <see cref="AdapterInfo.Members"/> for Hyper-V switches. No-op when the lookup finds nothing.</summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<AdapterInfo> Bind(IReadOnlyList<AdapterInfo> all)
    {
        if (!OperatingSystem.IsWindows() || all.Count == 0) return all;
        lock (Gate)
        {
            if (_cache is { } c && DateTimeOffset.UtcNow - c.At < TimeSpan.FromSeconds(30) && c.Count == all.Count)
                return c.Bound;
        }
        IReadOnlyList<AdapterInfo> bound;
        try { bound = Bind(all, ReadNics(), ReadBindings(), ReadSwitchPorts()); }
        catch (Exception) { bound = all; }
        lock (Gate) _cache = (bound, DateTimeOffset.UtcNow, all.Count);
        return bound;
    }

    /// <summary>Pure mapping used by tests and by <see cref="Bind(IReadOnlyList{AdapterInfo})"/>.</summary>
    public static IReadOnlyList<AdapterInfo> Bind(IReadOnlyList<AdapterInfo> all, IReadOnlyList<CimNic> nics, IReadOnlyList<CimBind> binds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? switchPorts = null)
    {
        if (all.Count == 0) return all;
        var byName = nics.Where(n => n.Name.Length > 0).GroupBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var byGuid = nics.Where(n => n.Guid.Length > 0).GroupBy(n => NormGuid(n.Guid), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var idByNic = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in all)
        {
            if (!string.IsNullOrWhiteSpace(a.Name) && byName.TryGetValue(a.Name, out var cn)) idByNic[cn.Id] = a.Id;
        }
        foreach (var n in nics)
            if (!idByNic.ContainsKey(n.Id))
            {
                var match = all.FirstOrDefault(a => a.Id == n.Id);
                if (match is not null) idByNic[n.Id] = match.Id;
            }

        var boundPhysical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in binds)
        {
            if (!b.Enabled) continue;
            if (!IsSwitchComponent(b.ComponentId)) continue;
            if (byName.TryGetValue(b.AdapterName, out var nic) && idByNic.TryGetValue(nic.Id, out var id))
                boundPhysical.Add(id);
        }

        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var a in all)
        {
            if (!IsHyperVSwitch(a)) continue;
            if (GameLink.IsNatOrInternalSwitch(a) || IsNatName(a, nics))
            {
                map[a.Id] = Array.Empty<string>();
                continue;
            }
            if (switchPorts is not null && switchPorts.TryGetValue(SwitchKey(a, nics), out var ports) && ports.Count > 0)
            {
                var ids = ports.Select(p => ResolvePort(p, byGuid, idByNic, all)).Where(id => id is not null).Select(id => id!).Distinct().ToList();
                if (ids.Count > 0) { map[a.Id] = ids; continue; }
            }
            if (boundPhysical.Count == 1)
                map[a.Id] = boundPhysical.ToList();
        }

        if (map.Count == 0) return all;
        return all.Select(a => map.TryGetValue(a.Id, out var m) ? a with { Members = m } : a).ToList();
    }

    private static bool IsSwitchComponent(string id)
    {
        var c = (id ?? "").ToLowerInvariant();
        return c is "vms_pp" or "ms_vmsmp" or "vms_vsf" || c.Contains("vmsmp") || c.Contains("vms_pp");
    }

    private static bool IsHyperVSwitch(AdapterInfo a)
    {
        var s = ((a.Name ?? "") + " " + (a.Facts.Description ?? "")).ToLowerInvariant();
        return s.Contains("vethernet") || s.Contains("hyper-v virtual ethernet");
    }

    private static bool IsNatName(AdapterInfo a, IReadOnlyList<CimNic> nics)
    {
        var name = a.Name;
        if (string.IsNullOrWhiteSpace(name))
            name = nics.FirstOrDefault(n => n.Id == a.Id)?.Name;
        var s = (name ?? "").ToLowerInvariant();
        return s.Contains("default switch") || s.Contains("wsl") || s.Contains("(internal");
    }

    private static string SwitchKey(AdapterInfo a, IReadOnlyList<CimNic> nics)
    {
        var name = a.Name ?? nics.FirstOrDefault(n => n.Id == a.Id)?.Name ?? "";
        var open = name.IndexOf('(');
        var close = name.LastIndexOf(')');
        if (open >= 0 && close > open) return name[(open + 1)..close];
        return name;
    }

    private static string? ResolvePort(string port, Dictionary<string, CimNic> byGuid, Dictionary<string, string> idByNic, IReadOnlyList<AdapterInfo> all)
    {
        var g = NormGuid(port);
        if (byGuid.TryGetValue(g, out var nic) && idByNic.TryGetValue(nic.Id, out var id)) return id;
        if (all.Any(a => a.Id == port)) return port;
        return all.FirstOrDefault(a => string.Equals(NormGuid(a.Name ?? ""), g, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private static string NormGuid(string s) => s.Trim().Trim('{', '}').ToLowerInvariant();

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<CimNic> ReadNics()
    {
        var list = new List<CimNic>();
        foreach (var o in Query(@"root\StandardCimv2", "SELECT Name, InterfaceIndex, InterfaceGuid, InterfaceDescription FROM MSFT_NetAdapter"))
        {
            var idx = Str(o, "InterfaceIndex");
            if (idx.Length == 0) continue;
            list.Add(new CimNic(idx, Str(o, "Name"), Str(o, "InterfaceDescription"), Str(o, "InterfaceGuid")));
        }
        return list;
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<CimBind> ReadBindings()
    {
        var list = new List<CimBind>();
        foreach (var o in Query(@"root\StandardCimv2", "SELECT Name, ComponentID, Enabled FROM MSFT_NetAdapterBindingSettingData"))
            list.Add(new CimBind(Str(o, "Name"), Str(o, "ComponentID"), Bool(o, "Enabled")));
        return list;
    }

    /// <summary>Switch ElementName → physical NIC GUIDs. Empty when Hyper-V WMI is unavailable (needs extra rights on some PCs).</summary>
    [SupportedOSPlatform("windows")]
    private static IReadOnlyDictionary<string, IReadOnlyList<string>>? ReadSwitchPorts()
    {
        try
        {
            var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var sw in QueryObjects(@"root\virtualization\v2", "SELECT * FROM Msvm_VirtualEthernetSwitch"))
            {
                var element = Str(sw, "ElementName");
                if (element.Length == 0) continue;
                var ports = new List<string>();
                try
                {
                    foreach (ManagementObject port in sw.GetRelated("Msvm_EthernetSwitchPort"))
                    {
                        try
                        {
                            foreach (ManagementObject alloc in port.GetRelated("Msvm_EthernetPortAllocationSettingData"))
                            {
                                var host = alloc["HostResource"] as string[] ?? Array.Empty<string>();
                                foreach (var path in host)
                                {
                                    var guid = GuidFromPath(path);
                                    if (guid.Length > 0) ports.Add(guid);
                                }
                            }
                        }
                        catch (Exception) { }
                        try
                        {
                            foreach (ManagementObject lan in port.GetRelated("Msvm_LANEndpoint"))
                            {
                                foreach (ManagementObject ext in lan.GetRelated("Msvm_ExternalEthernetPort"))
                                {
                                    var guid = Str(ext, "DeviceID");
                                    if (guid.Length == 0) guid = Str(ext, "Name");
                                    if (guid.Length > 0) ports.Add(guid);
                                }
                            }
                        }
                        catch (Exception) { }
                    }
                }
                catch (Exception) { }
                if (ports.Count > 0) map[element] = ports;
            }
            return map.Count > 0 ? map.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase) : null;
        }
        catch (Exception) { return null; }
    }

    private static string GuidFromPath(string path)
    {
        var i = path.IndexOf("DeviceID=", StringComparison.OrdinalIgnoreCase);
        if (i < 0) i = path.IndexOf("Name=", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return "";
        var rest = path[(path.IndexOf('=', i) + 1)..].Trim().Trim('"');
        var end = rest.IndexOfAny(new[] { '"', ',' });
        return end >= 0 ? rest[..end] : rest;
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<ManagementBaseObject> Query(string ns, string wql)
    {
        foreach (var o in QueryObjects(ns, wql)) yield return o;
    }

    [SupportedOSPlatform("windows")]
    private static List<ManagementObject> QueryObjects(string ns, string wql)
    {
        var list = new List<ManagementObject>();
        if (!OperatingSystem.IsWindows()) return list;
        try
        {
            var scope = new ManagementScope(@"\\.\" + ns);
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(wql));
            foreach (ManagementObject o in searcher.Get()) list.Add(o);
        }
        catch (Exception) { }
        return list;
    }

    [SupportedOSPlatform("windows")]
    private static string Str(ManagementBaseObject o, string name)
    {
        try { return o[name]?.ToString()?.Trim() ?? ""; } catch (Exception) { return ""; }
    }

    [SupportedOSPlatform("windows")]
    private static bool Bool(ManagementBaseObject o, string name)
    {
        try { return o[name] is bool b ? b : string.Equals(o[name]?.ToString(), "True", StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return false; }
    }
}
