using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;

namespace Exvs2.CardServer.Core.Play;

/// <summary>
/// [2026-11-20 current room / post-match summary] The game's own network numbers for one online match, read back from the
/// raw SaveVsmOnResult payloads in the result ledger (every card at this Client that played the match left one). Per
/// player: input delay, start delay, stalls ("posed" frames and count); per link between two cabs: rtt, max rtt and packet
/// loss. A cab's report lists the OTHER cabs only (never itself), by pcb serial. Serials never leave this class: a row is
/// put on a player by elimination between this Client's own reports, or by the matchmaker's per-room serial key
/// (<see cref="SeatKeys"/>), else it stays an anonymous "other cab".
/// </summary>
public static class MatchNet
{
    public sealed record Peer(string Serial, uint Rtt, uint MaxRtt, float Loss);
    public sealed record Net(uint InputDelay, uint StartDelay, uint DelaySource, uint Stalls, uint StallFrames, IReadOnlyList<Peer> Peers);
    /// <summary>Another player as one cab's result lists them. Downed: on a foe, how many times THIS reporter shot that foe
    /// down (the game fills it from the reporter's side only; checked against the foes' own downed_num on 2026-11-20).</summary>
    public sealed record Man(uint PilotId, bool Cpu, uint SuitId, uint Downed = 0, uint BurstType = 0);
    /// <summary>
    /// [2026-11-20 battle stats] The reporter's own battle numbers from PlayResultGroup. Only fields the game was seen to
    /// fill in real saved matches (2026-11-20 ledger: 28 online results) plus the two asked-for counters that were zero in
    /// all of them (EX burst uses, one-on-one), which the page shows only when non-zero. Kept out: link/cover/guard,
    /// burst/overlimit damage, ex_burst_xross (always 0), level/badge ids, stage ids, war_situation timeline.
    /// </summary>
    public sealed record Battle(uint Score, uint Rank, uint Downed, uint GivenDamage, uint TakenDamage, uint BestCombo, uint Overheats,
        bool Overlimit, bool OneOnOne, uint BurstUses, uint BurstType, uint ElapsedSeconds, uint WinStreak, int BadgePoints,
        double? RateBefore, double? RateAfter, double? RateChange,
        bool NoDamage, bool PerfectWin, bool GreatWin, bool CompleteDown, bool CompleteDefeat);
    /// <summary>One card's decoded online result.</summary>
    public sealed record Report(uint PilotId, uint RoomId, uint Revenge, ulong PlayedAt, bool Win, uint SuitId, Man? Partner, IReadOnlyList<Man> Foes, Net? Net, int Mode, bool Shuffle,
        Battle? Battle = null);

    /// <summary>Null when the payload isn't a SaveVsmOnResult with a result group.</summary>
    public static Report? Decode(byte[] payload)
    {
        Request.Types.SaveVsmOnResult m;
        try { m = Request.Types.SaveVsmOnResult.Parser.ParseFrom(payload); }
        catch (InvalidProtocolBufferException) { return null; }
        if (m.Result is not { } r) return null;
        Net? net = null;
        if (m.NetworkReport is { } n && (n.PcbData.Count > 0 || n.BattlePadInputDelayFrame != 0 || n.BattleStartDelayFrame != 0 || n.TotalPosedFrame != 0 || n.TotalPosedNum != 0))
            net = new Net(n.BattlePadInputDelayFrame, n.BattleStartDelayFrame, n.DelaySrcFlag, n.TotalPosedNum, n.TotalPosedFrame,
                n.PcbData.Where(p => !string.IsNullOrEmpty(p.PcbSerial)).Select(p => new Peer(p.PcbSerial, p.Rtt, p.MaxRtt, float.IsFinite(p.PacketLostRate) ? Math.Max(0, p.PacketLostRate) : 0)).ToList());
        static Man M(AdversaryManGroup a) => new(a.PilotId, a.CpuFlag != 0, a.MstMobileSuitId, a.DownNum, a.BurstType);
        static double? F(float f) => float.IsFinite(f) ? Math.Round(f, 2) : null;
        var cm = r.ClassMatchResult;
        var hasRate = cm is not null && (cm.BeforeRate != 0 || cm.AfterRate != 0);
        var battle = new Battle(r.ResultScore, r.ResultOrder, r.DownedNum, r.GivenDamage, r.TakenDamage, r.ComboGivenDamage, r.Overheat,
            r.OverlimitFlag, r.OneOnOneFlag, r.Burst, r.BurstType, r.VsElapsedTime, r.ConsecutiveWin, r.ObtainedBadgePoint,
            hasRate ? F(cm!.BeforeRate) : null, hasRate ? F(cm!.AfterRate) : null, hasRate ? F(cm!.ObtainedRate) : null,
            r.NoDamageFlag, r.PerfectWinFlag, r.GreatWinFlag, r.CompleteDownFlag, r.CompleteDefeatFlag);
        return new Report(m.PilotId, r.RoomId, r.RevengeNum, r.PlayedAt, r.WinFlag, r.MstMobileSuitId, r.Partner is { } p ? M(p) : null,
            r.Foes.Select(M).ToList(), net, (int)r.OnlineMatchingMode, m.ShuffleFlag, battle);
    }

