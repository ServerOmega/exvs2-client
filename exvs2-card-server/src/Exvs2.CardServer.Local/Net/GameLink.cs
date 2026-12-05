using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Exvs2.CardServer.Local.Net;

/// <summary>
/// What we know about one adapter, for <see cref="GameLink.Classify"/>. Never leaves this process: only the
/// resulting kind ("wired" / "wifi" / "unknown") is reported, never names, descriptions, SSIDs, MACs or IPs.
/// [2026-11-22] <paramref name="IfType"/> is the IANA ifType (6 = Ethernet, 71 = 802.11, 0 = not known),
/// <paramref name="Medium"/> the NDIS physical medium (14 = 802.3, 9 = native 802.11, -1 = not known) and
/// <paramref name="Hardware"/> the OS's "this is a real NIC" flag (null = not known).
/// </summary>
public sealed record NicFacts(NetworkInterfaceType Type, string Description, bool IsWlan = false, bool IsVirtual = false, bool IsTether = false,
    int IfType = 0, int Medium = -1, bool? Hardware = null);

/// <summary>
/// [2026-11-22] One adapter on this PC, so a virtual adapter (Hyper-V switch, bridge, VPN / N2N / TAP tunnel) can be
/// followed to the real NIC under it. <paramref name="Id"/> is a local key (the interface index); nothing here leaves
/// the process. <paramref name="Members"/> are the ids of a bridge's / bond's ports when the OS says so (Linux).
/// </summary>
public sealed record AdapterInfo(string Id, NicFacts Facts, bool Up = true, bool HasIp = true, bool HasGateway = false, IReadOnlyList<string>? Members = null);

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
            if (_cache is { } c && c.Key == key && now - c.At < CacheFor) { routes = c.Routes; return c.Kind; }
        IReadOnlyList<AdapterInfo>? all = null;
        if (_nics is not null) try { all = _nics(); } catch (Exception) { all = null; }
        var found = new List<GameRoute>();
        foreach (var (target, host) in list)
        {
            string kind;
            try
            {
                var ip = IPAddress.TryParse(host.Trim('[', ']'), out var a) ? a : _resolve(host);
                kind = ip is null ? "unresolved" : (KindFor(ip, all) ?? "no route");
            }
            catch (Exception) { kind = "no route"; }
            found.Add(new GameRoute(target, kind));
        }
        // a route the OS couldn't answer for right now (DNS, adapter coming up) is skipped, not counted as unknown
        var known = found.Where(r => r.Kind is not ("unresolved" or "no route")).Select(r => r.Kind).ToList();
        string worst;
        lock (_gate)
        {
            if (known.Count > 0)
            {
                worst = Worst(known);
                _lastGood = (worst, now);
            }
            else worst = _lastGood is { } g && now - g.At < KeepLastGoodFor ? g.Kind : "unknown";
            routes = found.Select(r => r.Kind == "no route" ? r with { Kind = "unknown" } : r).ToList();
            _cache = (key, worst, routes, now);
        }
        return worst;
    }

    /// <summary>The kind for one remote, or null when the OS lookup itself failed (no adapter found for the route).</summary>
    private string? KindFor(IPAddress remote, IReadOnlyList<AdapterInfo>? all)
    {
        if (_routeFor is not null && all is not null)
        {
            var id = _routeFor(remote);
            if (id is null) return null;
            var nic = all.FirstOrDefault(n => n.Id == id);
            return nic is null ? null : Follow(nic, all);
        }
        var local = _localFor(remote);
        if (local is null) return null;
        var f = _factsFor(local);
        return f is null ? null : Classify(f);
    }

    public string KindForRemote(IPAddress remote)
    {
        IReadOnlyList<AdapterInfo>? all = null;
        if (_nics is not null) try { all = _nics(); } catch (Exception) { }
        return KindFor(remote, all) ?? "unknown";
    }

    /// <summary>wifi &lt; unknown &lt; wired.</summary>
    public static string Worst(IEnumerable<string> kinds)
    {
        var best = 2;
        foreach (var k in kinds) best = Math.Min(best, k switch { "wired" => 2, "wifi" => 0, _ => 1 });
        return best switch { 2 => "wired", 0 => "wifi", _ => "unknown" };
    }

    private static readonly string[] WifiWords = { "wi-fi", "wifi", "wireless", "wlan", "802.11", "airport" };
    private static readonly string[] VirtualWords =
    {
        "virtual", "vpn", "tap-", "tap ", "tap0", "wintun", "wireguard", "tailscale", "zerotier", "hamachi", "openvpn", "hyper-v",
        "vmware", "virtualbox", "vethernet", "npcap", "loopback", "teredo", "isatap", "6to4", "anyconnect", "fortinet", "globalprotect",
        "nordlynx", "radmin", "softether", "parsec", "pangp", "cloudflare warp", "proton", "mullvad", "expressvpn", "n2n", "network bridge",
        "mac bridge", "multiplexor", "kernel debug",
    };
    private static readonly string[] BridgeWords = { "hyper-v virtual ethernet", "vethernet", "network bridge", "mac bridge", "virtual switch", "multiplexor" };
    private static readonly string[] TetherWords = { "remote ndis", "rndis", "apple mobile device ethernet", "iphone", "android", "mobile broadband", "wwan" };
    private static readonly string[] PowerlineWords = { "powerline", "homeplug" };

    // IANA ifType values that are never a wired / Wi-Fi last hop
    private static readonly int[] NonLinkIfTypes = { 1 /*other*/, 23 /*ppp*/, 24 /*loopback*/, 28 /*slip*/, 37 /*atm*/, 63 /*isdn*/, 131 /*tunnel*/, 243, 244 /*wwan*/ };
    private const int IfEthernet = 6, IfGigabit = 117, IfWifi = 71, IfPropVirtual = 53;
    // NDIS_PHYSICAL_MEDIUM
    private const int MedUnspecified = 0, MedWirelessLan = 1, MedPowerLine = 4, MedWirelessWan = 8, MedNative80211 = 9, MedBluetooth = 10, MedWiMax = 12, Med8023 = 14;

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
        if (f.IsWlan || f.Type == NetworkInterfaceType.Wireless80211 || f.IfType == IfWifi || f.Medium is MedWirelessLan or MedNative80211) return "wifi";
        if (f.Medium is MedWirelessWan or MedBluetooth or MedWiMax or MedPowerLine) return "unknown";
        if (f.IsTether || f.IsVirtual) return "unknown";
        if (WifiWords.Any(d.Contains)) return "wifi";
        if (VirtualWords.Any(d.Contains) || TetherWords.Any(d.Contains) || PowerlineWords.Any(d.Contains)) return "unknown";
        if (f.Hardware == false || f.IfType == IfPropVirtual) return "unknown";
        // Ethernet by ifType or medium; 2.5 / 5 / 10 GbE and USB NICs often leave the medium Unspecified
        if ((f.IfType is IfEthernet or IfGigabit) && (f.Medium is Med8023 or MedUnspecified or < 0)) return "wired";
        if (f.Medium == Med8023 && f.IfType == 0) return "wired";
        if (f.IfType == 0 && f.Type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.Ethernet3Megabit)
            return "wired";
        return "unknown";
    }

    /// <summary>A virtual adapter worth looking under: a switch / bridge / VPN / TAP / tunnel, but not tethering, mobile
    /// broadband, loopback or Wi-Fi (those are answers, not layers).</summary>
    public static bool IsLayer(NicFacts f)
    {
        var d = (f.Description ?? "").ToLowerInvariant();
        if (f.IsTether || TetherWords.Any(d.Contains) || PowerlineWords.Any(d.Contains)) return false;
        if (f.Type == NetworkInterfaceType.Loopback || f.IfType == 24 || d.Contains("loopback")) return false;
        if (f.Type is NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 || f.IfType is 243 or 244 || f.Medium is MedWirelessWan or MedBluetooth or MedWiMax) return false;
        if (Classify(f) == "wifi") return false;
        return f.IsVirtual || f.Hardware == false || f.IfType is IfPropVirtual or 131 or 23 || f.Type is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp
            || VirtualWords.Any(d.Contains);
    }

    /// <summary>A switch / bridge (its real NIC is bound under it and has no address of its own).</summary>
    public static bool IsBridge(AdapterInfo n) =>
        n.Members is { Count: > 0 } || BridgeWords.Any((n.Facts.Description ?? "").ToLowerInvariant().Contains);

    /// <summary>
    /// [2026-11-22] The kind for the adapter a route goes out of. A real NIC is classified as is. A switch / bridge is
    /// followed to its ports (Linux members) or to the real NICs that are up with no address of their own (bound to the
    /// switch, Windows). A VPN / N2N / TAP / tunnel is followed to the real NIC(s) with a default gateway, which carry its
    /// packets. Several candidates: the worst. Nothing under it: unknown.
    /// </summary>
    public static string Follow(AdapterInfo route, IReadOnlyList<AdapterInfo> all)
    {
        if (!IsLayer(route.Facts)) return Classify(route.Facts);
        bool Real(AdapterInfo n) => n.Id != route.Id && n.Up && !IsLayer(n.Facts) && Classify(n.Facts) is "wired" or "wifi";
        List<AdapterInfo> under;
        if (IsBridge(route))
        {
            under = route.Members is { Count: > 0 } m
                ? all.Where(n => m.Contains(n.Id)).Where(Real).ToList()
                : all.Where(n => Real(n) && !n.HasIp).ToList();
        }
        else
        {
            under = all.Where(n => Real(n) && n.HasGateway).ToList();
            // a VPN that is itself bridged / switched: look for the switch with the gateway, then under it
            if (under.Count == 0)
                foreach (var sw in all.Where(n => n.Id != route.Id && n.Up && n.HasGateway && IsBridge(n)))
                    under.AddRange(all.Where(n => Real(n) && (sw.Members is { Count: > 0 } mm ? mm.Contains(n.Id) : !n.HasIp)));
        }
        return under.Count == 0 ? "unknown" : Worst(under.Select(n => Classify(n.Facts)).Distinct());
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
        if (OperatingSystem.IsWindows())
        {
            var row = WindowsIfTable.ForGuid(nic.Id);
            return new NicFacts(nic.NetworkInterfaceType, nic.Description ?? "", IsWlan: WindowsWlan.Has(nic.Id),
                IfType: row?.IfType ?? 0, Medium: row?.Medium ?? -1, Hardware: row?.Hardware);
        }
        if (OperatingSystem.IsLinux())
        {
            var l = LinuxSysfs.Read(nic.Name);
            return new NicFacts(nic.NetworkInterfaceType, "", l.IsWlan, l.IsVirtual, l.IsTether);
        }
        return new NicFacts(nic.NetworkInterfaceType, nic.Description ?? "");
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

    private static bool Routable(IPAddress a) =>
        !IPAddress.IsLoopback(a) && !a.IsIPv6LinkLocal && !(a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is [169, 254, ..]);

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
            var byGuid = nics.Where(n => Guid.TryParse(n.Id.Trim('{', '}'), out _)).GroupBy(n => Guid.Parse(n.Id.Trim('{', '}'))).ToDictionary(g => g.Key, g => g.First());
            foreach (var r in WindowsIfTable.Rows())
            {
                if (r.Filter) continue;
                byGuid.TryGetValue(r.Guid, out var nic);
                var facts = new NicFacts(nic?.NetworkInterfaceType ?? NetworkInterfaceType.Unknown, r.Description, IsWlan: WindowsWlan.Has(r.Guid.ToString("D")),
                    IfType: r.IfType, Medium: r.Medium, Hardware: r.Hardware);
                bool hasIp = false;
                try { hasIp = nic is not null && nic.GetIPProperties().UnicastAddresses.Any(u => Routable(u.Address)); } catch (Exception) { }
                list.Add(new AdapterInfo(r.Index.ToString(System.Globalization.CultureInfo.InvariantCulture), facts, r.Up && r.Connected, hasIp, nic is not null && Gateway(nic)));
            }
            return list;
        }
        foreach (var nic in nics)
        {
            bool hasIp = false;
            try { hasIp = nic.GetIPProperties().UnicastAddresses.Any(u => Routable(u.Address)); } catch (Exception) { }
            var members = OperatingSystem.IsLinux() ? LinuxSysfs.Members(nic.Name) : Array.Empty<string>();
            list.Add(new AdapterInfo(nic.Name, GameLink.FactsOf(nic), nic.OperationalStatus == OperationalStatus.Up, hasIp, Gateway(nic), members));
        }
        return list;
    }
}

