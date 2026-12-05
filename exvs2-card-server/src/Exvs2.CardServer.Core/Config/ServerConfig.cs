using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exvs2.CardServer.Core.Config;

/// <summary>
/// cardserver.json. Every value has a default, so an empty file (or none) gives a working local server.
/// Secrets (the matchmaker tag secret) are never kept in this file: they live in a separate file in the data
/// directory or in an environment variable. docs/CONFIG.md.
/// </summary>
public sealed class ServerConfig
{
    public ListenConfig Listen { get; set; } = new();
    /// <summary>Data directory (database, token file, backups). Relative paths are resolved against the config file's folder.</summary>
    public string DataDir { get; set; } = "data";
    /// <summary>
    /// IANA (America/Los_Angeles) or Windows (Pacific Standard Time) id for room times and daily resets.
    /// Empty or omitted: this PC's local zone. A value this PC does not know is logged and ignored (local is used).
    /// </summary>
    public string TimeZone { get; set; } = "";
    public MatchmakingConfig Matchmaking { get; set; } = new();
    public GameDataConfig GameData { get; set; } = new();
    /// <summary>EVENT mode (Xross Fes) schedule. Config/EventConfig.cs.</summary>
    public EventConfig Event { get; set; } = new();
    public CardConfig Cards { get; set; } = new();
    public LogConfig Logging { get; set; } = new();

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}

public sealed class ListenConfig
{
    /// <summary>
    /// Game-facing card protocol (what the cab's Server= points at). Plain HTTP, as the game expects. Defaults to 28080,
    /// the previous card server's port, so this server is a drop-in replacement (close the old one first).
    /// </summary>
    public string Game { get; set; } = "http://0.0.0.0:" + DefaultGamePort;
    public const int DefaultGamePort = 28080;
    /// <summary>Operator API. Must be loopback.</summary>
    public string Admin { get; set; } = "http://127.0.0.1:28105";
    /// <summary>Card-owner API (signed requests). Loopback by default; may be a LAN/WAN address.</summary>
    public string Owner { get; set; } = "http://127.0.0.1:28106";
    public bool OwnerEnabled { get; set; } = true;
    /// <summary>Answer the cab Test Menu network activation posts (/mucha_activation/otk and /signature). Off by
    /// default; when on, replies are harmless placeholders (no real certificates or secrets).</summary>
    public bool MuchaActivation { get; set; } = false;
    /// <summary>
    /// [2026-11-20 split cabs] More game ports, each sending its cabs to a different matchmaking server (a saved server's
    /// label or id from the Servers page; its own saved tag secret is used). A cab whose config.ini Server= points at
    /// one of these ports registers with that server instead of the Client's active one: e.g. two cabs on server A (28080) and
    /// two on server B (28081) from one Client, with one set of cards and stats. Empty = one matchmaker for every cab.
    /// </summary>
    public List<ExtraGameListen> ExtraGame { get; set; } = new();
}

/// <summary>[2026-11-20 split cabs] One extra game port and the saved matchmaking server its cabs use.</summary>
public sealed class ExtraGameListen
{
    public string Url { get; set; } = "";
    public string Server { get; set; } = "";
}

public sealed class MatchmakingConfig
{
    /// <summary>Label stored on every result row (e.g. "Server A", "third-party:foo"). Never changes stats.</summary>
    public string Label { get; set; } = "local";
    /// <summary>MMS URL sent to cabs in RegisterPcb (SRV_MATCH), used verbatim by the game. Empty: no online matching.</summary>
    public string MatchUrl { get; set; } = "";
    /// <summary>Base URL of the matchmaker's card-server API (rooms, names, friends). Empty: derived from MatchUrl (/match → /tag).</summary>
    public string TagUrl { get; set; } = "";
    /// <summary>File (in the data dir unless absolute) holding the shared tag secret. EXVS2_TAG_SECRET overrides it.</summary>
    public string TagSecretFile { get; set; } = "tag.secret";
    /// <summary>
    /// STUN host sent to cabs (SRV_STUN). Empty: the MatchUrl's host (the matchmaker answers STUN on the same machine), so
    /// picking a server by its match address alone is enough. "off" (or "none"): no STUN entry. Without SRV_STUN the cab
    /// gets node ids but never runs its NAT check, so it never sends EntryMatching and no online match can start.
    /// </summary>
    public string StunHost { get; set; } = "";
    public int StunPort { get; set; } = 3478;
    /// <summary>Send the card's selected custom room as PreLoadCard.matching_tag.</summary>
    public bool SendMatchingTag { get; set; } = true;
    /// <summary>Timeout for calls to the matchmaker. A slow matchmaker must never stall a cab reply for long.</summary>
    public int TimeoutMs { get; set; } = 2500;

    /// <summary>[2026-11-23 result-fixes] After a saved online result, send a leaderboard snapshot to
    /// POST {tagUrl}/leaderboard/submit (same X-Tag-Secret). Off: no snapshots are sent.</summary>
    public bool SubmitLeaderboard { get; set; } = true;