    // ---------------------------------------------------------------- summary

    /// <summary>Where the room view puts each seat (from the matchmaker, all optional). Keys are per-room hashes.</summary>
    public sealed record SeatInfo(string? PilotKey, string? SerialKey, string? Name, bool Hidden, string? Server, string? Region, int Bars, string Connection, string Quality, string Home);

    /// <summary>[2026-12-13 lag waits] WaitsRescued / WaitsUnrescued: from the cab's hook log (local cabs with hook 1.3.11 or newer only):
    /// frames that had to wait for another player's input, split into the ones the short-wait rescue got in time and the real ones it
    /// did not. The game's own Stalls / StallFrames count both kinds, so they overstate how long a match really froze.</summary>
    public sealed record PlayerNet(uint InputDelay, uint StartDelay, string DelaySource, uint Stalls, uint StallFrames,
        int? DelayMin = null, int? DelayMax = null, double? DelayAvg = null, string? DelayLabel = null,
        int? WaitsRescued = null, int? WaitsUnrescued = null);

    /// <summary>Hook (or keyDelay) overlay for one local cab, keyed by the player's per-room seat key.</summary>
    public sealed record HookDelayOverlay(int? Min, int? Max, double? Avg, string Label, string Source, int? InputDelay = null,
        int? WaitsRescued = null, int? WaitsUnrescued = null);

    /// <summary>Puts hook / keyDelay labels on the local players in a post-match summary. The game's DelaySrcFlag stays in
    /// <see cref="DelaySourceName"/> but is not used for the visible label when an overlay is present: hook 1.2.2+ is
    /// adaptive, and the game still reports flag 0 ("fixed").</summary>
    public static Summary WithHookDelay(Summary s, IReadOnlyDictionary<string, HookDelayOverlay> byPk)
    {
        if (byPk.Count == 0) return s;
        var players = s.Players.Select(p =>
        {
            if (p.Pk is null || !byPk.TryGetValue(p.Pk, out var h)) return p;
            if (p.Net is { } n)
                return p with { Net = n with {
                    InputDelay = h.InputDelay is int d && d >= 0 ? (uint)d : n.InputDelay,
                    DelaySource = h.Source, DelayMin = h.Min, DelayMax = h.Max, DelayAvg = h.Avg,
                    DelayLabel = h.Source == "reported" ? ReportedDelayLabel(h.InputDelay is > 0 ? (uint)h.InputDelay.Value : n.InputDelay) : h.Label,
                    WaitsRescued = h.WaitsRescued, WaitsUnrescued = h.WaitsUnrescued } };
            if (h.Label is { Length: > 0 } || h.Min is not null)
                return p with { Net = new PlayerNet((uint)Math.Max(0, h.InputDelay ?? h.Max ?? h.Min ?? 0), 0, h.Source, 0, 0, h.Min, h.Max, h.Avg, h.Label, h.WaitsRescued, h.WaitsUnrescued) };
            return p;
        }).ToList();
        // the stall flags and the delay note depend on the hook numbers just added: redo them (ping and loss flags stay)
        var flags = s.Flags.Where(f => !f.StartsWith("Stalls: ", StringComparison.Ordinal) && !f.StartsWith("Waits: ", StringComparison.Ordinal)).ToList();
        flags.AddRange(StallFlags(players));
        return s with { Players = players, Flags = flags, Info = DelayInfo(players) };
    }


