using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Matchmaking;
using Threshold = Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>Display-only badges. Never IPs, adapter names, SSIDs, MACs or exact ping.</summary>
public static class Badges
{
    public static string Connection(string? v) => v is "wired" or "wifi" ? v : "unknown";
    public static string Quality(string? v) => v is "stable" or "unstable" ? v : "unknown";
}

/// <summary>
/// The old per-card player-list hide file (data/playerlist-hidden.json) is retired: everyone shows on the list.
/// A leftover file is backed up as playerlist-hidden.json.bak and removed on first load, so a previously
/// hidden player becomes visible. <see cref="IsHidden"/> is always false; <see cref="Set"/> is ignored.
/// </summary>
public sealed class PlayerHideStore
{
    public const string FileName = "playerlist-hidden.json";
    private readonly string _file;

    /// <summary>Path of the backup written when a leftover file was retired; null if there was none.</summary>
    public string? BackupPath { get; private set; }

    public PlayerHideStore(string dataDir)
    {
        _file = Path.Combine(dataDir, FileName);
        Retire();
    }

    /// <summary>Always false. The hide switch is gone.</summary>
    public bool IsHidden(long cardId) => false;

    /// <summary>Ignored: nobody can hide from the player list.</summary>
    public void Set(long cardId, bool hidden) { }

