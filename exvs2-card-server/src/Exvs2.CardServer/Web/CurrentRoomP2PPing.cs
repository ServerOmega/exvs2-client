using System.Collections.Concurrent;
using System.Globalization;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

public sealed partial class CurrentRoomWatch
{
    internal sealed record MeasuredRtt(string Sk, int P50Ms, int Samples, DateTimeOffset ObservedAt);
    private sealed record PendingRtt(long Card, uint Room, string Pk, string Folder, string Url, string Secret,
        int Pid, int Battle, DateTimeOffset At, IReadOnlyList<MeasuredRtt> Peers);
    private readonly Dictionary<(long Card, uint Room), PendingRtt> _pendingPeerRtts = new();
    private readonly Dictionary<(long Card, uint Room), DateTimeOffset> _sentPeerRtts = new();
    private readonly ConcurrentDictionary<(long Card, uint Room), DateTimeOffset> _endedPeerRttRooms = new();
    public Func<long, string, P2PPingCapability?>? PeerRttCapabilityOverride { get; set; }
    public Func<string, uint, string, IReadOnlyList<P2PPeerRtt>, CancellationToken, Task<bool>>? PeerRttReportOverride { get; set; }

    internal static IReadOnlyList<MeasuredRtt> MeasuredPeers(RoomSnap room, uint pilot, HookP2PRtt.Snapshot snapshot,
        DateTimeOffset since, P2PPingCapability capability, RelayGrantInfo? grant)
    {
        if (!capability.PeerRtt || !capability.Enabled && capability.AvoidLag is not { Enabled: true }
            || snapshot.BattleStarted < since) return Array.Empty<MeasuredRtt>();
        var ownSk = SeatKeys.Serial(room.RoomId, snapshot.Serial);
        var ownPk = SeatKeys.Pilot(room.RoomId, pilot);
        var self = room.Seats.Where(s => !s.Cpu && s.Sk == ownSk && s.Pk == ownPk).ToArray();
        if (self.Length != 1) return Array.Empty<MeasuredRtt>();
        if (snapshot.Session is not null)
        {
            if (grant is null || grant.RoomId != room.RoomId || grant.Sk != ownSk) return Array.Empty<MeasuredRtt>();
            var session = grant.Grant.Split('\n').Where(l => l.StartsWith("session=", StringComparison.Ordinal)).ToArray();
            if (session.Length != 1 || !ulong.TryParse(session[0].AsSpan(8).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var token)
                || token.ToString("x16", CultureInfo.InvariantCulture) != snapshot.Session) return Array.Empty<MeasuredRtt>();
        }
        var peers = new List<MeasuredRtt>();
        foreach (var group in snapshot.Peers.GroupBy(p => p.Serial, StringComparer.Ordinal))
        {
            if (group.Count() != 1) continue;
            var peer = group.Single();
            var sk = SeatKeys.Serial(room.RoomId, peer.Serial);
            if (sk == ownSk || peer.Samples < capability.MinSamples) continue;
            var seats = room.Seats.Where(s => !s.Cpu && s.Sk == sk && s.Pk is not null).ToArray();
            if (seats.Length == 1) peers.Add(new(sk, peer.P50Ms, peer.Samples, snapshot.At));
        }
        return peers;
    }

    internal static IReadOnlyList<P2PPeerRtt> PeerRttWire(IEnumerable<MeasuredRtt> peers, P2PPingCapability capability, DateTimeOffset now) =>
        peers.Where(p => p.Samples >= capability.MinSamples && now >= p.ObservedAt
                && (now - p.ObservedAt).TotalSeconds + 3 <= capability.MaxAgeSeconds)
            .Take(8).Select(p => new P2PPeerRtt(p.Sk, p.P50Ms, p.Samples,
                Math.Ceiling(((now - p.ObservedAt).TotalSeconds + 3) * 10) / 10)).ToArray();