    /// <summary>Pk = the matchmaker's per-room key of this player (null for CPUs / unknown), to line up with the room view.</summary>
    public sealed record Player(string Key, string Team, bool You, bool Here, bool Cpu, string Name, bool Hidden, uint SuitId, string? Server, string? Region,
        int Bars, string Connection, PlayerNet? Net, uint? WorstRtt, uint? WorstMaxRtt, double? WorstLossPercent, string? Pk = null, PlayerBattle? Battle = null);

    /// <summary>
    /// [2026-11-20 battle stats] One player's battle line. Source "saved" = this player's own result is saved at this Client
    /// (every field is theirs). Source "seen" = their result is saved on another Client (or they're a CPU): only what this
    /// Client's cabs listed about them: suit, burst type, win (from their team) and how many times this Client's players
    /// shot them down (ShotDownByHere; null when nobody here was on the other team). Null = not known, never a guess.
    /// Kills = the foes this player shot down, from their own result (sum of the foes' down_num in it).
    /// </summary>
    public sealed record PlayerBattle(string Source, bool? Win, uint BurstType, uint? Score, uint? Rank, uint? ShotDown, uint? ShotDownByHere, uint? Kills,
        uint? GivenDamage, uint? TakenDamage, uint? BestCombo, uint? Overheats, bool Overlimit, bool OneOnOne, uint? BurstUses,
        uint? WinStreak, int? BadgePoints, double? RateBefore, double? RateAfter, double? RateChange, IReadOnlyList<string> Feats);

    /// <summary>One cab's view of another: From reported it. To is a player key, or "other-N" when it can't be placed.</summary>
    public sealed record Link(string From, string To, uint Rtt, uint MaxRtt, double LossPercent);

    public sealed record Summary(bool HasNetwork, string? Note, ulong PlayedAt, bool Win, string Mode, int Reporters, IReadOnlyList<Player> Players,
        IReadOnlyList<Link> Links, IReadOnlyList<string> Flags, uint ElapsedSeconds = 0, bool HasBattle = false, int SharedReports = 0,
        IReadOnlyList<string>? Info = null);

    /// <summary>The game's end-of-match flags, in plain words (only the set ones).</summary>
    public static IReadOnlyList<string> Feats(Battle b)
    {
        var l = new List<string>();
        if (b.PerfectWin) l.Add("Perfect win");
        if (b.GreatWin) l.Add("Great win");
        if (b.NoDamage) l.Add("No damage taken");
        if (b.CompleteDown) l.Add("Complete down");
        if (b.CompleteDefeat) l.Add("Complete defeat");
        return l;
    }

    /// <summary>The battle line of one seat (see <see cref="PlayerBattle"/>).</summary>
    private static PlayerBattle? BattleOf(uint pilot, bool cpu, string team, Report viewer, IReadOnlyList<Report> all, Report? own)
    {
        if (own?.Battle is { } b)
        {
            var kills = (uint)own.Foes.Sum(f => (long)f.Downed);
            return new PlayerBattle("saved", own.Win, b.BurstType, b.Score, b.Rank == 0 ? null : b.Rank, b.Downed, null, kills,
                b.GivenDamage, b.TakenDamage, b.BestCombo, b.Overheats, b.Overlimit, b.OneOnOne, b.BurstUses,
                b.WinStreak, b.BadgePoints, b.RateBefore, b.RateAfter, b.RateChange, Feats(b));
        }
        if (pilot == 0 && !cpu) return null;
        // what the reports at this Client say about them
        Man? seen = null; long byHere = 0; var opposite = false; bool? win = null;
        foreach (var r in all)
        {
            if (r.Battle is null) continue;
            var asPartner = r.Partner is { } pa && pa.PilotId == pilot && pilot != 0 ? pa : null;
            var asFoe = pilot == 0 ? null : r.Foes.FirstOrDefault(f => f.PilotId == pilot);
            if (asPartner is not null) { seen ??= asPartner; win ??= r.Win; }
            if (asFoe is not null) { seen ??= asFoe; opposite = true; byHere += asFoe.Downed; win ??= !r.Win; }
        }
        if (cpu)
        {
            // a CPU seat: the viewer's own list is all there is
            seen = team == "yours" ? viewer.Partner : null;
            win = team == "yours" ? viewer.Win : !viewer.Win;
        }
        if (seen is null && !cpu) return null;
        return new PlayerBattle("seen", win, seen?.BurstType ?? 0, null, null, null, opposite ? (uint)byHere : null, null,
            null, null, null, null, false, false, null, null, null, null, null, null, Array.Empty<string>());
    }

