using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Exvs2.CardServer.Core.Play;

/// <summary>
/// [2026-12-06 room data] One player's post-match numbers as their own Client shares them through the matchmaker
/// (POST /tag/room/report), so the other players' Clients, on any server of the room, can show them too. Per-room keys
/// only: <see cref="Pk"/> is the player's pilot key, <see cref="Sk"/> the cab's serial key and each link's ToSk the other
/// cab's serial key (<see cref="SeatKeys"/>). Never pilot ids, card ids, serials or addresses.
/// </summary>
public sealed record SharedReport
{
    [JsonPropertyName("pk")] public string Pk { get; init; } = "";
    [JsonPropertyName("sk"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Sk { get; init; }
    [JsonPropertyName("revenge")] public uint Revenge { get; init; }
    [JsonPropertyName("playedAt")] public long PlayedAt { get; init; }
    [JsonPropertyName("suitId")] public uint SuitId { get; init; }
    [JsonPropertyName("suitName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SuitName { get; init; }
    [JsonPropertyName("win"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Win { get; init; }
    [JsonPropertyName("partnerPk"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PartnerPk { get; init; }
    [JsonPropertyName("partnerCpu"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool PartnerCpu { get; init; }
    [JsonPropertyName("foePks")] public IReadOnlyList<string> FoePks { get; init; } = Array.Empty<string>();
    [JsonPropertyName("battle"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public SharedBattle? Battle { get; init; }
    [JsonPropertyName("net"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public SharedNet? Net { get; init; }
    [JsonPropertyName("links")] public IReadOnlyList<SharedLink> Links { get; init; } = Array.Empty<SharedLink>();
}

public sealed record SharedBattle
{
    [JsonPropertyName("score")] public uint? Score { get; init; }
    [JsonPropertyName("rank")] public uint? Rank { get; init; }
    [JsonPropertyName("downed")] public uint? Downed { get; init; }
    [JsonPropertyName("kills")] public uint? Kills { get; init; }
    [JsonPropertyName("givenDamage")] public uint? GivenDamage { get; init; }
    [JsonPropertyName("takenDamage")] public uint? TakenDamage { get; init; }
    [JsonPropertyName("bestCombo")] public uint? BestCombo { get; init; }
    [JsonPropertyName("overheats")] public uint? Overheats { get; init; }
    [JsonPropertyName("burstUses")] public uint? BurstUses { get; init; }
    [JsonPropertyName("burstType")] public uint? BurstType { get; init; }
    [JsonPropertyName("winStreak")] public uint? WinStreak { get; init; }
    [JsonPropertyName("elapsedSeconds")] public uint? ElapsedSeconds { get; init; }
    [JsonPropertyName("overlimit")] public bool? Overlimit { get; init; }
    [JsonPropertyName("oneOnOne")] public bool? OneOnOne { get; init; }
    [JsonPropertyName("badgePoints")] public int? BadgePoints { get; init; }
    [JsonPropertyName("rateBefore")] public double? RateBefore { get; init; }
    [JsonPropertyName("rateAfter")] public double? RateAfter { get; init; }
    [JsonPropertyName("rateChange")] public double? RateChange { get; init; }
    [JsonPropertyName("feats")] public IReadOnlyList<string>? Feats { get; init; }
}

public sealed record SharedNet
{
    [JsonPropertyName("inputDelay")] public uint? InputDelay { get; init; }
    [JsonPropertyName("startDelay")] public uint? StartDelay { get; init; }
    [JsonPropertyName("stalls")] public uint? Stalls { get; init; }
    [JsonPropertyName("stallFrames")] public uint? StallFrames { get; init; }
    [JsonPropertyName("delayMin")] public int? DelayMin { get; init; }
    [JsonPropertyName("delayMax")] public int? DelayMax { get; init; }
    [JsonPropertyName("delayAvg")] public double? DelayAvg { get; init; }
    [JsonPropertyName("delaySource")] public string? DelaySource { get; init; }
    [JsonPropertyName("delayLabel")] public string? DelayLabel { get; init; }
}

public sealed record SharedLink
{
    [JsonPropertyName("toSk")] public string ToSk { get; init; } = "";
    [JsonPropertyName("rtt")] public uint Rtt { get; init; }
    [JsonPropertyName("maxRtt")] public uint? MaxRtt { get; init; }
    [JsonPropertyName("lossPercent")] public double? LossPercent { get; init; }
}

public static class MatchShare
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>A per-room seat key: 16 lowercase hex characters.</summary>
    public static bool IsKey(string? k) => k is { Length: 16 } && k.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static readonly string[] FeatWords = { "Perfect win", "Great win", "No damage taken", "Complete down", "Complete defeat" };

    /// <summary>
    /// The report a Client shares for one of its own players, from that player's saved result. <paramref name="ownSk"/> is
    /// the player's cab key (null when unknown); <paramref name="suitName"/> a name this Client knows for the suit (or null);
    /// <paramref name="delay"/> the hook / keyDelay label for the cab when there is one.
    /// </summary>
    public static SharedReport Build(MatchNet.Report r, string? ownSk, string? suitName, MatchNet.HookDelayOverlay? delay)
    {
        string K(uint pilot) => SeatKeys.Pilot(r.RoomId, pilot);
        var b = r.Battle;
        SharedNet? net = null;
        if (r.Net is { } n)
            net = new SharedNet
            {
                InputDelay = delay?.InputDelay is int d && d >= 0 ? (uint)d : n.InputDelay, StartDelay = n.StartDelay, Stalls = n.Stalls, StallFrames = n.StallFrames,
                // [2026-12-06 netcode active] no hook stats for this cab and the game's flag 0: "hook off", not "fixed"
                DelayMin = delay?.Min, DelayMax = delay?.Max, DelayAvg = delay?.Avg,
                DelaySource = delay?.Source ?? (n.DelaySource == 0 ? MatchNet.HookOffSource : MatchNet.DelaySourceName(n.DelaySource)),
                DelayLabel = delay?.Label is { Length: > 0 } l ? l : delay is null && n.DelaySource == 0 ? MatchNet.HookOffLabel : null,
            };
        else if (delay is { } dl && (dl.Label is { Length: > 0 } || dl.Min is not null))
            net = new SharedNet { InputDelay = (uint?)(dl.InputDelay ?? dl.Max ?? dl.Min), DelayMin = dl.Min, DelayMax = dl.Max, DelayAvg = dl.Avg, DelaySource = dl.Source, DelayLabel = dl.Label };
        return new SharedReport
        {
            Pk = K(r.PilotId), Sk = IsKey(ownSk) ? ownSk : null, Revenge = r.Revenge, PlayedAt = (long)Math.Min(r.PlayedAt, (ulong)long.MaxValue),
            SuitId = r.SuitId, SuitName = string.IsNullOrWhiteSpace(suitName) || suitName.StartsWith("MS #", StringComparison.Ordinal) ? null : suitName,
            Win = r.Win,
            PartnerPk = r.Partner is { PilotId: > 0, Cpu: false } p ? K(p.PilotId) : null, PartnerCpu = r.Partner?.Cpu == true,
            FoePks = r.Foes.Where(f => f.PilotId != 0 && !f.Cpu).Select(f => K(f.PilotId)).Take(3).ToList(),
            Battle = b is null ? null : new SharedBattle
            {
                Score = b.Score, Rank = b.Rank == 0 ? null : b.Rank, Downed = b.Downed, Kills = (uint)Math.Min(r.Foes.Sum(f => (long)f.Downed), uint.MaxValue),
                GivenDamage = b.GivenDamage, TakenDamage = b.TakenDamage, BestCombo = b.BestCombo, Overheats = b.Overheats, BurstUses = b.BurstUses,
                BurstType = b.BurstType, WinStreak = b.WinStreak, ElapsedSeconds = b.ElapsedSeconds, Overlimit = b.Overlimit, OneOnOne = b.OneOnOne,
                BadgePoints = b.BadgePoints, RateBefore = b.RateBefore, RateAfter = b.RateAfter, RateChange = b.RateChange,
                Feats = MatchNet.Feats(b).ToList(),
            },
            Net = net,
            Links = (r.Net?.Peers ?? Array.Empty<MatchNet.Peer>()).Take(7)
                .Select(p => new SharedLink { ToSk = SeatKeys.Serial(r.RoomId, p.Serial), Rtt = Math.Min(p.Rtt, 5000), MaxRtt = Math.Min(p.MaxRtt, 5000), LossPercent = MatchNet.LossPercent(p.Loss) })
                .ToList(),
        };
    }

    public static JsonObject ToJson(SharedReport r) => (JsonObject)JsonSerializer.SerializeToNode(r, Json)!;

    /// <summary>A shared report from the matchmaker, checked field by field (null when it has no valid player key).</summary>
    public static SharedReport? Parse(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        SharedReport? r;
        try { r = o.Deserialize<SharedReport>(Json); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException) { return null; }
        if (r is null || !IsKey(r.Pk)) return null;
        string? Text(string? s, int max)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var t = new string(s.Where(c => !char.IsControl(c) && c != '<' && c != '>').ToArray()).Trim();
            return t.Length == 0 ? null : t.Length > max ? t[..max] : t;
        }
        return r with
        {
            Sk = IsKey(r.Sk) ? r.Sk : null,
            SuitName = Text(r.SuitName, 40),
            PartnerPk = IsKey(r.PartnerPk) ? r.PartnerPk : null,
            FoePks = (r.FoePks ?? Array.Empty<string>()).Where(IsKey).Take(3).ToList(),
            Battle = r.Battle is { } b ? b with { Feats = (b.Feats ?? Array.Empty<string>()).Where(f => FeatWords.Contains(f)).Take(5).ToList() } : null,
            Net = r.Net is { } nn ? nn with { DelayLabel = Text(nn.DelayLabel, 40), DelaySource = Text(nn.DelaySource, 12) } : null,
            Links = (r.Links ?? Array.Empty<SharedLink>()).Where(l => l is not null && IsKey(l.ToSk) && l.Rtt <= 5000).Take(7).ToList(),
        };
    }

    /// <summary>Same match: same room revenge number, and start times that agree (or one side didn't say).</summary>
    public static bool SameMatch(SharedReport s, MatchNet.Report r) =>
        s.Revenge == r.Revenge && (s.PlayedAt == 0 || r.PlayedAt == 0 || Math.Abs((double)s.PlayedAt - r.PlayedAt) <= 300);

    /// <summary>The player line a shared report gives (source "shared": every field is the player's own).</summary>
    public static MatchNet.PlayerBattle? BattleOf(SharedReport s)
    {
        if (s.Battle is not { } b) return null;
        return new MatchNet.PlayerBattle("shared", s.Win, b.BurstType ?? 0, b.Score, b.Rank, b.Downed, null, b.Kills,
            b.GivenDamage, b.TakenDamage, b.BestCombo, b.Overheats, b.Overlimit == true, b.OneOnOne == true, b.BurstUses,
            b.WinStreak, b.BadgePoints, b.RateBefore, b.RateAfter, b.RateChange, b.Feats ?? Array.Empty<string>());
    }

    public static MatchNet.PlayerNet? NetOf(SharedReport s)
    {
        if (s.Net is not { } n) return null;
        var input = n.InputDelay ?? 0;
        // [2026-12-06 netcode active] an older Client's bare "fixed" (no range, no label) meant no hook stats for that cab: show "Hook off"
        if ((n.DelaySource is null or "fixed" or MatchNet.HookOffSource) && n.DelayMin is null && n.DelayMax is null && n.DelayLabel is null or MatchNet.HookOffLabel)
            return new MatchNet.PlayerNet(input, n.StartDelay ?? 0, MatchNet.HookOffSource, n.Stalls ?? 0, n.StallFrames ?? 0,
                null, null, null, MatchNet.HookOffLabel);
        return new MatchNet.PlayerNet(input, n.StartDelay ?? 0, n.DelaySource ?? "fixed", n.Stalls ?? 0, n.StallFrames ?? 0,
            n.DelayMin, n.DelayMax, n.DelayAvg, n.DelayLabel ?? input.ToString(CultureInfo.InvariantCulture) + "f");
    }
}