/// <summary>
/// [2026-11-22] Windows IP Helper: GetBestInterfaceEx (which adapter the OS routes a remote out of) and GetIfTable2
/// (ifType, NDIS physical medium, hardware / filter flags). MIB_IF_ROW2 offsets are for x64 and x86 alike (no pointers).
/// </summary>
public static class WindowsIfTable
{
    public sealed record Row(int Index, Guid Guid, string Description, int IfType, int Medium, bool Hardware, bool Filter, bool Up, bool Connected);

    private const int RowSize = 1352;
    private const int OffIndex = 8, OffGuid = 12, OffDescription = 542, OffType = 1128, OffMedium = 1140, OffFlags = 1152, OffOper = 1156, OffMedia = 1164;

    /// <summary>Parse one MIB_IF_ROW2 (pure; tests feed it bytes).</summary>
    public static Row Parse(ReadOnlySpan<byte> r)
    {
        var desc = System.Text.Encoding.Unicode.GetString(r.Slice(OffDescription, 514));
        var z = desc.IndexOf('\0');
        if (z >= 0) desc = desc[..z];
        var flags = r[OffFlags];
        return new Row(I(r, OffIndex), new Guid(r.Slice(OffGuid, 16)), desc, I(r, OffType), I(r, OffMedium),
            Hardware: (flags & 0x01) != 0, Filter: (flags & 0x02) != 0, Up: I(r, OffOper) == 1, Connected: I(r, OffMedia) != 2);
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
        catch (Exception) { return new(false, true, false); }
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
            if (_cache is not { } c || DateTimeOffset.UtcNow - c.At > TimeSpan.FromSeconds(30)) _cache = (Enumerate(), DateTimeOffset.UtcNow);
            ids = _cache.Value.Ids;
        }
        return Guid.TryParse(nicId.Trim('{', '}'), out var g) && ids.Contains(g.ToString("D"));
    }

    private static HashSet<string> Enumerate()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IntPtr h = IntPtr.Zero, list = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out h) != 0) return set;
            if (WlanEnumInterfaces(h, IntPtr.Zero, out list) != 0) return set;
            var n = Marshal.ReadInt32(list);
            const int itemSize = 16 + 512 + 4;   // GUID + WCHAR[256] + WLAN_INTERFACE_STATE
            for (var i = 0; i < n && i < 64; i++)
            {
                var bytes = new byte[16];
                Marshal.Copy(list + 8 + i * itemSize, bytes, 0, 16);
                set.Add(new Guid(bytes).ToString("D"));
            }
        }
        catch (Exception) { }   // no wlanapi.dll (Server Core) or WLAN service stopped: description rules still apply
        finally
        {
            try { if (list != IntPtr.Zero) WlanFreeMemory(list); } catch { }
            try { if (h != IntPtr.Zero) WlanCloseHandle(h, IntPtr.Zero); } catch { }
        }
        return set;
    }

    [DllImport("wlanapi.dll")] private static extern int WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);
    [DllImport("wlanapi.dll")] private static extern int WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr pMemory);
    [DllImport("wlanapi.dll")] private static extern int WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);
}
