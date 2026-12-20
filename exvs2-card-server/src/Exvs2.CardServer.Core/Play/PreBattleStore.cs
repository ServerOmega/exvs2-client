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
    /// <param name="UdpHp">[2026-12-13 ping limit] CheckCommunication.udp_hp_result (UdpHpResultType: 0 success .. 5 RTT out of limit ..
    /// 7 none; -1 = not sent). <paramref name="NatMapping"/> / <paramref name="NatFiltering"/>: the game's STUN NAT mapping and filtering
    /// types (0 none, 1 endpoint independent, 2 address dependent, 3 address and port dependent; -1 = not sent). No addresses.</param>
    public sealed record Report(DateTimeOffset At, uint PilotId, uint SuitId, uint ClassId, uint LevelId, IReadOnlyList<Peer> Players,
        int UdpHp = -1, int NatMapping = -1, int NatFiltering = -1)
    {
        public bool? FoundPlayer { get; init; }
    }

    /// <summary>[2026-12-13 ping limit] udp_hp_result = UDPHP_FAIL_RTT_OUT_OF_LIMIT: the game's pre-battle ping check was over its limit.</summary>
    public const int UdpHpRttOutOfLimit = 5;
    /// <summary>[2026-12-13 ping limit] The game's own pre-battle ping limit when the card server sends none (LoadBlackList.ThresholdDelayedRtt).</summary>
    public const uint DefaultPingLimitMs = 300;
    /// <summary>The limit in effect: the configured gameData.blacklistThresholdRtt, else the game's default.</summary>
    public static uint PingLimit(uint configured) => configured > 0 ? configured : DefaultPingLimitMs;

    /// <summary>[2026-12-13 ping limit] udp_hp_result as one short word for logs and the page.</summary>
    public static string HpWord(int r) => r switch
    {
        0 => "ok", 1 => "canceled-self", 2 => "canceled-other", 3 => "timeout", 4 => "no-packets",
        UdpHpRttOutOfLimit => "ping-limit", 6 => "other", 7 => "none", _ => "unknown",
    };

    /// <summary>[2026-12-13 ping limit] A STUN NAT mapping / filtering type as one short word.</summary>
    public static string NatWord(int t) => t switch { 0 => "none", 1 => "open", 2 => "address", 3 => "address-port", _ => "unknown" };

    // [2026-12-13 ping limit] kept as long as a finished room stays on the Current room page
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(35);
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

    /// <summary>
    /// [2026-12-13 ping limit] Seats of one room whose pre-battle ping was too high for the game to start: per seat key (pilot and serial key),
    /// the worst pre-battle RTT a cab here measured. A seat is listed when a cab here measured it over <paramref name="limitMs"/>, or when
    /// a cab here reported "RTT out of limit" (then the seats at or over the limit; if none is, the farthest seat, since the game's own
    /// average can sit over the limit while the reported number is just under it). Empty when nothing points at the ping limit.
    /// </summary>
    public Dictionary<string, uint> OverLimit(uint roomId, IEnumerable<uint> localPilots, DateTimeOffset since, uint limitMs)
    {
        var over = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var pid in localPilots)
        {
            if (Of(pid, since) is not { } r) continue;
            var peers = r.Players.Where(p => p.RttMs is > 0 and < 5000).ToList();
            var hit = peers.Where(p => p.RttMs >= limitMs).ToList();
            if (hit.Count == 0 && r.UdpHp == UdpHpRttOutOfLimit && peers.Count > 0) hit.Add(peers.MaxBy(p => p.RttMs)!);
            foreach (var p in hit)
            {
                if (p.PilotId != 0) Bump(SeatKeys.Pilot(roomId, p.PilotId), p.RttMs);
                if (!string.IsNullOrWhiteSpace(p.Serial)) Bump(SeatKeys.Serial(roomId, p.Serial.Trim()), p.RttMs);
            }
        }
        return over;
        void Bump(string k, uint ms) => over[k] = Math.Max(over.GetValueOrDefault(k), ms);
    }

    /// <summary>[2026-12-13 ping limit] What a local pilot's cab measured towards each other seat before the battle (serial key → RTT),
    /// for the matchmaker. Null when there is no fresh report.</summary>
    public IReadOnlyList<(string Sk, int RttMs)>? PeerRtts(uint roomId, uint pilotId, DateTimeOffset since) =>
        Of(pilotId, since) is not { } r ? null
            : r.Players.Where(p => p.RttMs is > 0 and < 5000 && !string.IsNullOrWhiteSpace(p.Serial))
                .Select(p => (SeatKeys.Serial(roomId, p.Serial.Trim()), (int)p.RttMs)).ToList();
}
