using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using System.Globalization;

namespace Exvs2.CardServer.Web;

/// <summary>Directional measurements, never a global blame or another cab's total stall count.</summary>
internal static class LivePeerLinkHealth
{
    internal sealed record Link(string Observer, string Player, int? RttMs, double? JitterMs, double? LossPercent,
        long? WaitedFrames, long? Late1Frame, long? Late2Frames, long? Late3PlusFrames, string? Path,
        bool LateInputsAvailable, bool Lagging)
    {
        public long? RescuedFrames { get; init; }
        public long? UnrescuedFrames { get; init; }
        public long? RecentUnrescuedFrames { get; init; }
        public double? RecentSeconds { get; init; }
        public string? WaitMapping { get; init; }
        public bool DiagnosticsAvailable { get; init; }
    }

    internal sealed class Tracker
    {
        private sealed record Sample(DateTimeOffset At, HookLinkHealth.Waits Waits);
        private readonly Dictionary<string, List<Sample>> _samples = new();
        private readonly object _gate = new();

        internal (long? Frames, double? Seconds) Observe(string key, DateTimeOffset at, HookLinkHealth.Waits waits)
        {
            lock (_gate)
            {
                foreach (var old in _samples.Where(s => at - s.Value[^1].At > TimeSpan.FromSeconds(10)).Select(s => s.Key).ToList())
                    _samples.Remove(old);
                if (!_samples.TryGetValue(key, out var samples))
                {
                    if (_samples.Count >= 256) _samples.Remove(_samples.MinBy(s => s.Value[^1].At).Key);
                    _samples[key] = samples = new();
                }
                if (samples.Count > 0)
                {
                    var last = samples[^1];
                    if (at < last.At) return (null, null);
                    if (at == last.At) waits = last.Waits;
                    if (waits.Frames < last.Waits.Frames || waits.Rescued < last.Waits.Rescued || waits.Unrescued < last.Waits.Unrescued
                        || waits.Late1 < last.Waits.Late1 || waits.Late2 < last.Waits.Late2 || waits.Late3 < last.Waits.Late3)
                        samples.Clear();
                }
                if (samples.Count == 0 || at > samples[^1].At) samples.Add(new(at, waits));
                var baseline = samples.LastOrDefault(s => at - s.At >= TimeSpan.FromSeconds(3));
                (long?, double?) result = baseline is not null && at - baseline.At <= TimeSpan.FromSeconds(5)
                    ? (waits.Unrescued - baseline.Waits.Unrescued, (at - baseline.At).TotalSeconds)
                    : (null, null);
                samples.RemoveAll(s => at - s.At > TimeSpan.FromSeconds(5));
                if (samples.Count > 16) samples.RemoveRange(0, samples.Count - 16);
                return result;
            }
        }
    }

