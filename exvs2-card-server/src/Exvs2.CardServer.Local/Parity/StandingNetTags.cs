namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-20 standing player list tags] What this PC knows about its own network, sent with every presence report so
/// the Players list can show "No IPv6", "Port not opened" or "Port changed" under a player's name at any time, not only after a
/// failed room. The values come from checks the Client already runs (the cached adapter scan and the router port mapper) and from
/// the last run of Settings › Network diagnostics, so a presence report never starts a probe. Null means not known (still checking,
/// automatic port opening off, or no cab has run yet): nothing is sent then, and the server shows no tag. Words only, never an
/// address or a port number.
///
/// Priority: diagnostics overrides the port mapper until the network changes. A positive global-IPv6 adapter observation
/// always wins over a remembered negative diagnostic, which may predate a newly configured tunnel.
/// </summary>
public static class StandingNetTags
{
    public const string Open = "open", Closed = "closed", Changed = "changed";

    private static readonly object Gate = new();
    private static string? _lastPort;
    private static bool? _diagIpv6;
    private static string? _diagPort;

    /// <summary>Only the three known words leave this PC.</summary>
    public static string? CleanPort(string? s) => s is Open or Closed or Changed ? s : null;

    /// <summary>
    /// The router port mapper's current result as one word:
    /// <list type="bullet">
    /// <item>"closed": the router didn't open the game port (failed), or opened some cabs' ports and not others (partial).</item>
    /// <item>"changed": the router opened the port, but on a different port number than the game uses.</item>
    /// <item>"open": every running cab's port is open on its own number. Also "shared" (the router's public address is behind
    /// another router): that is not a closed port, and the mapper already warns about it.</item>
    /// <item>null: not known yet (off, no cab running, or still being set up). The last known word is kept then, so a player who
    /// closed their cab keeps the result of its last run.</item>
    /// </list>
    /// </summary>
    public static string? PortStatusOf(PortMapReport? r)
    {
        if (r is null) return null;
        switch (r.State)
        {
            case "failed": return Closed;
            case "partial": return r.Ports.Any(p => !p.Mapped) ? Closed : ChangedOf(r) ? Changed : Open;
            case "mapped": return ChangedOf(r) ? Changed : Open;
            case "shared": return Open;
            default: return null;   // working
        }
    }

    private static bool ChangedOf(PortMapReport r) => r.Ports.Any(p => p.Mapped && p.ExternalPort > 0 && p.ExternalPort != p.Port);

    /// <summary>
    /// The Network diagnostics "Other players can reach you" result as one word. <paramref name="state"/> is the mapper state the
    /// diagnostics read (mapped, partial, failed, shared, off, nocabs, working). When that says the port isn't open automatically
    /// (failed, partial, off), a router mapping found on the game port for this PC (<paramref name="routerMappingFound"/>: true =
    /// found, on its own number; "changed" is passed as <paramref name="routerMappingChanged"/>) means a manual or earlier forward
    /// is in place, so the port counts as open. Null = diagnostics couldn't tell.
    /// </summary>
    public static string? PortStatusOfDiagnostics(string? state, PortMapReport? report, bool routerMappingFound, bool routerMappingChanged)
    {
        var mapped = PortStatusOf(report);
        switch (state)
        {
            case "mapped": return mapped ?? Open;
            case "shared": return Open;
            case "failed" or "partial" or "off":
                if (routerMappingFound) return routerMappingChanged ? Changed : Open;
                return state == "off" ? null : mapped ?? Closed;
            default: return null;   // nocabs, working, unknown
        }
    }

    /// <summary>Feed the mapper's latest report (called with each presence report); returns the standing word to send.</summary>
    public static string? NotePortMap(PortMapReport? r)
    {
        var now = PortStatusOf(r);
        lock (Gate)
        {
            if (now is not null) _lastPort = now;
            return _diagPort ?? _lastPort;
        }
    }

    private static bool? ResolveIpv6(bool? adapterScan) => adapterScan == true ? true : _diagIpv6 ?? adapterScan;

    /// <summary>A positive adapter observation, else the diagnostics result while it stands, else the adapter scan.</summary>
    public static bool? Ipv6(bool? adapterScan)
    {
        lock (Gate) return ResolveIpv6(adapterScan);
    }

    /// <summary>Settings › Network diagnostics finished: its IPv6 and port results become the standing ones (null = it couldn't tell,
    /// so that value keeps whatever was known).</summary>
    public static void NoteDiagnostics(bool? ipv6, string? portStatus)
    {
        lock (Gate)
        {
            if (ipv6 is not null) _diagIpv6 = ipv6;
            if (CleanPort(portStatus) is { } p) _diagPort = p;
        }
    }

    /// <summary>The PC's network changed: a diagnostics result from before may be stale, so drop it (the mapper result stays until the mapper reports again).</summary>
    public static void NoteNetworkChanged()
    {
        lock (Gate) { _diagIpv6 = null; _diagPort = null; }
    }

    /// <summary>What the standing tags say now, for the diagnostics page (port: the diagnostics result while it stands, else the kept mapper result).</summary>
    public static (bool? Ipv6, string? Port) Current(bool? adapterScan)
    {
        lock (Gate) return (ResolveIpv6(adapterScan), _diagPort ?? _lastPort);
    }

    /// <summary>Forget everything (tests).</summary>
    public static void Reset() { lock (Gate) { _lastPort = null; _diagIpv6 = null; _diagPort = null; } }
}