    void Retire()
    {
        try
        {
            if (!File.Exists(_file)) return;
            var bak = _file + Exvs2.CardServer.Local.GameFiles.SidecarBackup.Suffix;
            File.Copy(_file, bak, overwrite: true);
            File.Delete(_file);
            BackupPath = bak;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// [2026-11-21 player region] Each card's own region tag (data/player-region.json, local card ids only): a code from
/// <see cref="RegionCodes"/>, <see cref="RegionCodes.None"/> (show no region), or <see cref="RegionCodes.Auto"/>.
/// Not in the file = Auto (detect from the Client's public IP on the matchmaker). Only the card's signed-in owner
/// changes it (see ClientParity).
/// </summary>
public sealed class PlayerRegionStore
{
    private readonly string _file;
    private readonly object _gate = new();
    public PlayerRegionStore(string dataDir) { _file = Path.Combine(dataDir, "player-region.json"); }

    private Dictionary<long, string> Load()
    {
        try
        {
            if (!File.Exists(_file)) return new();
            var raw = JsonSerializer.Deserialize<Dictionary<long, string>>(File.ReadAllText(_file)) ?? new();
            return raw.Select(kv => (kv.Key, V: RegionCodes.CleanPlayer(kv.Value))).Where(x => x.V.Length > 0).ToDictionary(x => x.Key, x => x.V);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) { return new(); }
    }

    /// <summary>"" = Auto (not set), <see cref="RegionCodes.Auto"/>, <see cref="RegionCodes.None"/>, or a code.</summary>
    public string Get(long cardId) { lock (_gate) return Load().TryGetValue(cardId, out var v) ? v : ""; }

    /// <summary>True when <paramref name="value"/> is a valid choice: "" / "auto", "none", or one of the codes.</summary>
    public static bool Valid(string? value) => string.IsNullOrWhiteSpace(value) || RegionCodes.CleanPlayer(value).Length > 0;

    public void Set(long cardId, string? value)
    {
        var v = RegionCodes.CleanPlayer(value);
        lock (_gate)
        {
            var d = Load();
            if (v.Length == 0) { if (!d.Remove(cardId)) return; }
            else if (d.TryGetValue(cardId, out var old) && old == v) return;
            else d[cardId] = v;
            var dir = Path.GetDirectoryName(_file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(d));
            File.Move(tmp, _file, true);
        }
    }
}

/// <summary>One public row. Only these fields ever leave the server. [2026-11-19] Grade / FavMsId / BadgeId: flair
/// numbers (0 = not reported), named on the page from the operator's labels file.</summary>
public sealed partial record PlayerRow(string? Name, string State, string? Mode, string Connection, string Quality, uint ClassId = 0,
    string ClientVersion = PlayerListClient.Unknown, string GameVersion = PlayerListClient.Unknown,
    uint Grade = 0, uint FavMsId = 0, uint BadgeId = 0, int Bars = 0, string Region = "",
    // [2026-11-21] the matchmaking server's region, shown separately as "via TWN" when it differs from Region
    string Via = "")
{
    /// <summary>[2026-12-20 VPN tag] The player's Client said their game traffic goes through a VPN. False when not said (older Clients).</summary>
    public bool Vpn { get; init; }

    /// <summary>[2026-11-22 profiles] Opaque profile key of a player who shares a profile (null = not sharing).</summary>
    public string? ProfileKey { get; init; }
}

/// <summary>
/// [2026-11-19] The public flair a card shows on the player list: default suit (first non-zero favorite slot), badge,
/// class and grade. Master ids only, never card / pilot ids, chip ids, access codes, serials, IPs or friend lists.
/// Out-of-range numbers become 0 (blank); grade is dropped without a class.
/// </summary>
public sealed record CardFlair(uint FavMsId, uint BadgeId, uint ClassId, uint Grade)
{
    public const uint MaxMsId = 999_999, MaxBadgeId = 65_535, MaxGrade = 10;
    public static readonly CardFlair None = new(0, 0, 0, 0);

    public static uint Ms(long v) => v is > 0 and <= MaxMsId ? (uint)v : 0;
    public static uint Badge(long v) => v is > 0 and <= MaxBadgeId ? (uint)v : 0;
    public static uint Class(long v) => v is > 0 and <= 4 ? (uint)v : 0;
    public static uint GradeOf(long v) => v is > 0 and <= MaxGrade ? (uint)v : 0;

    public CardFlair Clean()
    {
        var c = Class(ClassId);
        return new(Ms(FavMsId), Badge(BadgeId), c, c > 0 ? GradeOf(Grade) : 0);
    }

    /// <summary>[2026-12-13] Highest player level a list row carries (the Client shows the level picture for 1 to 1000).</summary>
    public const uint MaxLevel = 9999;
    public static uint LevelOf(long v) => v is > 0 and <= MaxLevel ? (uint)v : 0;

    /// <summary>[2026-12-13] What goes next to the flair on the player list: the card's player level (0 = not known; whether another
    /// player may see it is the caller's call: the game's own "Show player level" card setting) and the card's other class board
    /// (solo or team, whichever <see cref="ClassId"/> is not), so a matchmaker that shows the class of the mode being searched can pair
    /// it with the right grade (0 = none).</summary>
    public sealed record More(uint Level, uint AltClassId, uint AltGrade)
    {
        public static readonly More None = new(0, 0, 0);
    }

    private static bool Better((uint Cls, uint Grade) a, (uint Cls, uint Grade) b) =>
        a.Cls != b.Cls ? a.Cls > b.Cls : a.Grade != 0 && (b.Grade == 0 || a.Grade < b.Grade);

    /// <summary>
    /// From the stored card: the first favorite slot (save order) with a non-zero suit, NOT LoadCard's
    /// mst_mobile_suit_id (the Triad CPU partner); User.BadgeId; the player level; and the better of the solo and team class boards
    /// (higher class, then better grade; solo on a tie).
    /// [2026-12-13] The grade is the one the leaderboards show (<see cref="Core.Cards.ClassRank.Shown"/>): the cabs never store a grade
    /// on the card (they report 0), so without <paramref name="grades"/> (the LoadClassMatch bands this Client sends the cabs) a
    /// grade could only ever read 0.
    /// </summary>
    public static CardFlair From(Core.Cards.CardRecord? c, IEnumerable<Threshold>? grades = null) => FromWithMore(c, grades).Flair;

    /// <summary><see cref="From"/> plus <see cref="More"/> from the same read of the card.</summary>
    public static (CardFlair Flair, More More) FromWithMore(Core.Cards.CardRecord? c, IEnumerable<Threshold>? grades = null)
    {
        if (c is null) return (None, More.None);
        try
        {
            uint fav = 0;
            foreach (var f in c.User.FavoriteMobileSuits) if (f.MstMobileSuitId != 0) { fav = f.MstMobileSuitId; break; }
            var p = c.Profile;
            var table = grades as IReadOnlyList<Threshold> ?? grades?.ToList();
            (uint Cls, uint Grade) Board(uint cls, uint stored, bool team, float rate) =>
                Class(cls) is var k && k > 0 ? (k, GradeOf(Core.Cards.ClassRank.Shown(stored, table, team, k, rate))) : (0, 0);
            var solo = Board(p.ClassIdSolo, p.GradeSolo, false, p.RateSolo);
            var team = Board(p.ClassIdTeam, p.GradeTeam, true, p.RateTeam);
            var (main, alt) = Better(team, solo) ? (team, solo) : (solo, team);
            return (new CardFlair(fav, c.User.BadgeId, main.Cls, main.Grade).Clean(), new More(LevelOf(p.PlayerLevelId), alt.Cls, alt.Cls > 0 ? alt.Grade : 0));
        }
        catch (Exception ex) when (ex is NullReferenceException or InvalidOperationException) { return (None, More.None); }
    }
}

/// <summary>
/// [2026-11-19] Operator-editable names for the flair numbers: data/playerlist-labels.json,
/// {"suits":{"1234":"name"},"badges":{"12":"name"}}. Created empty (text only, no art, no game names shipped).
/// Unknown ids show as "MS #id" / "Badge #id" on the page.
/// </summary>
public static class FlairLabels
{
    public const string FileName = "playerlist-labels.json";
    public const int MaxEntries = 5000, MaxLabel = 40;
    private const string Template = "{\n  \"_about\": \"Your own names for the player list's favorite suit and badge numbers. Text only. Add entries like \\\"1234\\\": \\\"My name for it\\\". Unknown numbers show as MS #id / Badge #id / BGM #id.\",\n  \"suits\": {},\n  \"badges\": {},\n  \"bgm\": {},\n  \"titles\": {},\n  \"gauges\": {},\n  \"stickers\": {},\n  \"navis\": {}\n}\n";

    /// <param name="Bgm">[2026-11-19] Names for BGM numbers, used by the card editor ("BGM #id" when missing).</param>
    public sealed record Labels(IReadOnlyDictionary<string, string> Suits, IReadOnlyDictionary<string, string> Badges, IReadOnlyDictionary<string, string>? Bgm = null)
    {
        public IReadOnlyDictionary<string, string> Bgm { get; init; } = Bgm ?? new Dictionary<string, string>();
        /// <summary>[2026-11-19] Card editor: names for title, gauge design, sticker background/effect and navigator numbers.
        /// When a list has entries, the editor only offers (and accepts) those numbers plus the card's current one.</summary>
        public IReadOnlyDictionary<string, string> Titles { get; init; } = new Dictionary<string, string>();
        public IReadOnlyDictionary<string, string> Gauges { get; init; } = new Dictionary<string, string>();
        public IReadOnlyDictionary<string, string> Stickers { get; init; } = new Dictionary<string, string>();
        public IReadOnlyDictionary<string, string> Navis { get; init; } = new Dictionary<string, string>();
    }
    public static readonly Labels Empty = new(new Dictionary<string, string>(), new Dictionary<string, string>(), new Dictionary<string, string>());

    /// <summary>Reads (and on first use creates the empty template of) the labels file. Bad entries are skipped.</summary>
    public static Labels Load(string dataDir)
    {
        var file = Path.Combine(dataDir, FileName);
        try
        {
            if (!File.Exists(file)) { Directory.CreateDirectory(dataDir); File.WriteAllText(file, Template); return Empty; }
            var info = new FileInfo(file);
            if (info.Length > 1024 * 1024) return Empty;
            // [2026-12-06 perf] Kept until the file changes (time or size): the Current room, player list, card editor and
            // match history ask for it on every refresh, and a filled-in file (up to 5000 names a list) was parsed each time.
            var stamp = (info.LastWriteTimeUtc.Ticks, info.Length);
            if (Volatile.Read(ref _cache) is { } c && c.File == file && c.Stamp == stamp) return c.Labels;
            var labels = Parse(File.ReadAllText(file));
            Volatile.Write(ref _cache, new Cached(file, stamp, labels));
            return labels;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Empty; }
    }

    private sealed record Cached(string File, (long Ticks, long Length) Stamp, Labels Labels);
    private static Cached? _cache;   // one reference: swapped whole, never read half-written

    public static Labels Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        try
        {
            var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
            if (root is null) return Empty;
            return new Labels(Map(root["suits"]), Map(root["badges"]), Map(root["bgm"]))
            {
                Titles = Map(root["titles"]), Gauges = Map(root["gauges"]), Stickers = Map(root["stickers"]), Navis = Map(root["navis"]),
            };
        }
        catch (JsonException) { return Empty; }
    }

    private static Dictionary<string, string> Map(JsonNode? n)
    {
        var d = new Dictionary<string, string>();
        if (n is not JsonObject o) return d;
        foreach (var kv in o)
        {
            if (d.Count >= MaxEntries) break;
            if (!uint.TryParse(kv.Key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id == 0) continue;
            if (kv.Value is not JsonValue v || !v.TryGetValue<string>(out var s)) continue;
            var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (t.Length == 0) continue;
            d[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = t.Length > MaxLabel ? t[..MaxLabel] : t;
        }
        return d;
    }
}

/// <summary>Cards that were put in at this Client's cabs (LoadCard), until they go idle.</summary>
public sealed class LocalPlayers
{
    public static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<long, DateTimeOffset> _seen = new();
    private readonly Func<DateTimeOffset> _now;
    public LocalPlayers(Func<DateTimeOffset>? now = null) { _now = now ?? (() => DateTimeOffset.UtcNow); }

    public void Seen(long cardId) => _seen[cardId] = _now();

    /// <summary>[2026-11-21] The card is no longer in (cab closed or crashed): stop presence immediately, don't wait 10 minutes.</summary>
    public bool Drop(long cardId) => _seen.TryRemove(cardId, out _) | _done.TryRemove(cardId, out _);

    // [2026-11-20 status] online matches finished per card (in memory only)
    private readonly ConcurrentDictionary<long, int> _done = new();
    public void MatchDone(long cardId) { _done.AddOrUpdate(cardId, 1, (_, n) => n + 1); Seen(cardId); }
    public int MatchesDone(long cardId) => _done.TryGetValue(cardId, out var n) ? n : 0;

    public IReadOnlyList<long> Active()
    {
        var cut = _now() - IdleAfter;
        foreach (var kv in _seen) if (kv.Value < cut) _seen.TryRemove(kv.Key, out _);
        return _seen.Where(kv => kv.Value >= cut).OrderByDescending(kv => kv.Value).Select(kv => kv.Key).ToList();
    }
}

/// <summary>ClientVersion / GameVersion / Grade / FavMsId / BadgeId are optional: matchmakers from before 2026-11-19 ignore them.</summary>
public sealed record PresenceReport(uint PilotId, string Name, bool Hidden, string Connection, string Quality, uint ClassId = 0,
    string? ClientVersion = null, string? GameVersion = null, uint Grade = 0, uint FavMsId = 0, uint BadgeId = 0,
    string? ConnFilter = null, string? ProbeSession = null, int MinBars = 0, bool NoWiden = false,
    // [2026-11-20 player region] the player's own pick ("" = not set, "NONE", or a code) and "same region only"
    string? Region = null, bool SameRegion = false,
    // [2026-11-20 status] online results saved for this card since the Client started (goes up when a match ends)
    int MatchesDone = 0,
    // [2026-11-22] "Wired only, no Wi-Fi ever": with ConnFilter wired-only, never widen it (older matchmakers ignore it)
    bool StrictWired = false)
{
    public int MaxP2PPingMs { get; init; }
    public string AvoidLagPairs { get; init; } = "on";
    /// <summary>[2026-12-20 VPN tag] This PC's game traffic goes out through a VPN (only a yes / no; older matchmakers ignore it).</summary>
    public bool Vpn { get; init; }
    /// <summary>[2026-12-20 VPN filter] "Exclude VPN users": don't match with players on a VPN, however long the search takes.</summary>
    public bool ExcludeVpn { get; init; }

    /// <summary>[2026-11-22 profiles] Always true from this build (every profile is shared since 2026-12-08); null = don't say: an older build.</summary>
    public bool? ShareProfile { get; init; }
    /// <summary>[2026-12-13] The card's player level (0 = not known or hidden by the card's "Show player level" setting). Older matchmakers ignore it.</summary>
    public uint Level { get; init; }
    /// <summary>[2026-12-13] The card's other class board (see <see cref="CardFlair.AltClassId"/>), sent so a matchmaker can show the grade that goes with the mode being searched. Older matchmakers ignore it.</summary>
    public uint AltClassId { get; init; }
    public uint AltGrade { get; init; }
    /// <summary>[2026-11-22 profiles] <see cref="ProfileWire.Summary"/>; sent whenever this Client has a summary for the card.</summary>
    public object? Profile { get; init; }
    /// <summary>[2026-12-02 version compatibility] The hook build in this Client's game folders: version text, netcode protocol window
    /// (0 = unknown) and the DLL hashes. Older matchmakers ignore them; a matchmaker with hook compatibility on pairs only compatible players.</summary>
    public string? HookVersion { get; init; }
    public int NetProto { get; init; }
    public int NetProtoMin { get; init; }
    public int NetProtoMax { get; init; }
    public string? HookSha256 { get; init; }
    /// <summary>[2026-12-05] Whether this PC's router opened the cabs' game ports (null = not reported: setting off, no cab running, or an older Client).
    /// State words and port numbers only, never an address. A matchmaker can use it to tell a reachable cab from one behind a port-remapping router.</summary>
    public PortMapReport? PortMap { get; init; }
    /// <summary>[2026-12-05 hook lock] SHA-256 of the hook DLL at the cab this card is in (null when not known). A matchmaker with the
    /// hook lock on pairs only players with the same key; older matchmakers ignore it.</summary>
    public string? HookKey { get; init; }
    /// <summary>[2026-12-05 hook lock] SHA-256 of bngrw.dll (card reader) and lmgrw.dll (LM library) at this card's cab.
    /// Hash only; older matchmakers ignore them. Used to compare custom card-reader builds (some add a dev menu) after a disputed match.</summary>
    public string? CardDllKey { get; init; }
    public string? LmDllKey { get; init; }
    /// <summary>Netcode settings fingerprint (<see cref="GameFiles.NetcodeFingerprint"/>) of the cab this card is in: one value, never a list.
    /// Older matchmakers ignore it; a matchmaker can pair only players whose fingerprints match.</summary>
    public string? NetcodeProfile { get; init; }
    /// <summary>[2026-12-06 netcode active] SHA-256 of the game exe at this card's cab (hash only), whether it is the original (or a test
    /// override), and whether the cab's hook reported its netcode on at boot (null = not known, e.g. an older hook). A matchmaker can
    /// refuse to queue a card whose <see cref="ExeOk"/> or <see cref="NetActive"/> is false; older matchmakers ignore all three.</summary>
    public string? ExeKey { get; init; }
    public bool? ExeOk { get; init; }
    public bool? NetActive { get; init; }
    /// <summary>[2026-12-10 file checks] Whether this card's cab passes the hook DLL check (<see cref="HookOk"/>) and the bngrw.dll check
    /// (<see cref="ReaderOk"/>), the same way <see cref="ExeOk"/> says it for the game exe (null = not known). Flags only, never a hash or
    /// path. A matchmaker can refuse to queue a card where either is false; older matchmakers ignore both.</summary>
    public bool? HookOk { get; init; }
    public bool? ReaderOk { get; init; }
    /// <summary>[2026-12-08 presence] What this card's cab is doing when it isn't searching or in a match: "menu", "offline",
    /// "practice" or "training" (null = not known). Older matchmakers ignore it. A matchmaker that only keeps the first three
    /// words drops "training"; this Client still shows Training for its own cards.</summary>
    public string? Activity { get; init; }
    /// <summary>[2026-12-08 presence] Seconds since <see cref="Activity"/> started.</summary>
    public int? ActivityAgeSeconds { get; init; }
    /// <summary>[2026-12-20 standing player list tags] Whether this PC has a working (global) IPv6 address: true = yes, false = no.
    /// Null = not known (the check couldn't run, or an older Client): the matchmaker then shows no "No IPv6" tag.</summary>
    public bool? Ipv6 { get; init; }
    /// <summary>[2026-12-20 standing player list tags] The router port mapper's standing result: "open", "closed" (the router didn't open
    /// the game port) or "changed" (it opened it on another port number). Null = not known. Older matchmakers ignore it.</summary>
    public string? PortStatus { get; init; }
}

/// <summary>
/// [2026-12-08 presence] Per card, the last thing its cab did that the card server saw: a new credit ("card_in", the cab is at the
/// mode select) or a saved result. Turned into one activity word for presence: "menu" after a new credit or an online match,
/// "practice" after a practice round (the game's practice while it waits for an online match), "training" after a training
/// result, "offline" after another offline mode (CPU, local versus, stage, tournament). In memory only; words, never ids.
/// </summary>
public sealed class CardActivityLog
{
    public const string Menu = "menu", Offline = "offline", Practice = "practice", Training = "training";
    private readonly ConcurrentDictionary<long, (string Word, DateTimeOffset At)> _last = new();
    private readonly Func<DateTimeOffset> _now;
    public CardActivityLog(Func<DateTimeOffset>? now = null) { _now = now ?? (() => DateTimeOffset.UtcNow); }

    /// <summary>The word for a GameService card activity kind (null = no change).</summary>
    public static string? WordOf(string? kind) => kind switch
    {
        "card_in" or "vsm-on" => Menu,
        "practice" => Practice,
        "vst" => Training,
        "vsm" or "vsc" or "vsm-to" or "stage" => Offline,
        _ => null,
    };

    public void Note(long cardId, string kind)
    {
        if (WordOf(kind) is { } w) _last[cardId] = (w, _now());
    }

    /// <summary>Only the known words go out on the wire; anything else is "not known" (null).</summary>
    public static string? Clean(string? word) => word is Menu or Offline or Practice or Training ? word : null;

    public void Forget(long cardId) => _last.TryRemove(cardId, out _);

    /// <summary>(word, age in seconds) or (null, null). Older than an hour = not known.</summary>
    public (string? Word, int? AgeSeconds) Of(long cardId)
    {
        if (!_last.TryGetValue(cardId, out var v)) return (null, null);
        var age = (_now() - v.At).TotalSeconds;
        if (age is < 0 or > 3600) return (null, null);
        return (v.Word, (int)Math.Round(age));
    }
}

/// <summary>[2026-12-05] Router port mapping result sent with presence. <see cref="State"/> is "mapped", "partial", "failed",
/// "shared" (the router's public address is shared) or "working"; <see cref="Via"/> is "UPnP", "PCP" or "NAT-PMP" (null when none worked).</summary>
public sealed record PortMapReport(string State, string? Via, IReadOnlyList<PortMapReportPort> Ports);

/// <summary>One cab's game UDP port (<see cref="Port"/> = 48000 + seat) and the router port it was opened on (0 = not open).</summary>
public sealed record PortMapReportPort(int Port, int ExternalPort, bool Mapped);

/// <summary>[2026-12-02] A matchmaker's answer about this card's hook: "ok", "update_required" (hook too old for this server),
/// "server_not_ready" (the server doesn't take this hook's protocol yet) or "unverified". Words and numbers only.</summary>
public sealed record HookCompatReply(string State, string Message, int Proto, int ServerMin, int ServerMax)
{
    public bool UpdateRequired => State == "update_required";
    public bool Blocks => State is "update_required" or "server_not_ready";
}

/// <summary>[2026-11-20] The matchmaker's connection-filter answer to a presence report (absent on older matchmakers or
/// with the filter off). No addresses: a UDP port, a session token, and words.</summary>
public sealed record ConnReply(bool Enabled, int ProbePort, string? ProbeSession, int IntervalMs, string Reported, string Effective, string Pref, string Probe,
    double JitterMs, double SpikeMs, double LossPercent, int Samples, double WidenAfterSeconds)
{
    public P2PPingCapability? P2PPing { get; init; }
    /// <summary>[2026-11-20 quality] The matchmaker answered and doesn't use connection filters (or is too old to say).</summary>
    public static readonly ConnReply NoFilters = new(false, 0, null, 0, "unknown", "unknown", ConnFilters.Anyone, "none", 0, 0, 0, 0, 0);
    /// <summary>Median RTT to the matchmaker (0 = not measured).</summary>
    public double RttMs { get; init; }
    /// <summary>1–5 connection bars from the matchmaker's probes, 0 = not measured yet.</summary>
    public int Bars { get; init; }
    public int MinBars { get; init; }
    public bool NoWiden { get; init; }
    /// <summary>The server honors players' minimum bars.</summary>
    public bool BarsFilter { get; init; }
    /// <summary>[2026-11-20 player region] The server honors "same region only".</summary>
    public bool RegionFilter { get; init; }
    /// <summary>[2026-11-20 player region] The region the server matches this player as ("" = none / unknown).</summary>
    public string Region { get; init; } = "";
    /// <summary>[2026-11-21 player region] The player's shown region from the matchmaker (pick or Auto-detected).
    /// Never the server's region, never an IP. Empty on older matchmakers.</summary>
    public string PlayerRegion { get; init; } = "";
    /// <summary>[2026-11-20 player region] The server applies this player's "same region only" (after widening rules).</summary>
    public bool SameRegion { get; init; }
    public double[] WidenSteps { get; init; } = Array.Empty<double>();
    public bool AllowNeverWiden { get; init; }
    /// <summary>[2026-11-22] The server honors "Wired only, no Wi-Fi ever" (absent on older matchmakers).</summary>
    public bool StrictWired { get; init; }
    /// <summary>Only while searching: seconds waited, widening level reached, steps, next step (null = none left).</summary>
    public ConnSearch? Search { get; init; }
    /// <summary>[2026-12-02] The server's hook-compatibility verdict for this card (null = the server doesn't check, or is too old to say).</summary>
    public HookCompatReply? HookCompat { get; init; }
    /// <summary>[2026-12-10 bars] The server measures bars for this card even though its connection filter is off (a probe session was given).</summary>
    public bool BarsMeasured { get; init; }
    /// <summary>[2026-12-10 team-up status] One of <see cref="TeamUpWire.States"/> while this card waits for its tag-team partner, else null.</summary>
    public string? TeamUp { get; init; }
    /// <summary>[2026-12-10] Set when the matchmaker asks for an update: <see cref="TeamUpWire.ReasonRelayUnsupported"/> or "update".</summary>
    public string? UpdateNeeded { get; init; }
    /// <summary>[2026-12-14] <see cref="TeamUpWire.KeptApartNetcode"/> when the matchmaker says it keeps this card apart from some players because their netcode settings differ (optional, no matchmaker sends it yet).</summary>
    public string? KeptApart { get; init; }
    /// <summary>[2026-12-10 room outcome] The searching card's own queue count: compatible humans waiting, out of the humans a room needs
    /// (null = not searching, or the server doesn't say).</summary>
    public (int Humans, int Needed)? Queue { get; init; }
    /// <summary>[2026-12-10 room outcome] This card's last room and why it ended: played / failed / noshow / drop (null = unknown).</summary>
    public (uint RoomId, string Reason)? LastRoom { get; init; }
}

public sealed record ConnSearch(double WaitedSeconds, int Level, int Steps, double? NextStepSeconds);

/// <summary>[2026-11-20 quality] A card's connection choices: wired filter, minimum bars (0 = any, 3, 4, 5), never widen.</summary>
/// <remarks>[2026-11-20 player region] <paramref name="SameRegion"/>: only players of my region (theirs = None / unknown
/// counts as any).</remarks>
/// <remarks>[2026-11-22] <paramref name="StrictWired"/>: Wired only that never widens (only kept with Filter = wired-only).</remarks>
public sealed record ConnPrefs(string Filter, int MinBars, bool NoWiden, bool SameRegion = false, bool StrictWired = false, bool ExcludeVpn = false)
{
    public string AvoidLagPairs { get; init; } = "on";
    public static readonly ConnPrefs Default = new(ConnFilters.Anyone, 0, false);
    public static int CleanBars(int? v) => v is 3 or 4 or 5 ? v.Value : 0;
    public bool IsDefault => Filter == ConnFilters.Anyone && MinBars == 0 && !NoWiden && !SameRegion && !StrictWired && !ExcludeVpn;
}

/// <summary>[2026-11-20] Connection filter per card. [2026-11-22] Three choices in the UI: Anyone ("anyone"), Wired first
/// ("wired-only", widens to Wi-Fi as the server's widening steps pass) and Wired only, no Wi-Fi ever ("wired-only" +
/// StrictWired). The old "wired-or-unknown" is read and sent as "wired-only" (Wired first): the same "no Wi-Fi at first,
/// widens later" intent, and the matchmaker protocol is unchanged.</summary>
public static class ConnFilters
{
    public const string Anyone = "anyone", WiredOrUnknown = "wired-or-unknown", WiredOnly = "wired-only";
    public static string Clean(string? v) => (v ?? "").Trim().ToLowerInvariant() switch
    {
        WiredOrUnknown => WiredOnly,
        WiredOnly => WiredOnly,
        _ => Anyone,
    };
    public static bool Valid(string? v) => v is Anyone or WiredOrUnknown or WiredOnly;
}

/// <summary>[2026-11-20] Each card's connection filter (data/connection-filter.json, local card ids only). Only the card's
/// signed-in owner changes it (see ClientParity). [2026-11-20 quality] Values are {"filter","minBars","noWiden"}; the
/// older plain string value ("wired-only") is still read.</summary>
public sealed class ConnFilterStore
{
    private readonly string _file;
    private readonly object _gate = new();
    public ConnFilterStore(string dataDir) { _file = Path.Combine(dataDir, "connection-filter.json"); }

    private sealed class Entry { public string? Filter { get; set; } public int MinBars { get; set; } public bool NoWiden { get; set; } public bool SameRegion { get; set; } public bool StrictWired { get; set; } public string? AvoidLagPairs { get; set; } public bool ExcludeVpn { get; set; } }

    private Dictionary<long, ConnPrefs> Load()
    {
        var d = new Dictionary<long, ConnPrefs>();
        try
        {
            if (!File.Exists(_file)) return d;
            var raw = JsonSerializer.Deserialize<Dictionary<long, JsonElement>>(File.ReadAllText(_file)) ?? new();
            foreach (var (id, v) in raw)
            {
                if (v.ValueKind == JsonValueKind.String) d[id] = new ConnPrefs(ConnFilters.Clean(v.GetString()), 0, false);
                else if (v.ValueKind == JsonValueKind.Object)
                {
                    var e = v.Deserialize<Entry>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    if (e is not null) d[id] = new ConnPrefs(ConnFilters.Clean(e.Filter), ConnPrefs.CleanBars(e.MinBars), e.NoWiden, e.SameRegion,
                        e.StrictWired && (e.Filter ?? "").Trim().ToLowerInvariant() == ConnFilters.WiredOnly, e.ExcludeVpn)   // strict only ever went with wired-only
                        { AvoidLagPairs = LagAvoidCapability.ValidChoice(e.AvoidLagPairs) ? e.AvoidLagPairs! : "on" };
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) { }
        return d;
    }

    public string Get(long cardId) => Prefs(cardId).Filter;

    public ConnPrefs Prefs(long cardId) { lock (_gate) return Load().TryGetValue(cardId, out var v) ? v : ConnPrefs.Default; }

    public bool AnyStrict(IEnumerable<long> cardIds) { lock (_gate) { var d = Load(); return cardIds.Any(id => d.TryGetValue(id, out var v) && !v.IsDefault); } }

    public void Set(long cardId, string filter) => Set(cardId, Prefs(cardId) with { Filter = ConnFilters.Clean(filter) });

    public void Set(long cardId, ConnPrefs prefs)
    {
        var clean = ConnFilters.Clean(prefs.Filter);
        prefs = prefs with { Filter = clean, MinBars = ConnPrefs.CleanBars(prefs.MinBars),
            StrictWired = prefs.StrictWired && clean == ConnFilters.WiredOnly,
            AvoidLagPairs = LagAvoidCapability.ValidChoice(prefs.AvoidLagPairs) ? prefs.AvoidLagPairs : "on" };
        lock (_gate)
        {
            var d = Load();
            if (prefs.IsDefault && prefs.AvoidLagPairs == "on") { if (!d.Remove(cardId)) return; }
            else if (d.TryGetValue(cardId, out var old) && old == prefs) return;
            else d[cardId] = prefs;
            var dir = Path.GetDirectoryName(_file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(d.ToDictionary(kv => kv.Key,
                kv => new Entry { Filter = kv.Value.Filter, MinBars = kv.Value.MinBars, NoWiden = kv.Value.NoWiden, SameRegion = kv.Value.SameRegion, StrictWired = kv.Value.StrictWired, AvoidLagPairs = kv.Value.AvoidLagPairs, ExcludeVpn = kv.Value.ExcludeVpn }),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            File.Move(tmp, _file, true);
        }
    }
}
/// <param name="Region">[2026-11-20] The server's region tag (docs/REGIONS.md), "" when it has none.</param>
public sealed record RemotePlayers(string State, string Message, IReadOnlyList<PlayerRow> Players, bool Truncated = false, string Region = "")
{
    /// <summary>[2026-12-08 presence] Today's public custom rooms this server keeps (empty: none, or an older matchmaker).</summary>
    public IReadOnlyList<PlayerRoom> PublicRooms { get; init; } = Array.Empty<PlayerRoom>();
    /// <summary>[2026-12-08 presence] The server's own counts of players in custom rooms / at the main menu (null: an older server).</summary>
    public int? InCustom { get; init; }
    public int? AtMenu { get; init; }
    /// <summary>[2026-12-08 private rooms] Today's private custom rooms, redacted (room id to ask for the code against, name if set,
    /// counts, mode, class range, open). Empty: none, or an older matchmaker that doesn't list them.</summary>
    public IReadOnlyList<PlayerRoom> PrivateRooms { get; init; } = Array.Empty<PlayerRoom>();
    /// <summary>[2026-12-10 bars] The server's own "barsMeasured": true = it measures connection bars for its players,
    /// false = it doesn't. Null: an older server that doesn't say (the master list's connection-filter info is the fallback).</summary>
    public bool? BarsMeasured { get; init; }
}

/// <summary>
/// [2026-12-08 presence] A custom room as the matchmaker's public player list shows it. A public room has its name, id (to join it
/// from the player list), mode, size and the server that keeps it; a private room is the kind only. Never a room code.
/// </summary>
public sealed record PlayerRoom(string Kind, long? Id = null, string? Name = null, string? Mode = null, int? Members = null, int? Limit = null,
    string? Home = null, uint? ClassMin = null, uint? ClassMax = null, bool? Open = null)
{
    public const string Public = "public", Private = "private";
    public bool IsPublic => Kind == Public && Id is > 0;

    /// <summary>Only the known fields, cleaned. Null when the node isn't a room.</summary>
    public static PlayerRoom? Clean(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var kind = (o["kind"] as JsonValue)?.TryGetValue<string>(out var k) == true ? k : null;
        if (kind == Private) return new PlayerRoom(Private);
        if (kind != Public) return null;
        long? id = o["id"] is JsonValue iv && iv.TryGetValue<long>(out var l) && l is > 0 and <= int.MaxValue ? l : null;
        if (id is null) return new PlayerRoom(Private);   // a public room without an id can't be joined: shown like a private one
        static string? S(JsonNode? x, int max)
        {
            var v = (x as JsonValue)?.TryGetValue<string>(out var t) == true ? t : null;
            if (string.IsNullOrWhiteSpace(v)) return null;
            v = new string(v.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (v.Length > max) v = v[..max];
            return v.Length == 0 || Presence.PresenceText.LooksPrivate(v) ? null : v;
        }
        static int? I(JsonNode? x, int max) => x is JsonValue v && v.TryGetValue<int>(out var i) && i >= 0 && i <= max ? i : null;
        var mode = S(o["mode"], 8) is { } m && m is "solo" or "team" or "mix" ? m : null;
        uint? cls(JsonNode? x) => x is JsonValue v && v.TryGetValue<uint>(out var c) && c is >= 1 and <= 4 ? c : null;
        return new PlayerRoom(Public, id, S(o["name"], 36), mode, I(o["members"], 999), I(o["limit"], 999), S(o["home"], 40),
            cls(o["classMin"]), cls(o["classMax"]), o["open"] is JsonValue ov && ov.TryGetValue<bool>(out var op) ? op : null);
    }

    /// <summary>[2026-12-08 private rooms] A redacted private room (newer matchmakers: the "privateRoom" field on a player row and
    /// the "privateRooms" list): kind private plus the room id (a handle, not the code), name if the host set one, counts, mode,
    /// class range, open. Null when it isn't a private room or has no id (nothing to open a code prompt for).</summary>
    public static PlayerRoom? CleanLocked(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var kind = (o["kind"] as JsonValue)?.TryGetValue<string>(out var k) == true ? k : null;
        if (kind != Private) return null;
        long? id = o["id"] is JsonValue iv && iv.TryGetValue<long>(out var l) && l is > 0 and <= int.MaxValue ? l : null;
        if (id is null) return null;
        // reuse the public-room cleaning (same fields) on a copy whose kind says public, then mark it private again
        var copy = o.DeepClone().AsObject();
        copy["kind"] = Public;
        var pub = Clean(copy);
        return pub is null ? null : pub with { Kind = Private };
    }
}

/// <summary>
/// Talks to the matchmaker's player list (exvs2-matchmaking ONLINE_MATCHMAKING.md "Public player list"):
/// POST {base}/tag/presence with X-Tag-Secret, and GET {base}/players. Base = matchUrl without "/match". 3 s timeout,
/// 256 KiB cap, no redirects. The tag secret is never logged; replies are re-filtered to the public fields.
/// </summary>
public sealed class PlayerListClient
{
    public const int MaxRows = 200;
    public const string Unknown = "unknown";
    private readonly HttpClient _http;
    /// <summary>[2026-12-07] Keeps a cab that is waiting in practice between two searches showing as searching, not idle.</summary>
    private readonly SearchHold _hold = new();

    public PlayerListClient(HttpMessageHandler? handler = null)
    {
        // [2026-12-08, from #15] requests marked as public discovered reads connect only to a checked public IP
        _http = new HttpClient(Core.Matchmaking.PilotProofSigner.Wrap(handler ?? Core.Matchmaking.MmHttp.Signed(new Core.Matchmaking.PublicReadRouter(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }), 256 * 1024))) { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = 256 * 1024 };
        _http.DefaultRequestHeaders.UserAgent.TryParseAdd(Core.BuildInfo.UserAgent);
    }

    public static string? BaseUrl(string? matchUrl)
    {
        var status = Net.MatchmakerProbe.StatusUrl(matchUrl);
        return status?[..^"/status".Length];
    }

    /// <summary>
    /// [2026-12-02 allowed-hooks list] GET {base}/match/hooks/allowed and its .sig from the matchmaker the Client is on. The bytes are only
    /// handed on to <see cref="Update.AllowedHooksStore.Apply"/>, which checks the signature with the keys built into this program;
    /// a matchmaker can't vouch for itself. Null = the server has none (404 / too old) or couldn't be reached.
    /// </summary>
    public async Task<(byte[] Json, string Sig)?> FetchAllowedHooksAsync(string? matchUrl, CancellationToken ct)
    {
        var b = BaseUrl(matchUrl);
        if (b is null) return null;
        try
        {
            async Task<byte[]?> Get(string url, int max)
            {
                using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode) return null;
                await using var st = await resp.Content.ReadAsStreamAsync(ct);
                using var ms = new MemoryStream(); var buf = new byte[16384]; int n;
                while ((n = await st.ReadAsync(buf, ct)) > 0) { if (ms.Length + n > max) return null; ms.Write(buf, 0, n); }
                return ms.ToArray();
            }
            var json = await Get(b + "/match/hooks/allowed", Update.AllowedHooks.MaxBytes);
            var sig = json is null ? null : await Get(b + "/match/hooks/allowed.sig", 4096);
            return json is null || sig is null ? null : (json, System.Text.Encoding.UTF8.GetString(sig));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { return null; }
    }

    public async Task<bool> SendAsync(string matchUrl, string secret, PresenceReport r, CancellationToken ct) =>
        (await SendWithReplyAsync(matchUrl, secret, r, ct)).Ok;

    /// <summary>[2026-11-21] Drop this pilot from the matchmaker's player list immediately (server switch). Older
    /// matchmakers ignore or reject it; presence then expires on its TTL instead. The body never includes an IP.</summary>
    public async Task LeaveAsync(string matchUrl, string secret, uint pilotId, CancellationToken ct)
    {
        var b = BaseUrl(matchUrl);
        if (b is null || pilotId == 0 || string.IsNullOrWhiteSpace(secret)) return;
        using var req = new HttpRequestMessage(HttpMethod.Post, b + "/tag/presence")
        {
            Content = JsonContent.Create(new { pilotId, leave = true }),
        };
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
    }

    /// <summary>The "via TWN" label: the server's region when it is set and different from the player's badge.</summary>
    public static string ViaOf(string? playerRegion, string? serverRegion)
    {
        var via = RegionCodes.Clean(serverRegion);
        var shown = RegionCodes.Clean(playerRegion);
        return via.Length > 0 && !string.Equals(via, shown, StringComparison.OrdinalIgnoreCase) ? via : "";
    }

    /// <summary>[2026-11-20] Like <see cref="SendAsync"/>, plus the matchmaker's connection-filter reply when it sends one.</summary>
    public async Task<(bool Ok, ConnReply? Conn, bool TagRefused)> SendWithReplyAsync(string matchUrl, string secret, PresenceReport r, CancellationToken ct)
    {
        var b = BaseUrl(matchUrl);
        if (b is null || string.IsNullOrWhiteSpace(secret) || r.PilotId == 0) return (false, null, false);
        using var req = new HttpRequestMessage(HttpMethod.Post, b + "/tag/presence")
        {
            Content = JsonContent.Create(new
            {
                pilotId = r.PilotId, name = r.Name, hidden = r.Hidden, connection = Badges.Connection(r.Connection), quality = Badges.Quality(r.Quality),
                classId = r.Hidden ? 0 : CardFlair.Class(r.ClassId),
                clientVersion = Core.BuildInfo.CleanVersion(r.ClientVersion), gameVersion = Core.BuildInfo.CleanVersion(r.GameVersion),
                // [2026-11-19] flair: numbers only, none at all for a hidden player
                grade = r.Hidden || CardFlair.Class(r.ClassId) == 0 ? 0 : CardFlair.GradeOf(r.Grade),
                favMsId = r.Hidden ? 0 : CardFlair.Ms(r.FavMsId),
                badgeId = r.Hidden ? 0 : CardFlair.Badge(r.BadgeId),
                // [2026-12-13] player level, and the card's other class board with its grade; older matchmakers ignore all three
                level = r.Hidden ? 0 : CardFlair.LevelOf(r.Level),
                altClassId = r.Hidden ? 0 : CardFlair.Class(r.AltClassId),
                altGrade = r.Hidden || CardFlair.Class(r.AltClassId) == 0 ? 0 : CardFlair.GradeOf(r.AltGrade),
                // [2026-11-20] connection filter + the probe session the matchmaker gave us (older matchmakers ignore both)
                connFilter = ConnFilters.Clean(r.ConnFilter),
                probeSession = Net.LinkProbeClient.ValidSession(r.ProbeSession) ? r.ProbeSession : null,
                // [2026-11-20 quality] minimum bars (0 = any) and "never widen"; older matchmakers ignore both
                minBars = ConnPrefs.CleanBars(r.MinBars),
                maxP2pPingMs = P2PPingCapability.FromMinBars(r.MinBars),   // [2026-12-20] follows this card's minimum bars (for servers with the separate limit)
                avoidLagPairs = LagAvoidCapability.ValidChoice(r.AvoidLagPairs) ? r.AvoidLagPairs : "off",
                noWiden = r.NoWiden,
                strictWired = r.StrictWired && ConnFilters.Clean(r.ConnFilter) == ConnFilters.WiredOnly,
                // [2026-12-20 VPN tag / filter] older matchmakers ignore both
                vpn = r.Vpn,
                excludeVpn = r.ExcludeVpn,
                // [2026-11-21 player region] always sent so a change un-sets the previous pick: "auto" (default / not set),
                // "none", or a code; nothing for a hidden player. Older matchmakers ignore unknown values.
                region = r.Hidden ? "" : RegionCodes.CleanPlayer(r.Region) is var pr && pr == RegionCodes.None ? "none"
                    : RegionCodes.IsAuto(pr) ? "auto" : pr,
                regionFilter = r.SameRegion ? "same" : "any",
                // [2026-12-02 version compatibility] hook build + netcode protocol window; older matchmakers ignore them
                hookVersion = Core.BuildInfo.CleanVersion(r.HookVersion),
                netProto = Math.Clamp(r.NetProto, 0, 1000), netProtoMin = Math.Clamp(r.NetProtoMin, 0, 1000), netProtoMax = Math.Clamp(r.NetProtoMax, 0, 1000),
                hookSha256 = CleanHashes(r.HookSha256),
                // [2026-12-05 hook lock] the hook at this card's cab (one SHA-256); older matchmakers ignore it
                hookKey = CleanHashes(r.HookKey),
                cardDllKey = CleanHashes(r.CardDllKey),
                lmDllKey = CleanHashes(r.LmDllKey),
                netcodeProfile = CleanProfiles(r.NetcodeProfile),
                // [2026-12-06 netcode active] the cab's game exe (hash + verdict) and whether its netcode is on; older matchmakers ignore them
                exeKey = CleanHashes(r.ExeKey),
                exeOk = r.ExeOk,
                netActive = r.NetActive,
                // [2026-12-10 file checks] the cab's hook DLL and bngrw.dll verdicts, like exeOk; older matchmakers ignore them
                hookOk = r.HookOk,
                readerOk = r.ReaderOk,
                // [2026-11-20 status] a counter, not a time: it rising tells the matchmaker this card's match is over
                matchesDone = Math.Max(0, r.MatchesDone),
                // [2026-11-22 profiles] off (or hidden) = the matchmaker drops any shared profile now; older matchmakers ignore both
                shareProfile = r.ShareProfile is null ? (bool?)null : r.ShareProfile == true && !r.Hidden,
                profile = r.ShareProfile == true && !r.Hidden ? r.Profile : null,
                // [2026-12-05] router port mapping result (state words and port numbers); older matchmakers ignore it
                portMap = CleanPortMap(r.PortMap),
                // [2026-12-08 presence] what the cab is doing when it isn't searching or in a match (a word and its age, never an id);
                // every report restates it, so an omitted value clears it. Older matchmakers ignore both.
                activity = CardActivityLog.Clean(r.Activity),
                activityAgeSeconds = CardActivityLog.Clean(r.Activity) is null ? (int?)null : Math.Clamp(r.ActivityAgeSeconds ?? 0, 0, 3600),
                // [2026-12-20 standing player list tags] this PC's IPv6 and router port result, as already known; omitted (null) when not
                // known, and every report restates them so the matchmaker follows a change. Older matchmakers ignore both.
                ipv6 = r.Ipv6,
                portStatus = StandingNetTags.CleanPort(r.PortStatus),
            }),
        };
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, (int)resp.StatusCode is 401 or 403);
            ConnReply? conn = null;
            try { conn = ParseConn(JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) as JsonObject); }
            catch (JsonException) { }
            return (true, conn, false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return (false, null, false); }
    }

    private static readonly HashSet<string> PortMapStates = new(StringComparer.Ordinal) { "mapped", "partial", "failed", "shared", "working" };
    private static readonly HashSet<string> PortMapVia = new(StringComparer.Ordinal) { "UPnP", "PCP", "NAT-PMP" };

    /// <summary>Only known words and port numbers leave this PC (a game port is 48001-48016, a router port 1-65535).</summary>
    internal static object? CleanPortMap(PortMapReport? p)
    {
        if (p is null || !PortMapStates.Contains(p.State)) return null;
        return new
        {
            state = p.State,
            via = p.Via is not null && PortMapVia.Contains(p.Via) ? p.Via : null,
            ports = p.Ports.Where(x => x.Port is >= 48001 and <= 48016 && x.ExternalPort is >= 0 and <= 65535).Take(16)
                .Select(x => new { port = x.Port, externalPort = x.Mapped ? x.ExternalPort : 0, mapped = x.Mapped && x.ExternalPort > 0 }).ToList(),
        };
    }

    /// <summary>Reads only the connection-filter fields of a presence reply. [2026-11-20 quality] A reply without filters
    /// (filter off, or a matchmaker too old to have them) is <see cref="ConnReply.NoFilters"/>; null = not a JSON object.</summary>
    public static ConnReply? ParseConn(JsonObject? o)
    {
        var r = ParseConnCore(o);
        if (r is null || o is null) return r;
        // [2026-12-10 team-up status] top-level words, read even when the server uses no connection filters
        r = r with { TeamUp = TeamUpWire.ParseTeamUp(o[TeamUpWire.Field]), UpdateNeeded = TeamUpWire.ParseUpdateNeeded(o[TeamUpWire.UpdateField]), KeptApart = TeamUpWire.ParseKeptApart(o[TeamUpWire.KeptApartField]) };
        // [2026-12-10 room outcome] top-level, optional
        r = r with { Queue = RoomOutcomeWire.ParseQueue(o[RoomOutcomeWire.QueueField]), LastRoom = RoomOutcomeWire.ParseLastRoom(o[RoomOutcomeWire.LastRoomField]),
            P2PPing = P2PPingCapability.Parse(o["p2pPing"]) };
        return o["hookCompat"] is JsonObject hc ? r with { HookCompat = ParseHookCompat(hc) } : r;
    }

    static HookCompatReply? ParseHookCompat(JsonObject hc)
    {
        if (hc["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var en) && !en) return null;
        var state = Str(hc["state"]) is { } s && s is "ok" or "update_required" or "server_not_ready" or "unverified" ? s : "ok";
        static int N(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? Math.Clamp(i, 0, 1000) : 0;
        var msg = Str(hc["message"]) ?? "";
        if (msg.Length > 300) msg = msg[..300];
        return new HookCompatReply(state, msg, N(hc["proto"]), N(hc["serverMin"]), N(hc["serverMax"]));
    }

    /// <summary>Up to 4 lowercase 64-hex hashes joined by commas; "" when none are valid.</summary>
    static string CleanHashes(string? v) => string.Join(",", (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(x => x.ToLowerInvariant()).Where(x => x.Length == 64 && x.All(Uri.IsHexDigit)).Distinct().Take(4));

    /// <summary>One well-formed fingerprint (the first valid one when several are given), or null.</summary>
    static string? CleanProfiles(string? v) =>
        (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(GameFiles.NetcodeFingerprint.IsValid);

    static ConnReply? ParseConnCore(JsonObject? o)
    {
        if (o is null) return null;
        // [2026-11-21] playerRegion is a top-level field (never an IP, never the server's region). Read it even when
        // filters are off, so Auto can show the detected region. Do not fall back to connection.region (older
        // matchmakers may have put the server's region there).
        var playerRegion = RegionCodes.Clean(Str(o["playerRegion"]));
        if (o["connFilter"] is not JsonObject cf || cf["enabled"] is not JsonValue ev || !ev.TryGetValue<bool>(out var en) || !en)
        {
            // [2026-12-10 bars] a server with the connection filter off that still measures bars hands out a probe session
            // (barsMeasured: true). Keep the filter off, but keep the probe so this Client answers it.
            if (o["barsMeasured"] is JsonValue mbv && mbv.TryGetValue<bool>(out var mb) && mb && ProbeOf(o) is { Port: > 0, Session: not null } bp)
            {
                var bc = o["connection"] as JsonObject;
                static double BD(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? Math.Round(Math.Clamp(d, 0, 100000), 2) : 0;
                return ConnReply.NoFilters with
                {
                    PlayerRegion = playerRegion, ProbePort = bp.Port, ProbeSession = bp.Session, IntervalMs = bp.Interval,
                    BarsMeasured = true, Bars = (int)Math.Clamp(BD(bc?["bars"]), 0, 5), RttMs = BD(bc?["rttMs"]),
                };
            }
            return ConnReply.NoFilters with { PlayerRegion = playerRegion };
        }
        var (port, session, interval) = ProbeOf(o);
        var c = o["connection"] as JsonObject;
        static string Word(string? v, params string[] ok) => v is not null && ok.Contains(v) ? v : "unknown";
        static double D(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? Math.Round(Math.Clamp(d, 0, 100000), 2) : 0;
        return new ConnReply(true, port, session, interval,
            Word(Str(c?["reported"]), "wired", "wifi"), Word(Str(c?["effective"]), "wired", "wifi"),
            ConnFilters.Clean(Str(c?["pref"])), Word(Str(c?["probe"]), "none", "checking", "stable", "wireless-like"),
            D(c?["jitterMs"]), D(c?["spikeMs"]), D(c?["lossPercent"]), (int)Math.Clamp(D(c?["samples"]), 0, 1_000_000),
            D(cf["widenAfterSeconds"]))
        {
            RttMs = D(c?["rttMs"]),
            Bars = (int)Math.Clamp(D(c?["bars"]), 0, 5),
            MinBars = ConnPrefs.CleanBars((int)D(c?["minBars"])),
            NoWiden = B(c?["noWiden"]),
            BarsFilter = B(cf["bars"]),
            RegionFilter = B(cf["regionFilter"]),
            Region = RegionCodes.Clean(Str(c?["region"])),
            PlayerRegion = playerRegion,
            SameRegion = B(c?["sameRegion"]),
            AllowNeverWiden = B(cf["allowNeverWiden"]),
            StrictWired = B(cf["strictWired"]),
            WidenSteps = cf["widenSteps"] is JsonArray ws ? ws.Select(D).Where(x => x > 0).Take(8).ToArray() : Array.Empty<double>(),
            Search = o["search"] is JsonObject s2
                ? new ConnSearch(D(s2["waitedSeconds"]), (int)Math.Clamp(D(s2["level"]), 0, 8), (int)Math.Clamp(D(s2["steps"]), 0, 8),
                    s2["nextStepSeconds"] is JsonValue nv && nv.TryGetValue<double>(out var nx) && double.IsFinite(nx) ? Math.Round(nx, 1) : null)
                : null,
        };
        static bool B(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    }

    /// <summary>The probe port, session and interval of a presence reply (port 0 / no session when missing or invalid).</summary>
    private static (int Port, string? Session, int Interval) ProbeOf(JsonObject o)
    {
        var probe = o["probe"] as JsonObject;
        var port = probe?["port"] is JsonValue pv && pv.TryGetValue<int>(out var p) && p is > 0 and < 65536 ? p : 0;
        var session = Str(probe?["session"]) is { } s && Net.LinkProbeClient.ValidSession(s) ? s : null;
        var interval = probe?["intervalMs"] is JsonValue iv && iv.TryGetValue<int>(out var i) ? i : 0;
        return (port, session, interval);
    }

    private static int? Count(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? Math.Clamp(i, 0, 100_000) : null;

    public async Task<RemotePlayers> FetchAsync(string? matchUrl, CancellationToken ct) => await FetchAsync(matchUrl, privateRooms: true, ct);

    /// <summary>[2026-12-08 private rooms] As <see cref="FetchAsync(string?, CancellationToken)"/>; with
    /// <paramref name="privateRooms"/> it asks newer matchmakers (GET /players?privateRooms=1) for their redacted private rooms.
    /// Older matchmakers ignore the query and answer as before.</summary>
    public Task<RemotePlayers> FetchAsync(string? matchUrl, bool privateRooms, CancellationToken ct) => FetchAsync(matchUrl, privateRooms, publicRead: false, ct);

    /// <summary>With <paramref name="publicRead"/> this player-list read of a server a master list lists is a public discovered
    /// read: it connects only to a checked public IP when the host is public, and its reply's signature is verified without
    /// saving or rotating an identity.</summary>
    public async Task<RemotePlayers> FetchAsync(string? matchUrl, bool privateRooms, bool publicRead, CancellationToken ct)
    {
        var b = BaseUrl(matchUrl);
        if (b is null) return new("not_set", MatchmakingCarryover.NoDefaultServer, Array.Empty<PlayerRow>());
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, b + "/players" + (privateRooms ? "?privateRooms=1" : "")).AsPublicRead(publicRead);
            using var resp = await _http.SendAsync(req, ct);
            if ((int)resp.StatusCode == 404) return new("no_list", "This matchmaking server doesn't publish a player list.", Array.Empty<PlayerRow>());
            if (!resp.IsSuccessStatusCode) return new("error", $"The matchmaking server answered {(int)resp.StatusCode}.", Array.Empty<PlayerRow>());
            var j = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
            // [2026-12-08, from #15 by ahhlun] a reply without a players array is no list, not an empty one (zero players)
            if (j?["players"] is not JsonArray)
                return new("no_list", "This server didn't return a player list.", Array.Empty<PlayerRow>());
            var rows = new List<PlayerRow>();
            var region = RegionCodes.Clean(Str(j?["region"]));
            if (j?["players"] is JsonArray arr)
                foreach (var n in arr.Take(MaxRows))
                    if (n is JsonObject o) rows.Add(Clean(o, region));
            rows = _hold.Apply(b, rows, DateTimeOffset.UtcNow);
            // [2026-12-08 presence] newer matchmakers list today's public rooms (older ones: none)
            var pub = j?["publicRooms"] is JsonArray pr ? pr.Take(50).Select(PlayerRoom.Clean).Where(x => x is { IsPublic: true }).Select(x => x!).ToList() : new List<PlayerRoom>();
            return new("online", "", rows, (j?["truncated"] as JsonValue)?.TryGetValue<bool>(out var t) == true && t || (j?["players"] as JsonArray)?.Count > MaxRows, region)
            { PublicRooms = pub, InCustom = Count(j?["inCustom"]), AtMenu = Count(j?["atMenu"]),
              PrivateRooms = j?["privateRooms"] is JsonArray pv ? pv.Take(50).Select(PlayerRoom.CleanLocked).Where(x => x is not null).Select(x => x!).ToList() : new List<PlayerRoom>(),
              BarsMeasured = j?["barsMeasured"] is JsonValue bmv && bmv.TryGetValue<bool>(out var bmb) ? bmb : null };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return new("unreachable", "The matchmaking server isn't answering.", Array.Empty<PlayerRow>());
        }
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>[2026-12-17 friend id] A Friend ID (pilot id) from a reply: a whole number 1..uint.MaxValue, else 0.</summary>
    public static uint PilotOf(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) && l > 0 && l <= uint.MaxValue ? (uint)l : 0;

    public static string? CleanName(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length == 0 ? null : t.Length > 24 ? t[..24] : t;
    }

    /// <summary>Only the public fields; anything else in the reply is dropped.</summary>
    /// <param name="serverRegion">[2026-11-21] The reply's server region, shown as Via (e.g. "via TWN") when it
    /// differs from the player's own region. A row's "none" or a missing/unknown region is no player chip, never
    /// the server's region.</param>
    public static PlayerRow Clean(JsonObject o, string? serverRegion = null)
    {
        var row = CleanCore(o, serverRegion);
        // [2026-11-22 ping] the matchmaker's last probe round trip, only next to measured bars (older matchmakers: none)
        var rtt = Num(o["rttMs"]);
        if (row.Bars > 0 && rtt is > 0 and <= 5000) row = row with { RttMs = (int)rtt };
        // [2026-12-08 presence] activity word (idle rows), custom room, waiting between two searches; older matchmakers send none.
        // [2026-12-16] "training" is a fourth word. A matchmaker that doesn't know it omits the field.
        var act = row.State is "searching" or "in_match" ? null : CardActivityLog.Clean(Str(o["activity"]));
        return row with
        {
            // [2026-12-13] player level (older matchmakers send none)
            Level = CardFlair.LevelOf(Num(o["level"])),
            Activity = act,
            Room = PlayerRoom.Clean(o["room"]),
            PrivateRoom = PlayerRoom.CleanLocked(o["privateRoom"]),
            Waiting = row.State == "searching" && o["waiting"] is JsonValue wv && wv.TryGetValue<bool>(out var w) && w,
            // [2026-12-20 VPN tag] true only when the matchmaker says so (older matchmakers: none)
            Vpn = o["vpn"] is JsonValue vv && vv.TryGetValue<bool>(out var vpn) && vpn,
            Relayed = row.State == "in_match" && o["relayed"] is JsonValue rv && rv.TryGetValue<bool>(out var rl) && rl,
            // [2026-12-20 standing player list tags] only an explicit false / "closed" / "changed" from a newer matchmaker; anything else is no tag
            Ipv6 = row.Name is not null && o["ipv6"] is JsonValue v6 && v6.TryGetValue<bool>(out var v6b) && !v6b ? false : null,
            PortStatus = row.Name is not null && Str(o["portStatus"]) is StandingNetTags.Closed or StandingNetTags.Changed ? Str(o["portStatus"]) : null,
        };
    }

    private static PlayerRow CleanCore(JsonObject o, string? serverRegion)
    {
        // [2026-11-19] the matchmaker sends "inMatch" (camel case); it used to fall through to "online"
        var state = Str(o["state"]) switch
        {
            "inMatch" or "in_match" or "in-match" => "in_match",
            "card_in" or "card-in" => "card_in",
            "searching" or "idle" => Str(o["state"])!,
            _ => "online",
        };
        var mode = Str(o["mode"]) is { Length: > 0 and <= 32 } m && m.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ' ') ? m : null;
        uint cls = o["classId"] is JsonValue cv && cv.TryGetValue<uint>(out var c) && c <= 4 ? c : 0;
        var region = RegionCodes.CleanPlayer(Str(o["region"])) switch
        {
            RegionCodes.None or RegionCodes.Auto => "",
            { Length: > 0 } rr => rr,
            _ => "",
        };
        return new PlayerRow(CleanName(Str(o["name"])), state, mode, Badges.Connection(Str(o["connection"])), Badges.Quality(Str(o["quality"])), cls,
            Core.BuildInfo.CleanVersion(Str(o["clientVersion"])) ?? Unknown, Core.BuildInfo.CleanVersion(Str(o["gameVersion"])) ?? Unknown,
            cls > 0 ? CardFlair.GradeOf(Num(o["grade"])) : 0, CardFlair.Ms(Num(o["favMsId"])), CardFlair.Badge(Num(o["badgeId"])),
            (int)Math.Clamp(Num(o["bars"]), 0, 5), region, ViaOf(region, serverRegion))
        { ProfileKey = Core.Stats.PlayerProfiles.CleanKey(Str(o["profileKey"])) };
    }

    /// <summary>
    /// [2026-11-22 profiles] GET {base}/tag/profile/{key} (tag secret, like presence). Null when the player doesn't share,
    /// the matchmaker is older (404) or unreachable. The reply is re-checked (<see cref="ProfileWire.FromRemote"/>).
    /// </summary>
    public async Task<Core.Stats.PlayerProfile?> FetchProfileAsync(string? matchUrl, string? secret, string? key, string name, CancellationToken ct)
        => (await FetchProfileWithPilotAsync(matchUrl, secret, key, name, ct)).Profile;

    /// <summary>[2026-12-17 friend id] Like <see cref="FetchProfileAsync"/>, plus the player's Friend ID (pilot id) when the
    /// matchmaker sends it beside the profile (0 = older matchmaker, or a profile kept on a federation peer).</summary>
    public async Task<(Core.Stats.PlayerProfile? Profile, uint PilotId)> FetchProfileWithPilotAsync(string? matchUrl, string? secret, string? key, string name, CancellationToken ct)
    {
        var b = BaseUrl(matchUrl);
        var k = Core.Stats.PlayerProfiles.CleanKey(key);
        if (b is null || k is null || string.IsNullOrWhiteSpace(secret)) return (null, 0);
        using var req = new HttpRequestMessage(HttpMethod.Get, b + "/tag/profile/" + k);
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return (null, 0);
            var j = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
            var prof = ProfileWire.FromRemote(j?["profile"], k, name);
            return (prof, prof is null ? 0 : PilotOf(j?["pilotId"]));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException) { return (null, 0); }
    }

    /// <summary>
    /// [2026-12-15 player list filter note] POST {base}/tag/players/filtered (tag secret, like presence): the listed players this pilot can't be
    /// matched with because of their filters. Null when the matchmaker has no such answer (older: 404; connection filter off; viewer unknown)
    /// or can't be reached. The tag secret is never logged and the answer is re-checked (<see cref="FilterAnswer.FromReply"/>).
    /// </summary>
    public async Task<FilterAnswer?> FetchFilteredAsync(string? matchUrl, string? secret, uint pilotId, CancellationToken ct)
    {
        var b = BaseUrl(matchUrl);
        if (b is null || pilotId == 0 || string.IsNullOrWhiteSpace(secret)) return null;
        using var req = new HttpRequestMessage(HttpMethod.Post, b + "/tag/players/filtered") { Content = JsonContent.Create(new { pilotId }) };
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            return FilterAnswer.FromReply(JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// [2026-12-20 players list P2P ping] The same POST {base}/tag/players/filtered ask, read for both the filter note and the
    /// viewer's P2P pings (field <c>p2p</c>). Filter is null when there is no filter answer; P2p is unsupported when the reply has no
    /// <c>p2p</c> list (older matchmaker) or the ask failed.
    /// </summary>
    public async Task<(FilterAnswer? Filter, P2pListAnswer P2p)> FetchFilteredAndP2pAsync(string? matchUrl, string? secret, uint pilotId, CancellationToken ct)
    {
        var none = new P2pListAnswer(false, Array.Empty<P2pListAnswer.Entry>());
        var b = BaseUrl(matchUrl);
        if (b is null || pilotId == 0 || string.IsNullOrWhiteSpace(secret)) return (null, none);
        using var req = new HttpRequestMessage(HttpMethod.Post, b + "/tag/players/filtered") { Content = JsonContent.Create(new { pilotId }) };
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return (null, none);
            var j = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
            return (FilterAnswer.FromReply(j), P2pListAnswer.FromReply(j));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException) { return (null, none); }
    }

    /// <summary>A JSON integer, or 0.</summary>
    private static long Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;
}

/// <summary>[2026-11-22 ping] The matchmaker's last probe round trip for this player in ms (null = not measured; only
/// with bars). Shown in the bars tooltip as "42 ms to server".</summary>
public sealed partial record PlayerRow
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? RttMs { get; init; }
    /// <summary>[2026-12-13] The player's level (0 = not known: an older matchmaker, or the player hides it).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public uint Level { get; init; }
    /// <summary>[2026-12-08 presence] Idle rows: "menu", "offline", "practice" or "training" (null = not known / older matchmaker).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Activity { get; init; }
    /// <summary>[2026-12-08 presence] The custom room this player searches or plays in (null = none or not known).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PlayerRoom? Room { get; init; }
    /// <summary>[2026-12-08 presence] True: between two searches (waiting in practice) and still waiting for a match.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Waiting { get; init; }
    /// <summary>[2026-12-09 relay indicator] True: this player's game data goes through the matchmaking server's relay in the
    /// match they are in. Only sent by the server that carries that match's relay; absent = direct or unknown (older matchmaker).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Relayed { get; init; }
    /// <summary>[2026-12-08 private rooms] The private custom room this player is in, redacted (room id handle, name if set, counts,
    /// mode, class range, open; never the code, members or IPs). Null: none, or an older matchmaker.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PlayerRoom? PrivateRoom { get; init; }
    /// <summary>[2026-12-15 player list filter note] True: this player has a filter on, and with it this Client's players can't connect to
    /// them (their connection, bars or region is outside what the filter allows). Only the yes, never which filter. Set by the Client from the
    /// matchmaker's per-viewer answer (<see cref="FilterAnswer"/>); the public player list never says anything about filters.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool BlockedByFilter { get; init; }
    /// <summary>[2026-12-16] This Client's own card only: "older" (an older EXVS2 hook, or the matchmaker said relay_unsupported),
    /// "different" (the DLL is not an EXVS2 hook), or "both". Null for everyone else. The public list never says this.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? HookNote { get; init; }
    /// <summary>[2026-12-20 standing player list tags] false = this player's Client reported that its PC has no working IPv6. Null = has IPv6,
    /// or not known (older Client or matchmaker): no tag. Never on a row without a name.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Ipv6 { get; init; }
    /// <summary>[2026-12-20 standing player list tags] "closed" (the player's router didn't open the game port) or "changed" (it opened it on
    /// another port number), as their Client reported. Null = open or not known: no tag.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PortStatus { get; init; }
}

/// <summary>
/// [2026-12-07] A cab that is waiting in practice for a match is not talking to the matchmaker for a short stretch between
/// two searches: the game cancels a search and starts the next one about 20 to 45 s later (the matchmaker's log shows the
/// same gap over and over), and the public player list calls that cab "idle" for that stretch. This remembers, per
/// server and player, the last time a row was seen searching (and in which mode) and keeps showing that row as searching
/// for <see cref="GraceSeconds"/>. A row that never searched stays idle; a row seen in a match or searching again resets it.
/// Rows are matched by profile key, else by name; a name or key that appears twice in one list is never held (can't tell
/// the two players apart). Lives in memory only and never leaves this Client.
/// </summary>
public sealed class SearchHold
{
    /// <summary>[2026-12-08] 60 s, like the matchmaker's own hold: the gap between two searches (up to about 45 s) plus one list refresh (15 s).</summary>
    public const double GraceSeconds = 60;
    private const int MaxRemembered = 512;

    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, (DateTimeOffset At, string? Mode, uint ClassId)>> _seen = new(StringComparer.Ordinal);

    static string? KeyOf(PlayerRow r) => !string.IsNullOrEmpty(r.ProfileKey) ? "k:" + r.ProfileKey : !string.IsNullOrEmpty(r.Name) ? "n:" + r.Name : null;

    public List<PlayerRow> Apply(string server, IReadOnlyList<PlayerRow> rows, DateTimeOffset now)
    {
        var dup = rows.Select(KeyOf).Where(k => k is not null).GroupBy(k => k!).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var result = new List<PlayerRow>(rows.Count);
        lock (_gate)
        {
            if (!_seen.TryGetValue(server, out var mine)) _seen[server] = mine = new();
            foreach (var old in mine.Where(kv => (now - kv.Value.At).TotalSeconds > GraceSeconds).Select(kv => kv.Key).ToList()) mine.Remove(old);
            foreach (var r in rows)
            {
                var key = KeyOf(r);
                if (key is null || dup.Contains(key)) { result.Add(r); continue; }
                if (string.Equals(r.State, "searching", StringComparison.OrdinalIgnoreCase))
                {
                    if (mine.Count >= MaxRemembered && !mine.ContainsKey(key)) { result.Add(r); continue; }
                    mine[key] = (now, r.Mode, r.ClassId);
                    result.Add(r);
                }
                else if (string.Equals(r.State, "in_match", StringComparison.OrdinalIgnoreCase)) { mine.Remove(key); result.Add(r); }
                // [2026-12-08 presence] a newer matchmaker that says the cab is back at the main menu wins over the hold.
                // [2026-12-16] training does too: that result is the training mode, not the short practice between two searches.
                else if (r.State is "idle" or "online" or "card_in" && r.Activity is not (CardActivityLog.Menu or CardActivityLog.Training) && mine.TryGetValue(key, out var last) && (now - last.At).TotalSeconds <= GraceSeconds)
                    result.Add(r with { State = "searching", Mode = r.Mode ?? last.Mode, ClassId = r.ClassId > 0 ? r.ClassId : last.ClassId, Waiting = true });
                else result.Add(r);
            }
        }
        return result;
    }
}

/// <summary>
/// [2026-12-16] Shows Training for this Client's own cards when the matchmaker dropped the word (it only keeps menu, offline
/// and practice today). Other players stay exactly as that server sent them. A card the matchmaker says is searching, or a
/// row that is in a match, is left alone.
/// </summary>
public static class TrainingList
{
    /// <param name="ownHere">Rows for cards in at this Client (<see cref="PlayerRow.Activity"/> already filled).</param>
    /// <param name="searchingKeys">Keys (<c>k:</c> profile key, else <c>n:</c> name) of own cards the matchmaker says are searching now.</param>
    public static IReadOnlyList<PlayerRow> Apply(IReadOnlyList<PlayerRow> remote, IEnumerable<PlayerRow> ownHere, IReadOnlySet<string>? searchingKeys = null)
    {
        var own = new Dictionary<string, byte>(StringComparer.Ordinal);
        foreach (var h in ownHere)
        {
            if (h.Activity != CardActivityLog.Training) continue;
            var key = KeyOf(h);
            if (key.Length > 0) own[key] = 1;
        }
        if (own.Count == 0 || remote.Count == 0) return remote;
        searchingKeys ??= new HashSet<string>();
        var changed = false;
        var rows = new List<PlayerRow>(remote.Count);
        foreach (var r in remote)
        {
            var key = KeyOf(r);
            if (key.Length == 0 || !own.ContainsKey(key) || r.State == "in_match" || r.Activity == CardActivityLog.Training
                || (r.State == "searching" && searchingKeys.Contains(key)))
            {
                rows.Add(r);
                continue;
            }
            changed = true;
            // A search hold with no live search is the gap after the queue, not training. Show the training word instead.
            rows.Add(r.State == "searching"
                ? r with { State = "idle", Mode = null, Activity = CardActivityLog.Training, Waiting = false }
                : r with { Activity = CardActivityLog.Training });
        }
        return changed ? rows : remote;
    }

    static string KeyOf(PlayerRow r) => !string.IsNullOrEmpty(r.ProfileKey) ? "k:" + r.ProfileKey : !string.IsNullOrEmpty(r.Name) ? "n:" + r.Name : "";
}
