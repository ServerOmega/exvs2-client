using System.Collections.Concurrent;

namespace Exvs2.CardServer.Core.Play;

/// <summary>
/// [2026-11-22] What a cab tells the card server right after online matching and before the battle (MthdCheckCommunication,
/// about 1–2 minutes before MthdSaveVsmOnResult in the 2026-11-22 logs): its own pilot and picked suit
/// (skill_point_mobile_suit_id, the suit the result is later credited to), class/level, and for every other player their
/// pcb serial, pilot, suit and the game's own pre-battle RTT to them. In memory only; nothing here is logged or sent on.
/// </summary>
public sealed class PreBattleStore
{
    public sealed record Peer(uint PilotId, string Serial, uint SuitId, uint RttMs, uint ClassId, uint LevelId);
    public sealed record Report(DateTimeOffset At, uint PilotId, uint SuitId, uint ClassId, uint LevelId, IReadOnlyList<Peer> Players);

    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(15);
    private readonly ConcurrentDictionary<uint, Report> _byPilot = new();

    public void Note(Report r)
    {
        if (r.PilotId == 0) return;
        _byPilot[r.PilotId] = r;
        var cut = r.At - Keep;
        foreach (var kv in _byPilot) if (kv.Value.At < cut) _byPilot.TryRemove(kv.Key, out _);
    }

    /// <summary>The newest report from a local pilot, if not older than <paramref name="since"/>.</summary>
    public Report? Of(uint pilotId, DateTimeOffset since) =>
        _byPilot.TryGetValue(pilotId, out var r) && r.At >= since ? r : null;

    /// <summary>
    /// Suit and game RTT per seat of one room: local pilots by their own report, others by what the local cabs saw.
    /// Keys are the per-room seat keys (pilot key and serial key), like the matchmaker's room view.
    /// </summary>
    public (Dictionary<string, uint> Suits, Dictionary<string, uint> Rtt) ForRoom(uint roomId, IEnumerable<uint> localPilots, DateTimeOffset since)
    {
        var suits = new Dictionary<string, uint>(StringComparer.Ordinal);
        var rtt = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var pid in localPilots)
        {
            if (Of(pid, since) is not { } r) continue;
            if (r.SuitId != 0) suits[SeatKeys.Pilot(roomId, pid)] = r.SuitId;
            foreach (var p in r.Players)
            {
                var keys = new List<string>(2);
                if (p.PilotId != 0) keys.Add(SeatKeys.Pilot(roomId, p.PilotId));
                if (!string.IsNullOrWhiteSpace(p.Serial)) keys.Add(SeatKeys.Serial(roomId, p.Serial.Trim()));
                foreach (var k in keys)
                {
                    if (p.SuitId != 0) suits.TryAdd(k, p.SuitId);
                    if (p.RttMs is > 0 and < 5000) rtt[k] = Math.Max(rtt.GetValueOrDefault(k), p.RttMs);   // worst seen by a cab here
                }
            }
        }
        return (suits, rtt);
    }
}