    /// <summary>A max rtt at or over this (ms) is called a spike.</summary>
    public const uint SpikeMs = 150;
    /// <summary>Stall frames at or over this are called out (one second at 60 fps).</summary>
    public const uint StallFlagFrames = 60;
    /// <summary>[2026-12-13 lag waits] A player is flagged for stalls from the hook's real (unrescued) waits once there are at least this
    /// many; rescued waits never count. Matches with 0-3 of them played smoothly, one with 80 did not.</summary>
    public const int UnrescuedFlagWaits = 10;
    /// <summary>The post-match flag and the room card's "laggy" row use the same rule: real waits when the cab's hook reported them,
    /// else the game's own stall frames.</summary>
    public static bool StallsBad(PlayerNet? n) => n is null ? false : n.WaitsUnrescued is int u ? u >= UnrescuedFlagWaits : n.StallFrames >= StallFlagFrames;

    /// <summary>The game's packet_lost_rate as a percent: a 0..1 fraction is scaled, larger values are taken as a percent already.</summary>
    public static double LossPercent(float rate) => rate <= 1f ? Math.Round(rate * 100.0, 2) : Math.Round(Math.Min(rate, 100f), 2);

    /// <summary>Legacy labels accepted from older Clients. Missing delay samples never establish hook state.</summary>
    public const string HookOffSource = "hook off", HookOffLabel = "Hook off";

    /// <summary>The saved game value, not an inferred adaptive range or hook verdict. A bare zero can mean absent.</summary>
    public static string ReportedDelayLabel(uint? delay) =>
        delay is > 0 and <= 32 ? delay.Value.ToString(CultureInfo.InvariantCulture) + "f" : "Not reported";

    /// <summary>The game's flag 0 can occur with adaptive netcode, so it is not a hook-state verdict.</summary>
    public static string DelaySourceName(uint flag) => flag switch { 0 => "fixed", 1 => "dynamic", _ => "flag " + flag.ToString(CultureInfo.InvariantCulture) };

    public static string ModeName(int mode, bool shuffle) => mode switch
    {
        (int)OnlineMatchingMode.OmmClass => "class",
        (int)OnlineMatchingMode.OmmFes => "fes",
        (int)OnlineMatchingMode.OmmFree => shuffle ? "shuffle" : "free",
        (int)OnlineMatchingMode.OmmPrivate => "private",
        _ => shuffle ? "shuffle" : "online",
    };