    internal async Task PollPeerRttsAsync(CancellationToken ct)
    {
        var now = Now();
        var ctx = _rt.Server?.Context;
        if (ctx is null) return;
        foreach (var (cardId, state) in Cards())
        {
            if (!state.Live || state.Room is not { } room || _p.PresenceTarget(cardId) is not { } source
                || state.SourceUrl != source.Url || ctx.Cards.FindById(cardId) is not { PilotId: > 0 } card) continue;
            var key = (cardId, room.RoomId);
            if (_sentPeerRtts.ContainsKey(key)) continue;
            var cap = PeerRttCapabilityOverride?.Invoke(cardId, source.Url) ?? _p.P2PCapabilityFor(cardId, source.Url);
            if (cap is null || !cap.PeerRtt || !cap.Enabled && cap.AvoidLag is not { Enabled: true }) { _pendingPeerRtts.Remove(key); continue; }
            foreach (var folder in _rt.Games.List())
            {
                var snapshot = HookP2PRtt.Read(folder.Path, now);
                if (snapshot is null) continue;
                RelayGrantInfo? grant;
                lock (_relayGate) _relay.TryGetValue(cardId, out grant);
                var measured = MeasuredPeers(room, card.PilotId, snapshot, state.FirstSeen, cap, grant);
                if (measured.Count == 0) continue;
                if (_pendingPeerRtts.TryGetValue(key, out var old) && old.Pid == snapshot.Pid && old.Battle == snapshot.Battle
                    && old.Url == source.Url && old.Secret == source.Secret)
                    measured = old.Peers.Concat(measured).GroupBy(p => p.Sk)
                        .Select(g => g.OrderByDescending(p => p.ObservedAt).First()).ToArray();
                _pendingPeerRtts[key] = new(cardId, room.RoomId, SeatKeys.Pilot(room.RoomId, card.PilotId), folder.Path,
                    source.Url, source.Secret, snapshot.Pid, snapshot.Battle, now, measured);
            }
        }
        foreach (var (key, pending) in _pendingPeerRtts.ToList())
        {
            if (now - pending.At > KeepFinished || _p.PresenceTarget(pending.Card) is not { } target
                || target.Url != pending.Url || target.Secret != pending.Secret)
            { _pendingPeerRtts.Remove(key); continue; }
            var capability = PeerRttCapabilityOverride?.Invoke(pending.Card, pending.Url) ?? _p.P2PCapabilityFor(pending.Card, pending.Url);
            if (capability is null || !capability.PeerRtt || !capability.Enabled && capability.AvoidLag is not { Enabled: true }) { _pendingPeerRtts.Remove(key); continue; }
            var state = _cards.GetValueOrDefault(pending.Card);
            var ended = _endedPeerRttRooms.ContainsKey(key);
            if (state is not null) lock (state) ended |= !state.Live || state.Room?.RoomId != pending.Room;
            var live = HookLiveStats.Read(pending.Folder, now);
            ended |= live is not null && live.At >= pending.At && (live.Phase == 0 || live.Phase is >= 5 and <= 7);
            if (!ended) continue;
            var report = PeerRttWire(pending.Peers, capability, now);
            _pendingPeerRtts.Remove(key);
            _sentPeerRtts[key] = now;
            if (report.Count == 0) continue;
            try
            {
                var ok = PeerRttReportOverride is { } send
                    ? await send(pending.Url, pending.Room, pending.Pk, report, ct)
                    : await Client.ReportPeerRttAsync(pending.Url, pending.Secret, pending.Room, pending.Pk, report, ct);
                if (!ok) RelayLog("P2P ping measurements were not accepted; no retry or alternate server was used", warn: true);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            { RelayLog("P2P ping measurement upload failed (" + ex.GetType().Name + "); no retry or alternate server was used", warn: true); }
        }
        foreach (var key in _pendingPeerRtts.OrderByDescending(p => p.Value.At).Skip(32).Select(p => p.Key).ToList()) _pendingPeerRtts.Remove(key);
        foreach (var key in _sentPeerRtts.Where(p => now - p.Value > KeepFinished).Select(p => p.Key).ToList()) _sentPeerRtts.Remove(key);
        foreach (var key in _sentPeerRtts.OrderByDescending(p => p.Value).Skip(256).Select(p => p.Key).ToList()) _sentPeerRtts.Remove(key);
        foreach (var key in _endedPeerRttRooms.Where(p => now - p.Value > KeepFinished).Select(p => p.Key).ToList()) _endedPeerRttRooms.TryRemove(key, out _);
        foreach (var key in _endedPeerRttRooms.OrderByDescending(p => p.Value).Skip(256).Select(p => p.Key).ToList()) _endedPeerRttRooms.TryRemove(key, out _);
    }
}
