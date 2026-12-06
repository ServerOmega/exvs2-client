using System.Net;

namespace Exvs2.CardServer.Local.Net.PortMap;

/// <summary>[2026-12-05] One router mapping this PC wants: the cab's game UDP port (48000 + seat) on its LAN address.
/// <see cref="LanIp"/> null = the PC's main LAN address.</summary>
public sealed record PortWish(int Seat, int Port, IPAddress? LanIp)
{
    /// <summary>The cab's game UDP port: 48000 + its TERMINAL No. (seat 1-16 = UDP 48001-48016). Read from the game's own
    /// port rule (terminal kind 1, index 0-15 gives 48000 + index + 1), not guessed; see docs/ROUTER-PORTS.md.</summary>
    public const int BasePort = 48000;
    public const int FirstSeat = 1, LastSeat = 16;

    public static bool ValidSeat(int seat) => seat is >= FirstSeat and <= LastSeat;
    public static int PortOfSeat(int seat) => BasePort + seat;
    public static PortWish ForSeat(int seat, IPAddress? lanIp) => new(seat, PortOfSeat(seat), lanIp);
}

/// <summary>What one backend was asked to map.</summary>
public sealed record MapRequest(IPAddress LanIp, int InternalPort, int ExternalPort, int LeaseSeconds, string Description);

/// <summary>A backend's answer. <see cref="Why"/> is a short English reason for the log only (never shown to players).</summary>
public sealed record MapOutcome(bool Ok, int ExternalPort, int LeaseSeconds, string? Why = null, IPAddress? ExternalIp = null)
{
    public static MapOutcome Fail(string why) => new(false, 0, 0, why);
}

/// <summary>One way to ask a router for a port: UPnP IGD, PCP or NAT-PMP. All UDP only.</summary>
public interface IPortMapBackend
{
    /// <summary>"UPnP", "PCP" or "NAT-PMP".</summary>
    string Name { get; }
    /// <summary>Opens (or renews) the mapping. Never throws for a router that says no; returns <see cref="MapOutcome.Fail"/>.</summary>
    Task<MapOutcome> MapAsync(MapRequest req, CancellationToken ct);
    /// <summary>Removes a mapping this backend made. Best effort.</summary>
    Task UnmapAsync(IPAddress lanIp, int internalPort, int externalPort, CancellationToken ct);
    /// <summary>The router's public address when it says so, else null.</summary>
    Task<IPAddress?> ExternalAddressAsync(CancellationToken ct);
    /// <summary>Removes mappings from an earlier run that this PC made (description starts with <see cref="PortMapper.DescriptionPrefix"/>
    /// and the internal client is one of <paramref name="ownIps"/>) on <paramref name="ports"/>. Backends without a list return 0.</summary>
    Task<int> CleanStaleAsync(IReadOnlyCollection<int> ports, IReadOnlyCollection<IPAddress> ownIps, CancellationToken ct);
}

/// <summary>Finds the backends to try, best first (UPnP, then PCP, then NAT-PMP). Tests inject a fake.</summary>
public interface IPortMapDiscovery
{
    Task<IReadOnlyList<IPortMapBackend>> DiscoverAsync(IPAddress? lanIp, CancellationToken ct);
    /// <summary>This PC's main LAN address (the one that has the default route), or null.</summary>
    IPAddress? MainLanAddress();
    /// <summary>The addresses this PC owns (used to avoid touching another PC's mapping).</summary>
    IReadOnlyCollection<IPAddress> OwnAddresses();
    /// <summary>The cab's own address when this PC has it on its LAN adapter, else the main LAN address.</summary>
    IPAddress? LanAddressFor(IPAddress? wanted);
}

public enum PortMapState
{
    /// <summary>The setting is off.</summary>
    Off,
    /// <summary>On, but no cab is running, so there is nothing to open.</summary>
    NoCabs,
    /// <summary>A mapping is being set up.</summary>
    Working,
    /// <summary>Every running cab's port is open.</summary>
    Mapped,
    /// <summary>Some cabs' ports are open and some are not.</summary>
    Partial,
    /// <summary>The router did not open the port (no router help, or it refused).</summary>
    Failed,
    /// <summary>The router opened it, but its public address is shared (CGNAT or a second router), so it can't be reached.</summary>
    Shared,
}

/// <summary>One cab's port after the last attempt.</summary>
public sealed record MappedPort(int Seat, int InternalPort, int ExternalPort, bool Mapped, string? Via);

/// <summary>What the Client shows and reports. No addresses, only words and port numbers.</summary>
public sealed record PortMapStatus(PortMapState State, string Line, IReadOnlyList<MappedPort> Ports, string? Via)
{
    public static readonly PortMapStatus Off = new(PortMapState.Off, PortMapper.LineOff, Array.Empty<MappedPort>(), null);
}