    /// <summary>
    /// The summary for <paramref name="viewer"/>'s match. <paramref name="others"/> are the other reports from the same match
    /// at this Client (same room, revenge and start time). <paramref name="nameOf"/> names a pilot that has a card here
    /// (null = not ours). <paramref name="seats"/> is the room view the matchmaker gave while the match was on (may be empty).
    /// </summary>
    /// <param name="shared">[2026-12-06 room data] Reports other players' own Clients shared through the matchmaker (any
    /// match; only this one's are used, and never for a player whose own result is saved here).</param>
    public static Summary Summarize(Report viewer, IReadOnlyList<Report> others, Func<uint, string?> nameOf, IReadOnlyList<SeatInfo> seats,
        IReadOnlyList<SharedReport>? shared = null)
    {
        var all = new List<Report> { viewer };
        all.AddRange(others.Where(o => o.PilotId != viewer.PilotId && o.RoomId == viewer.RoomId && o.Revenge == viewer.Revenge && o.PlayedAt == viewer.PlayedAt).GroupBy(o => o.PilotId).Select(g => g.First()));
        var mode = ModeName(viewer.Mode, viewer.Shuffle);

        // the four seats from the viewer's own result: you, your partner, then the foes
        var people = new List<(string Key, string Team, uint Pilot, bool Cpu, uint Suit, bool You)> { ("p1", "yours", viewer.PilotId, false, viewer.SuitId, true) };
        if (viewer.Partner is { } pa && (pa.PilotId != 0 || pa.Cpu || pa.SuitId != 0)) people.Add(("p2", "yours", pa.PilotId, pa.Cpu, pa.SuitId, false));
        var fi = 0;
        foreach (var f in viewer.Foes) people.Add(("p" + (3 + fi++).ToString(CultureInfo.InvariantCulture), "theirs", f.PilotId, f.Cpu, f.SuitId, false));

        string PK(uint pilot) => pilot == 0 ? "" : SeatKeys.Pilot(viewer.RoomId, pilot);
        SeatInfo? SeatOf(uint pilot) { var k = PK(pilot); return k.Length == 0 ? null : seats.FirstOrDefault(s => s.PilotKey == k); }
        Report? ReportOf(uint pilot) => pilot == 0 ? null : all.FirstOrDefault(r => r.PilotId == pilot);
        // [2026-12-06 room data] shared reports of this match, for players whose own result is not saved here
        var localPks = all.Where(r => r.PilotId != 0).Select(r => PK(r.PilotId)).ToHashSet(StringComparer.Ordinal);
        var sharedBy = (shared ?? Array.Empty<SharedReport>())
            .Where(x => MatchShare.SameMatch(x, viewer) && !localPks.Contains(x.Pk))
            .GroupBy(x => x.Pk, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        SharedReport? SharedOf(uint pilot) => pilot == 0 ? null : sharedBy.GetValueOrDefault(PK(pilot));
        string? PersonOfPk(string? pk) => pk is null ? null : people.FirstOrDefault(x => x.Pilot != 0 && PK(x.Pilot) == pk).Key;

        // serial -> player key: (1) elimination between this Client's own reports, (2) the matchmaker's serial keys
        var serialTo = new Dictionary<string, string>(StringComparer.Ordinal);
        var withNet = all.Where(r => r.Net is not null).ToList();
        foreach (var r in withNet)
        {
            var mine = r.Net!.Peers.Select(p => p.Serial).ToHashSet(StringComparer.Ordinal);
            var seen = withNet.Where(o => o != r).SelectMany(o => o.Net!.Peers.Select(p => p.Serial)).Where(s => !mine.Contains(s)).Distinct(StringComparer.Ordinal).ToList();
            var who = people.FirstOrDefault(x => x.Pilot == r.PilotId && x.Pilot != 0).Key;
            if (seen.Count == 1 && who is not null) serialTo.TryAdd(seen[0], who);
        }
        // [2026-12-06 room data] a shared report names its own cab's key: that cab is that player
        foreach (var serial in withNet.SelectMany(r => r.Net!.Peers.Select(p => p.Serial)).Distinct(StringComparer.Ordinal))
        {
            if (serialTo.ContainsKey(serial)) continue;
            var sk = SeatKeys.Serial(viewer.RoomId, serial);
            var owner = sharedBy.Values.FirstOrDefault(x => x.Sk == sk);
            if (owner is not null && PersonOfPk(owner.Pk) is { } who && !serialTo.ContainsValue(who)) serialTo[serial] = who;
        }
        foreach (var serial in withNet.SelectMany(r => r.Net!.Peers.Select(p => p.Serial)).Distinct(StringComparer.Ordinal))
        {
            if (serialTo.ContainsKey(serial)) continue;
            var sk = SeatKeys.Serial(viewer.RoomId, serial);
            var seat = seats.FirstOrDefault(s => s.SerialKey == sk);
            if (seat?.PilotKey is null) continue;
            var who = people.FirstOrDefault(x => x.Pilot != 0 && PK(x.Pilot) == seat.PilotKey).Key;
            if (who is not null && !serialTo.ContainsValue(who)) serialTo[serial] = who;
        }
        // one human player still unplaced and one serial still unplaced (nobody reports themselves): that's them
        var allSerials = withNet.SelectMany(r => r.Net!.Peers.Select(p => p.Serial)).Distinct(StringComparer.Ordinal).ToList();
        var looseSerials = allSerials.Where(s => !serialTo.ContainsKey(s)).ToList();
        var loosePeople = people.Where(x => !x.Cpu && !serialTo.ContainsValue(x.Key) && ReportOf(x.Pilot) is null).ToList();
        if (looseSerials.Count == 1 && loosePeople.Count == 1) serialTo[looseSerials[0]] = loosePeople[0].Key;
        var otherN = 0;
        foreach (var s in allSerials.Where(s => !serialTo.ContainsKey(s))) serialTo[s] = "other-" + (++otherN).ToString(CultureInfo.InvariantCulture);

        var links = new List<Link>();
        foreach (var r in withNet)
        {
            var from = people.FirstOrDefault(x => x.Pilot == r.PilotId && x.Pilot != 0).Key;
            if (from is null) continue;
            foreach (var p in r.Net!.Peers)
                links.Add(new Link(from, serialTo[p.Serial], p.Rtt, p.MaxRtt, LossPercent(p.Loss)));
        }
        // [2026-12-06 room data] the other direction: links the other players' own Clients shared
        string? ToOf(string toSk)
        {
            foreach (var kv in serialTo) if (SeatKeys.Serial(viewer.RoomId, kv.Key) == toSk && !kv.Value.StartsWith("other-", StringComparison.Ordinal)) return kv.Value;
            if (sharedBy.Values.FirstOrDefault(x => x.Sk == toSk) is { } o && PersonOfPk(o.Pk) is { } w1) return w1;
            if (seats.FirstOrDefault(x => x.SerialKey == toSk)?.PilotKey is { } spk && PersonOfPk(spk) is { } w2) return w2;
            return null;
        }
        foreach (var x in sharedBy.Values)
        {
            if (PersonOfPk(x.Pk) is not { } from) continue;
            foreach (var l in x.Links)
                if (ToOf(l.ToSk) is { } to && to != from)
                    links.Add(new Link(from, to, l.Rtt, l.MaxRtt ?? l.Rtt, l.LossPercent ?? 0));
        }

        var players = new List<Player>();
        var opp = 0;
        foreach (var x in people)
        {
            var seat = x.Cpu ? null : SeatOf(x.Pilot);
            var local = x.Cpu ? null : nameOf(x.Pilot);
            var rep = ReportOf(x.Pilot);
            var sh = rep is null && !x.Cpu ? SharedOf(x.Pilot) : null;
            var hidden = local is null && seat?.Hidden == true;
            string name = x.Cpu ? "CPU" : !string.IsNullOrEmpty(local) ? local! : hidden ? "Hidden player" : !string.IsNullOrEmpty(seat?.Name) ? seat!.Name! :
                x.You ? "You" : x.Team == "yours" ? "Teammate" : "Opponent " + (++opp).ToString(CultureInfo.InvariantCulture);
            var touching = links.Where(l => l.From == x.Key || l.To == x.Key).ToList();
            var net = rep?.Net is { } n
                ? new PlayerNet(n.InputDelay, n.StartDelay, n.DelaySource == 0 ? "reported" : DelaySourceName(n.DelaySource),
                    n.Stalls, n.StallFrames, DelayLabel: ReportedDelayLabel(n.InputDelay))
                : sh is not null ? MatchShare.NetOf(sh) : null;
            var battle = sh is not null && MatchShare.BattleOf(sh) is { } sb
                ? (BattleOf(x.Pilot, x.Cpu, x.Team, viewer, all, null) is { ShotDownByHere: { } byHere } seen ? sb with { ShotDownByHere = byHere } : sb)
                : BattleOf(x.Pilot, x.Cpu, x.Team, viewer, all, x.You ? viewer : rep);
            var suit = x.Suit != 0 ? x.Suit : sh?.SuitId ?? 0;
            players.Add(new Player(x.Key, x.Team, x.You, rep is not null, x.Cpu, name, hidden, suit, seat?.Server, hidden ? null : seat?.Region,
                seat?.Bars ?? 0, seat?.Connection ?? "unknown", net,
                touching.Count == 0 ? null : touching.Max(l => l.Rtt), touching.Count == 0 ? null : touching.Max(l => l.MaxRtt),
                touching.Count == 0 ? null : touching.Max(l => l.LossPercent), x.Cpu || x.Pilot == 0 ? null : PK(x.Pilot),
                battle));
        }
        if (otherN > 0)
            for (var i = 1; i <= otherN; i++)
            {
                var k = "other-" + i.ToString(CultureInfo.InvariantCulture);
                var touching = links.Where(l => l.To == k).ToList();
                players.Add(new Player(k, "unknown", false, false, false, "Other cab " + i.ToString(CultureInfo.InvariantCulture), false, 0, null, null, 0, "unknown", null,
                    touching.Max(l => l.Rtt), touching.Max(l => l.MaxRtt), touching.Max(l => l.LossPercent)));
            }

        // plain-words flags, worst first
        var flags = new List<string>();
        string N(string key) => players.FirstOrDefault(p => p.Key == key)?.Name ?? key;
        foreach (var l in links.Where(l => l.MaxRtt >= SpikeMs).OrderByDescending(l => l.MaxRtt).Take(4))
            flags.Add($"Ping spike: {N(l.From)} → {N(l.To)} peaked at {l.MaxRtt} ms (average {l.Rtt} ms).");
        foreach (var l in links.Where(l => l.LossPercent > 0).OrderByDescending(l => l.LossPercent).Take(4))
            flags.Add($"Packet loss: {N(l.From)} → {N(l.To)} lost {l.LossPercent.ToString("0.##", CultureInfo.InvariantCulture)}%.");
        flags.AddRange(StallFlags(players));
        var info = DelayInfo(players);   // [2026-12-13 lag waits] different input delays are by design: information, never a flag

        var usedShared = sharedBy.Values.Where(x => PersonOfPk(x.Pk) is not null).ToList();
        var has = withNet.Count > 0 || usedShared.Any(x => x.Net is not null || x.Links.Count > 0);
        return new Summary(has, has ? null : "No network data", viewer.PlayedAt, viewer.Win, mode, withNet.Count, players, links, flags,
            viewer.Battle?.ElapsedSeconds ?? 0, all.Any(r => r.Battle is not null) || usedShared.Any(x => x.Battle is not null), usedShared.Count, info);
    }

    /// <summary>[2026-12-13 lag waits] A cab whose hook counted its waits is judged on the real (unrescued) ones only; the game's own stall
    /// counters stay the fallback for cabs without that number.</summary>
    internal static IReadOnlyList<string> StallFlags(IReadOnlyList<Player> players)
    {
        var l = new List<string>();
        foreach (var p in players.Where(p => p.Net is { WaitsUnrescued: not null } && StallsBad(p.Net)).OrderByDescending(p => p.Net!.WaitsUnrescued))
            l.Add($"Waits: {p.Name}'s game waited {p.Net!.WaitsUnrescued} times for another player's input that did not arrive in time"
                + (p.Net.WaitsRescued is > 0 ? $" ({p.Net.WaitsRescued} more were rescued in time and are not counted)." : "."));
        foreach (var p in players.Where(p => p.Net is { WaitsUnrescued: null } && StallsBad(p.Net)).OrderByDescending(p => p.Net!.StallFrames))
            l.Add($"Stalls: {p.Name}'s game paused {p.Net!.Stalls} times ({p.Net.StallFrames} frames, about {(p.Net.StallFrames / 60.0).ToString("0.0", CultureInfo.InvariantCulture)} s).");
        return l;
    }

    /// <summary>[2026-12-13 lag waits] Information (not a warning) when the cabs played at different input delays; each cab picks its own
    /// delay for its own links (frame-tagged inputs need no agreement), so a mismatch is normal.</summary>
    internal static IReadOnlyList<string> DelayInfo(IReadOnlyList<Player> players)
    {
        var delayed = players.Where(p => p.Net is not null).Select(p => (p.Name, Label: DelayRange(p.Net!))).ToList();
        if (delayed.Select(d => d.Label).Distinct(StringComparer.Ordinal).Count() <= 1) return Array.Empty<string>();
        return new[] { $"Input delay by cab: {string.Join(", ", delayed.Select(d => $"{d.Name} {d.Label}"))}. Each cab picks its own delay for its own links, so different numbers are normal." };
    }

    /// <summary>"5f", or "4–7f" when the hook sampled a range during the match (not just the number saved at the end).</summary>
    internal static string DelayRange(PlayerNet n)
    {
        if (n.DelayMin is int lo && n.DelayMax is int hi && lo != hi) return lo.ToString(CultureInfo.InvariantCulture) + "\u2013" + hi.ToString(CultureInfo.InvariantCulture) + "f";
        if (n.DelayMin is int one && n.DelayMax is int two && one == two) return one.ToString(CultureInfo.InvariantCulture) + "f";
        return n.InputDelay.ToString(CultureInfo.InvariantCulture) + "f";
    }
}

/// <summary>
/// [2026-11-20 current room] The matchmaker's per-room seat keys (exvs2-lobbies Matchmaker.CurrentRoom.cs): a pilot or a pcb
/// serial hashed with the room id, so the room view never carries ids or serials and the Client can still match seats.
/// Must stay byte-for-byte the same as the matchmaker's.
/// </summary>
public static class SeatKeys
{
    public static string Pilot(uint roomId, uint pilotId) => Hash($"exvs2-seat-v1|p|{roomId.ToString(CultureInfo.InvariantCulture)}|{pilotId.ToString(CultureInfo.InvariantCulture)}");
    public static string Serial(uint roomId, string serial) => Hash($"exvs2-seat-v1|s|{roomId.ToString(CultureInfo.InvariantCulture)}|{serial}");
    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();
}

/// <summary>Reads the post-match summary of one ledger row (and its siblings from the same match) out of the database.</summary>
public sealed class MatchNetStore(Database db)
{
    /// <summary>Same match = same room, revenge number and game start time; rows land within seconds of each other.</summary>
    public const int SiblingWindowSeconds = 120;

    public sealed record Row(long ResultId, long CardId, long PlayedAtUnix, MatchNet.Report Report);

    /// <summary>The row if it belongs to <paramref name="cardId"/> (null = not found / not yours / not an online match).
    /// <paramref name="cardId"/> null = any card (operator).</summary>
    public Row? Get(long resultId, long? cardId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT card_id, played_at, kind, payload FROM results WHERE result_id = $r";
        cmd.Parameters.AddWithValue("$r", resultId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var card = r.GetInt64(0);
        if (cardId is { } want && want != card) return null;
        if (r.GetString(2) != "vsm-on") return null;
        var rep = MatchNet.Decode((byte[])r[3]);
        return rep is null ? null : new Row(resultId, card, r.GetInt64(1), rep);
    }

    /// <summary>Every card's row from the same match (including <paramref name="row"/>).</summary>
    public IReadOnlyList<Row> Siblings(Row row)
    {
        var list = new List<Row>();
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT result_id, card_id, played_at, payload FROM results WHERE kind = 'vsm-on' AND played_at BETWEEN $a AND $b";
        cmd.Parameters.AddWithValue("$a", row.PlayedAtUnix - SiblingWindowSeconds);
        cmd.Parameters.AddWithValue("$b", row.PlayedAtUnix + SiblingWindowSeconds);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var rep = MatchNet.Decode((byte[])r[3]);
            if (rep is null || rep.RoomId != row.Report.RoomId || rep.Revenge != row.Report.Revenge || rep.PlayedAt != row.Report.PlayedAt) continue;
            list.Add(new Row(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), rep));
        }
        return list;
    }

    /// <summary>[2026-12-17 failed matches] The room ids of a card's online results received since <paramref name="sinceUnix"/>
    /// (a room with a saved result was played, so Match history doesn't list it as failed).</summary>
    public HashSet<uint> RoomIds(long cardId, long sinceUnix)
    {
        var set = new HashSet<uint>();
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT payload FROM results WHERE card_id = $c AND kind = 'vsm-on' AND received_at >= $s";
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$s", sinceUnix);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (MatchNet.Decode((byte[])r[0]) is { } rep) set.Add(rep.RoomId);
        return set;
    }

    /// <summary>The newest online row of a card (for the room view once the match is over).</summary>
    public Row? Latest(long cardId, long sinceUnix)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT result_id, played_at, payload FROM results WHERE card_id = $c AND kind = 'vsm-on' AND received_at >= $s ORDER BY result_id DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$s", sinceUnix);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var rep = MatchNet.Decode((byte[])r[2]);
        return rep is null ? null : new Row(r.GetInt64(0), cardId, r.GetInt64(1), rep);
    }
}
