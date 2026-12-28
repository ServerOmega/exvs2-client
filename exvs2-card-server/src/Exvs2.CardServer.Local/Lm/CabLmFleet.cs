using System.Net;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;

namespace Exvs2.CardServer.Local.Lm;

/// <summary>[2026-11-25] One built-in LM for one game folder (one cab). Kept in client.json only: game files are not
/// edited, because cabs find their LM by broadcast discovery, not from lmnfig.ini. <see cref="HubLm"/> is used in
/// Relay mode only and must name a different hub LM for each cab (one shared hub LM would put the cabs back together).</summary>
public sealed record CabLmBinding
{
    public string Folder { get; init; } = "";
    public string LmIp { get; init; } = "";
    public string HubLm { get; init; } = "";
}

/// <summary>One per-cab LM on the Status / Cabs page. The IPs are for operator views only.</summary>
public sealed record CabLmStatus(string Folder, string? CabIp, string LmIp, LmState State, string Message, int Cabs, bool HubConnected, string? HubLm);

public static class CabLmFleet
{
    public const int MaxCabs = 16;

    /// <summary>First problem with the bindings, or null. Folder names and LM addresses must be unique.</summary>
    public static string? Validate(IReadOnlyList<CabLmBinding>? list, bool relay)
    {
        list ??= Array.Empty<CabLmBinding>();
        if (list.Count == 0) return "One LM per cab needs at least one game folder with its own LM IP.";
        if (list.Count > MaxCabs) return $"One LM per cab supports at most {MaxCabs} game folders.";
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ips = new HashSet<string>(StringComparer.Ordinal);
        var hubLms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in list)
        {
            var f = (b.Folder ?? "").Trim();
            if (f.Length is 0 or > 128 || f.Any(char.IsControl)) return "Each per-cab LM needs a game folder name (one line, at most 128 characters).";
            if (!folders.Add(f)) return $"Game folder '{f}' has more than one per-cab LM.";
            var ip = LmLanPick.ParseV4(b.LmIp);
            if (ip is null || !GameOptions.IsIPv4(b.LmIp.Trim())) return $"'{f}' needs an IPv4 LM address.";
            if (!ips.Add(ip.ToString())) return $"Two per-cab LMs use {ip}. Each cab's LM needs its own address.";
            var hub = (b.HubLm ?? "").Trim();
            if (hub.Length > 64 || hub.Any(char.IsControl)) return $"'{f}' hub LM name must be one line of at most 64 characters.";
            if (relay && hub.Length == 0) return $"Relay mode with one LM per cab: give '{f}' its own hub LM name.";
            if (relay && !hubLms.Add(hub)) return $"Relay mode with one LM per cab: hub LM '{hub}' is used by more than one cab.";
        }
        return null;
    }

    /// <summary>Hub relay id for one per-cab LM: the PC's relay id plus the folder, ASCII only, at most 64 characters.</summary>
    public static string RelayIdFor(string baseId, string folder)
    {
        var slug = new string((folder ?? "").Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        if (slug.Length == 0) slug = "cab";
        var id = (string.IsNullOrWhiteSpace(baseId) ? "client" : baseId.Trim()) + "-" + slug;
        return id.Length <= 64 ? id : id[..64];
    }
}

public sealed partial class LmModule
{
    private sealed record FleetMember(string Folder, string? CabIp, string LmIp, LmModule Lm);
    private List<FleetMember> _fleet = new();

    /// <summary>Per-cab LMs (tests and the Status page).</summary>
    public IReadOnlyList<CabLmStatus> CabLmStatuses() => _fleet.Select(m =>
    {
        var st = m.Lm.Status();
        return new CabLmStatus(m.Folder, m.CabIp, m.LmIp, st.State, st.Message, st.Cabs, st.HubConnected, st.HubLm);
    }).ToList();

    /// <summary>Tests: what each per-cab LM was started with (null for one that couldn't start).</summary>
    internal IReadOnlyList<Exvs2LmStandin.Relay.RelayOptions?> CabLmRelayOptions() => _fleet.Select(m => m.Lm.LastRelayOptions).ToList();

    private LmStatus FleetStatus()
    {
        var parts = CabLmStatuses();
        var seats = _fleet.SelectMany(m => m.Lm.Status().Seats).ToList();
        return new LmStatus(_settings.Mode, _state, _message, _lan?.ToString(), parts.Sum(p => p.Cabs), seats,
            parts.Count > 0 && parts.All(p => p.HubConnected), null, null, null, parts);
    }

    private async Task<LmSeatMap> FleetSeatMapAsync(CancellationToken ct)
    {
        var st = Status();
        var local = _fleet.SelectMany(m => m.Lm.Node?.TakenSeats.Select(x => (x.Seat, x.Cab.Address.ToString(), x.SinceUtc)) ?? Array.Empty<(int, string, DateTime)>()).ToList();
        await Task.CompletedTask;
        return new LmSeatMap(st.Mode, st.State, "per-cab", "One LM per cab", false, null, null, LmSeatMapBuilder.Build(local, null, OwnHubName()), LmSeatMap.SeatCount);
    }