    /// <summary>Seconds to wait after a saved online result before submitting (results of one match are batched). 0 = off (only a manual or future periodic send).</summary>
    public double SubmitAfterResultSeconds { get; set; } = 15;

    /// <summary>A card is included in the snapshot once it has at least this many matches on any board.</summary>
    public int SubmitMinMatches { get; set; } = 1;

    /// <summary>The STUN host the cabs get: <see cref="StunHost"/>, else the MatchUrl's host; "" for none.</summary>
    public string EffectiveStunHost()
    {
        var h = (StunHost ?? "").Trim();
        if (h.Equals("off", StringComparison.OrdinalIgnoreCase) || h.Equals("none", StringComparison.OrdinalIgnoreCase)) return "";
        if (h.Length > 0) return h;
        if (string.IsNullOrWhiteSpace(MatchUrl)) return "";
        return Uri.TryCreate(MatchUrl.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            && u.Host.Length > 0 ? u.Host : "";
    }

    public string EffectiveTagUrl()
    {
        if (!string.IsNullOrWhiteSpace(TagUrl)) return TagUrl.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(MatchUrl)) return "";
        var u = MatchUrl.TrimEnd('/');
        return u.EndsWith("/match", StringComparison.OrdinalIgnoreCase) ? u[..^"/match".Length] + "/tag" : "";
    }
}

/// <summary>
/// Values sent in LoadGameData / LoadClassMatch / LoadBlackList. The defaults are neutral placeholders: the values the
/// cab needs for full play are to be confirmed from captures (docs/spec/GAME-PROTOCOL.md §4).
/// </summary>
public sealed class GameDataConfig
{
    public uint LoadGameDataVersion { get; set; } = 1;
    public uint TrainingTimeLimitMinutes { get; set; } = 60;
    public List<uint> ReleaseMobileSuitIds { get; set; } = new();
    public List<uint> NewMobileSuitIds { get; set; } = new();
    public List<uint> UpdatedMobileSuitIds { get; set; } = new();
    public List<uint> MobileSuitBlocklist { get; set; } = new();
    public uint InitialClassRate { get; set; } = 1500;
    public string SpotTitle { get; set; } = "";
    public string SpotText { get; set; } = "";
    public uint BlacklistThresholdRtt { get; set; } = 0;
    public uint BlacklistMax { get; set; } = 0;
    /// <summary>
    /// Path to <c>gamedata-defaults.json</c> (suit lists, rates, thresholds). Empty: <c>data/gamedata-defaults.json</c>
    /// next to the program. This file is not in the repository (docs/EVENT-MODE.md).
    /// </summary>
    public string TablesPath { get; set; } = "";

    /// <summary>
    /// [2026-11-24] RegisterPcb reply at cab boot, matching the previous card server's reply (observed on the wire and in
    /// its shipped settings): ask the cab to clear its SRAM, no maintenance before 2033, IPv4 networking. Set
    /// <c>sramClear</c> to false to keep the cab's SRAM between boots (what builds before 2026-11-24 sent).
    /// </summary>
    public bool SramClear { get; set; } = true;
    /// <summary>Unix seconds of the next maintenance window the cab is told about (start / end).</summary>
    public ulong NextMaintenanceStartAt { get; set; } = 2_005_364_002;
    public ulong NextMaintenanceEndAt { get; set; } = 2_005_364_004;
    /// <summary>The cab's IPv4 flag in RegisterPcb (the previous server always sent true).</summary>
    public bool Ipv4Flag { get; set; } = true;
}

public sealed class CardConfig
{
    public string DefaultPlayerName { get; set; } = "PILOT";
    /// <summary>Range for pilot ids of cards created here. Imported cards keep their pilot id. docs/spec/IDENTITY.md.</summary>
    public uint PilotIdMin { get; set; } = 2_000_000_000;
    public uint PilotIdMax { get; set; } = 2_147_483_647;
    /// <summary>How long a card stays "in use" after its last request, so two cabs can't load it at once.</summary>
    public int SessionMinutes { get; set; } = 30;
    /// <summary>Let an unknown card register (new players). Off: only imported/existing cards can play.</summary>
    public bool AllowRegistration { get; set; } = true;
    /// <summary>[2026-11-25 class-rank] Class promotion and demotion from class match results, judged by this server
    /// (Core/Cards/ClassProgression.cs). Off (default): classes stay as the cabs report them, as before. The Client's
    /// own setting (Settings, "Class promotion and demotion") overrides this.</summary>
    public bool ClassProgression { get; set; }
}

public sealed class LogConfig
{
    /// <summary>trace, debug, information, warning, error.</summary>
    public string Level { get; set; } = "information";
    /// <summary>Folder for JSON-lines logs (relative to the data dir). Empty: console only.</summary>
    public string Dir { get; set; } = "logs";
    public int RetainDays { get; set; } = 14;
}