    internal static IReadOnlyList<Link> Collect(RoomSnap room, IEnumerable<GameFolderEntry> folders,
        DateTimeOffset since, DateTimeOffset now, Tracker? tracker = null, IReadOnlyList<RelayGrantInfo>? grants = null)
    {
        var result = new List<Link>();
        foreach (var folder in folders)
        {
            var snapshot = HookLiveStats.Read(folder.Path, now);
            if (snapshot is null || snapshot.Phase != 4 || snapshot.At < since) continue;
            var serial = HookLiveStats.OwnSerial(snapshot.Serial, HookLiveStats.FolderSerial(folder.Path));
            if (serial is null) continue;
            var observers = room.Seats.Where(s => !s.Cpu && s.Sk == SeatKeys.Serial(room.RoomId, serial)).ToArray();
            if (observers.Length != 1) continue;
            var observer = observers[0];
            if (snapshot.LinkHealth is { } health)
            {
                if (health.Started < since || health.Started > snapshot.At || !RoomMatches(health, room, observer, grants)) continue;
                var hashes = health.Peers.GroupBy(p => p.Hash, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1).Select(g => g.Single());
                var mapped = hashes.Select(p => (Peer: p, Seat: Target(room, observer, p, health.Room is not null))).Where(p => p.Seat is not null)
                    .GroupBy(p => p.Seat!.Sk, StringComparer.Ordinal);
                foreach (var matches in mapped)
                {
                    if (matches.Count() != 1) continue;
                    var (peer, target) = matches.Single();
                    var waits = peer.Waiting;
                    var recent = waits is not null && tracker is not null
                        ? tracker.Observe($"{folder.Path}|{room.RoomId}|{health.Pid}|{health.Battle}|{health.Started.ToUnixTimeMilliseconds()}|{peer.Hash}|{waits.Pad}|{waits.Mapping}",
                            snapshot.At, waits) : (Frames: (long?)null, Seconds: (double?)null);
                    result.Add(new(Name(observer), Name(target!), peer.RecentRtt ?? peer.Rtt, peer.Jitter, peer.Loss,
                        waits?.Frames, waits?.Late1, waits?.Late2, waits?.Late3, peer.Path,
                        waits is not null, recent.Frames >= 30)
                    {
                        RescuedFrames = waits?.Rescued, UnrescuedFrames = waits?.Unrescued,
                        RecentUnrescuedFrames = recent.Frames, RecentSeconds = recent.Seconds,
                        WaitMapping = waits?.Mapping, DiagnosticsAvailable = true,
                    });
                }
                continue;
            }
            foreach (var group in snapshot.Peers.GroupBy(p => p.Serial, StringComparer.Ordinal))
            {
                if (group.Count() != 1 || group.Key == serial) continue;
                var peer = group.Single();
                var targets = room.Seats.Where(s => !s.Cpu && s.Sk == SeatKeys.Serial(room.RoomId, peer.Serial)).ToArray();
                if (targets.Length != 1) continue;
                var live = peer.Src == "pkt" && peer.Samples != 0;
                result.Add(new(Name(observer), Name(targets[0]), live ? peer.Rtt : null,
                    live ? peer.Jitter ?? (peer.Max is int max && max >= peer.Rtt ? max - peer.Rtt : null) : null,
                    live ? peer.Loss : null, null, null, null, null, null, false, false));
            }
        }
        return result;
    }

    private static bool RoomMatches(HookLinkHealth.Snapshot health, RoomSnap room, RoomSeat observer, IReadOnlyList<RelayGrantInfo>? grants)
    {
        if (health.Room is null) return true;
        foreach (var grant in grants ?? Array.Empty<RelayGrantInfo>())
        {
            if (grant.RoomId != room.RoomId || grant.Sk != observer.Sk) continue;
            var sessions = grant.Grant.Split('\n').Where(l => l.StartsWith("session=", StringComparison.Ordinal)).ToArray();
            if (sessions.Length == 1 && ulong.TryParse(sessions[0].AsSpan(8).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var session)
                && session.ToString("x16", CultureInfo.InvariantCulture) == health.Room) return true;
        }
        return false;
    }

    private static RoomSeat? Target(RoomSnap room, RoomSeat observer, HookLinkHealth.Peer peer, bool sessionMatched)
    {
        var matches = room.Seats.Where(s => !s.Cpu && s.Sk != observer.Sk && s.Sk is not null &&
            (peer.Identity == "serial" && peer.Serial is not null && s.Sk == SeatKeys.Serial(room.RoomId, peer.Serial)
                || sessionMatched && peer.Identity == "seat" && peer.Seat is int seat && s.RelaySlot == seat - 1)).ToArray();
        if (matches.Length != 1) return null;
        if (sessionMatched && peer.Identity == "serial" && peer.Seat is int slot && room.Seats.Any(s => s.RelaySlot == slot - 1 && s.Sk != matches[0].Sk))
            return null;
        return matches[0];
    }

    private static string Name(RoomSeat seat) => seat.Hidden ? "Hidden player" : seat.Name ?? "Player";
}