    /// <summary>Starts one child LM per binding: its own address and lock, answering only that folder's cab and
    /// announcing only to it. A binding that can't start is shown with its reason; the others still run.</summary>
    private async Task StartFleetAsync(LmSettings s, IReadOnlyList<LmLanCandidate> adapters, IReadOnlyList<LmFolderLan> folders, CancellationToken ct)
    {
        var byName = folders.Where(f => !string.IsNullOrWhiteSpace(f.Name)).GroupBy(f => f.Name!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var cabIps = folders.Select(f => LmLanPick.ParseV4(f.PcbIp)?.ToString()).OfType<string>().ToHashSet();
        var local = adapters.Select(a => a.Address.ToString()).ToHashSet();
        var bindings = s.CabLms ?? new();
        if (CabLmFleet.Validate(bindings, s.Mode == LmMode.Relay) is { } bad) { Set(LmState.Error, bad, "warn"); return; }

        if (s.IgnoreOtherLms)
            _log.Info("lm", "Other LMs on this network are ignored. The per-cab LMs will start even if another LM is announcing.");
        else if (s.DetectMs > 0 && Discovery)
        {
            var probe = bindings.Select(b => LmLanPick.ParseV4(b.LmIp)).FirstOrDefault(ip => ip is not null && local.Contains(ip.ToString()));
            if (probe is not null)
            {
                Set(LmState.Checking, "Checking for another LM on this network…");
                var discPort = DiscoveryPort != 49000 ? DiscoveryPort : (ushort)(s.DiscoveryPort is > 0 and <= 65535 ? s.DiscoveryPort : DiscoveryPort);
                var detectAt = System.Diagnostics.Stopwatch.StartNew();
                var other = await OtherLmAsync(probe, discPort, s.DetectMs, ct);
                if (other is not null)
                {
                    Set(LmState.Blocked, $"Another LM answered after {detectAt.ElapsedMilliseconds} ms, so the per-cab LMs stay off (two LMs make cabs show 21-11). Close the other one and press Start LM.", "warn");
                    return;
                }
                _log.Info("lm", $"No other LM on this network after {detectAt.ElapsedMilliseconds} ms.");
            }
        }

        var fleet = new List<FleetMember>();
        foreach (var b in bindings)
        {
            var name = b.Folder.Trim();
            var lmIp = LmLanPick.ParseV4(b.LmIp)!.ToString();
            var cabIp = byName.TryGetValue(name, out var f) ? LmLanPick.ParseV4(f.PcbIp)?.ToString() : null;
            var child = new LmModule(_dataDir, _log)
            {
                DiscoveryPort = DiscoveryPort, SessionPort = SessionPort, Discovery = Discovery, Adapters = Adapters, LockDir = LockDir,
                RelayId = RelayId, ExeHost = ExeHost, HubLister = HubLister, HubCacheFor = HubCacheFor,
                WatchReplayBody = WatchReplayBody,   // [EXV-51]
                Folders = () => new[] { new LmFolderLan(cabIp, lmIp, name, KeepsPlaying: f?.KeepsPlaying ?? false) },
                OfficialFolders = OfficialFolders, CardKeyFor = CardKeyFor, PassHttp = PassHttp,
            };
            child.Changed += () =>
            {
                if (child.LastReplay is { } r) LastReplay = r;
                try { Changed?.Invoke(); } catch { }
            };
            fleet.Add(new FleetMember(name, cabIp, lmIp, child));
            string? why = cabIp is null ? $"No game folder named '{name}' with a cab IP in config.ini."
                : cabIps.Contains(lmIp) ? $"{lmIp} is a cab's own address. Give this cab's LM a separate address."
                : adapters.Count > 0 && !local.Contains(lmIp) ? $"{lmIp} isn't an address on this PC yet. Add it (Network IPs on the Cabs page) and press Start LM."
                : null;
            if (why is not null) { child.SetChildProblem(why); _log.Warn("lm", NoAddresses($"{name}: {why}")); continue; }
            var cs = s.Clone();
            cs.OneLmPerCab = false;
            cs.CabLms = new();
            cs.IsPerCabMember = true;
            cs.LanIp = lmIp;
            cs.AllowCabs = new List<string> { cabIp! };
            cs.DetectMs = 0;
            cs.RelayId = CabLmFleet.RelayIdFor(EffectiveRelayId(s), name);
            if (s.Mode == LmMode.Relay) cs.Lm = b.HubLm.Trim();
            await child.ApplyAsync(cs, ct);
        }
        _fleet = fleet;
        var states = CabLmStatuses();
        var up = states.Count(x => x.State == LmState.Running);
        _lan = LmLanPick.ParseV4(states.FirstOrDefault(x => x.State == LmState.Running)?.LmIp);
        var unmapped = folders.Where(x => !string.IsNullOrWhiteSpace(x.Name) && !bindings.Any(b => string.Equals(b.Folder.Trim(), x.Name!.Trim(), StringComparison.OrdinalIgnoreCase))).Select(x => x.Name!).ToList();
        var tail = unmapped.Count > 0 ? $" No LM for: {string.Join(", ", unmapped)}." : "";
        var ignore = s.IgnoreOtherLms ? " Other LMs on this network are ignored." : "";
        if (up == states.Count) Set(LmState.Running, $"One LM per cab: {up} LMs running, each serving only its own cab.{tail}{ignore}");
        else if (up > 0) Set(LmState.Running, $"One LM per cab: {up} of {states.Count} LMs running. See the per-cab list for the others.{tail}{ignore}", "warn");
        else Set(LmState.Error, $"One LM per cab: none of the {states.Count} LMs started. See the per-cab list.{tail}", "warn");
    }

    private void SetChildProblem(string why) { _state = LmState.Error; _message = why; }
}
