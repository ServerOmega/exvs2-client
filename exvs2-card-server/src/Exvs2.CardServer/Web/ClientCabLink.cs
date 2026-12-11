using System.Net;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Local.Net;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-09] After a cab boots, checks from the cab's own network address that it can reach the matchmaker's STUN server (the cab's first
/// step before it queues). A miss becomes one plain line on Home (the health list, id <c>cab_online</c>) and one line in the log; it clears by
/// itself the next time a cab boots and passes. Never blocks Play and never logs an address, a card or a player.
/// </summary>
public sealed class ClientCabLink
{
    readonly ClientRuntime _rt;
    int _busy;
    long _lastAt;
    string? _loggedLine;

    public ClientCabLink(ClientRuntime rt) { _rt = rt; }

    /// <summary>The plain line to show, or null when the last check passed (or none ran).</summary>
    public string? Line { get; private set; }

    /// <summary>Tests replace these: the matchmaking settings for a cab address and the network check itself.</summary>
    internal Func<IPAddress?, MatchmakingConfig?>? MmFor;
    internal Func<IPAddress, string, int, Task<CabStunResult>>? Probe;
    internal TimeSpan MinGap = TimeSpan.FromSeconds(15);

    MatchmakingConfig? Mm(IPAddress? ip)
    {
        if (MmFor is { } f) return f(ip);
        var routed = ip is null ? null : _rt.Parity.Match.ForIp(ip);
        return routed ?? (_rt.Server?.Context.Rooms as LiveMatchmaking)?.Settings ?? _rt.Config.Config.Matchmaking;
    }

    /// <summary>A cab just registered with the card server: check it in the background (at most once per <see cref="MinGap"/>).</summary>
    public void Kick(IPAddress? remote)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastAt) < (long)MinGap.TotalMilliseconds && Line is null) return;
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        Interlocked.Exchange(ref _lastAt, now);
        _ = Task.Run(async () =>
        {
            try { await CheckAsync(remote); }
            catch (Exception ex) { _rt.Log.Warn("network", "The cab's online check couldn't run: " + ex.Message); }
            finally { Interlocked.Exchange(ref _busy, 0); }
        });
    }

    /// <summary>The cab addresses to check: the address the cab registered from, else every ticked folder's config.ini address (never loopback).</summary>
    IReadOnlyList<IPAddress> CabAddresses(IPAddress? remote)
    {
        if (remote is not null && remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (remote is not null && remote.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(remote)) return new[] { remote };
        var list = new List<IPAddress>();
        foreach (var e in _rt.Games.List())
        {
            if (!e.LaunchWithPlay) continue;
            try
            {
                if (CabIpRepair.Valid(_rt.Games.State(e.Name).PcbIp) is { } a) list.Add(a);
            }
            catch (Exception) { }
        }
        return list.DistinctBy(a => a.ToString()).ToList();
    }

    public async Task CheckAsync(IPAddress? remote, CancellationToken ct = default)
    {
        string? line = null;
        foreach (var ip in CabAddresses(remote))
        {
            var mm = Mm(ip);
            if (mm is null || string.IsNullOrWhiteSpace(mm.MatchUrl)) continue;   // offline play: nothing to reach
            if (AdvertisedStun.CabStun(mm) is not { } stun) continue;
            var res = Probe is { } p ? await p(ip, stun.Host, stun.Port) : await CabStunCheck.CheckAsync(ip, stun.Host, stun.Port, TimeSpan.FromSeconds(2), ct);
            if (res == CabStunResult.NoAnswer) { line = CabStunCheck.LineFor(ip.ToString()); break; }
        }
        Line = line;
        if (!string.Equals(line, _loggedLine, StringComparison.Ordinal))
        {
            _loggedLine = line;
            if (line is not null) _rt.Log.Warn("network", line);
            else _rt.Log.Info("network", "The cab can reach the online matchmaker.");
            _rt.NotifyChanged();
        }
    }
}
