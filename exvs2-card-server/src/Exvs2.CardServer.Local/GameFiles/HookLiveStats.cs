using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-11-21 live ping] One fresh reading of a cab's <c>xinput-hook-live.json</c> (written by hook 1.2.3+).
/// Serials stay in this type only long enough to hash them into a per-room seat key; they are never logged.
/// Hook 1.2.5 (LivePing) adds optional per-row fields: <c>src</c> ("pkt" = live packet timing in the match,
/// "game" = the game's own pre-battle probe average), <c>n</c> (samples), <c>game</c>/<c>gmax</c> (the game's
/// pre-battle avg/max) and <c>h</c> (a per-process hash for peers not tied to a seat; those rows have no
/// <c>s</c> and are skipped, since the page cannot place them).
/// </summary>
public sealed record HookLivePeer(string Serial, int Rtt, int? Max, float? Loss,
    string? Src = null, int? Samples = null, int? GameRtt = null, int? GameMax = null,
    int? Jitter = null, float? InputLoss = null, long? Rescued = null, long? Copies = null, long? GameResends = null, int? GameResendMs = null);

/// <summary>
/// [2026-11-22 netcode panel] Hook 1.3.0-dev2 "net" block (<c>"nv":1</c>; other versions are ignored): this cab's
/// netcode switches as installed, the start delay, game fps / frame time and this battle's stall totals.
/// <see cref="Asd"/>: null = AgreedStartDelay off, 0 = on but no plan yet, N = the start delay it picked.
/// [2026-11-24] Hook 1.3.0-dev16 adds <see cref="Card"/> ("card": 1 a card is loaded, 0 no card; absent = unknown, e.g. Trace off
/// or an older hook). The Client uses it to warn when a cab plays a match without a card (no online modes).
/// [2026-12-06 desync warning] <see cref="Sync"/> is the optional <c>"sync"</c> field of the same block: this cab's own
/// verdict on whether its match still agrees with the other players (<see cref="SyncOk"/>, <see cref="SyncCheck"/>,
/// <see cref="SyncBad"/>, the same three states the hook's overlay hook point uses). Absent = the hook does not say,
/// and the Client shows nothing. [2026-12-13] Hook dsg1 (DesyncGuard) writes it (see docs/DESYNC-WARNING.md).
/// </summary>
public sealed record HookLiveNet(bool Pacer, bool TimeSync, bool SmartDelay, int? Asd, int Redundancy, int? Start,
    float? Fps, float? FrameMs, float? FrameMaxMs, long? StallFrames, long? StallEvents, float? StallsPerMin, int? Buffered,
    bool? Card = null, int? Sync = null)
{
    public const int SyncOk = 1, SyncCheck = 2, SyncBad = 3;
}

public sealed record HookLiveSnap(DateTimeOffset At, int Phase, int? Delay, int? Stalls, int? MaxRtt, string? Serial, IReadOnlyList<HookLivePeer> Peers,
    HookLiveNet? Net = null, HookLiveStatus? Status = null)
{
    public HookLinkHealth.Snapshot? LinkHealth { get; init; }
}

/// <summary>
/// [2026-12-06 netcode active] The hook's <c>"hs"</c> block (<c>"hv":1</c>; other versions are ignored): how this cab's netcode came
/// up at boot. <see cref="Active"/> is the hook's own verdict (<c>"nc"</c>). Flags are 1 / 0 / -1 (not run); counts only, never an
/// address or byte. <see cref="OnDisk"/> = patch sites that were already changed in the exe on disk (0 = original bytes).
/// Hooks before feat/netcode-active don't write it (null).
/// </summary>
public sealed record HookLiveStatus(bool Active, int DynamicDelay, int PatchCheck, int Patched, int OnDisk, int DetourCheck, int Detours,
    int DelayPoll, int Build);

/// <summary>
/// [2026-11-22 netcode panel] Live netcode numbers for one seat of the current room, from this Client's hook files.
/// <see cref="Local"/> seats are cabs at this Client (delay, stalls, frame time and switches are their own);
/// ping / jitter / loss are what the local cabs measure towards that seat (the worst when several do).
/// </summary>
public sealed record SeatNetLive(bool Local, int? Delay, int? Stalls180, HookLiveNet? Net,
    int? Rtt, int? MaxRtt, int? Jitter, float? Loss, float? InputLoss, long? Rescued, int? GameResendMs, int Reporters);

/// <summary>Reads the hook's live stats file next to a cab's exe, and turns per-PCB RTTs into Current room seat pings.</summary>
public static class HookLiveStats
{
    public const string FileName = "xinput-hook-live.json";
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(3);
    /// <summary>Battle-sync, start, and in-match phases (the same window the delay controller uses).</summary>
    public static bool InBattle(int phase) => phase is >= 2 and <= 4;

    public static HookLiveSnap? Read(string folder, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return Parse(reader.ReadToEnd(), now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>
    /// [2026-12-08 player list] True while a local cab, whose own seat is in this room, reports a fresh game phase of 2 or 3
    /// (the versus screen, after matching and before the battle). Phase 4 is the battle and 5 to 7 the result screen, so
    /// those are not "forming". No fresh hook file, or a cab that isn't in this room = false. Read-only; never throws.
    /// </summary>
    public static bool IsFormingRoom(uint roomId, IEnumerable<GameFolderEntry> folders, IEnumerable<string?> seatSerialKeys, DateTimeOffset now)
    {
        if (roomId == 0) return false;
        var keys = seatSerialKeys.Where(k => !string.IsNullOrEmpty(k)).ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0) return false;
        foreach (var f in folders)
        {
            if (string.IsNullOrEmpty(f.Path)) continue;
            try
            {
                var snap = Read(f.Path, now);
                if (snap is null || snap.Phase is not (2 or 3)) continue;
                var serial = OwnSerialOfFolder(f.Path, snap.Serial);
                if (serial is not null && keys.Contains(SeatKeys.Serial(roomId, serial))) return true;
            }
            catch (Exception) { }
        }
        return false;
    }

    /// <summary>
    /// [2026-12-16 player list] True when at least one local cab in this room has a fresh hook file at phase 4 or later
    /// (the battle, then the result screen) and no local cab in this room is still earlier than that. Phase 2 or 3 is
    /// the versus screen, so players may still be connecting. A cab with no fresh hook file is ignored. None at all,
    /// or a cab still before the battle, is false. Read-only; never throws.
    /// </summary>
    public static bool IsEveryoneIn(uint roomId, IEnumerable<GameFolderEntry> folders, IEnumerable<string?> seatSerialKeys, DateTimeOffset now)
    {
        if (roomId == 0) return false;
        var keys = seatSerialKeys.Where(k => !string.IsNullOrEmpty(k)).ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0) return false;
        var saw = false;
        foreach (var f in folders)
        {
            if (string.IsNullOrEmpty(f.Path)) continue;
            try
            {
                var snap = Read(f.Path, now);
                if (snap is null) continue;
                var serial = OwnSerialOfFolder(f.Path, snap.Serial);
                if (serial is null || !keys.Contains(SeatKeys.Serial(roomId, serial))) continue;
                if (snap.Phase < 4) return false;
                saw = true;
            }
            catch (Exception) { }
        }
        return saw;
    }

    private static string? OwnSerialOfFolder(string folder, string? hookSerial)
    {
        try { return OwnSerial(hookSerial, FolderSerial(folder)); }
        catch (Exception) { return null; }
    }

    public static HookLiveSnap? Parse(string json, DateTimeOffset now)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(json) as JsonObject; } catch (JsonException) { return null; }
        if (o is null) return null;
        if (Int(o["v"]) is not 1) return null;
        var ts = o["ts"] is JsonValue tv && tv.TryGetValue<long>(out var unix) && unix > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(unix)
            : default;
        if (ts == default || now - ts > Fresh || ts - now > TimeSpan.FromSeconds(5)) return null;
        var phase = Int(o["phase"]) ?? -1;
        var serial = CleanSerial(Str(o["serial"]));
        var peers = new List<HookLivePeer>();
        foreach (var p in (o["peers"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Take(8))
        {
            var s = CleanSerial(Str(p["s"]));
            var rtt = LivePing.ClampMs(Int(p["rtt"]));
            if (s is null || rtt is null) continue;
            var src = Str(p["src"]) is "pkt" or "game" ? Str(p["src"]) : null;
            var n = Int(p["n"]);
            peers.Add(new HookLivePeer(s, rtt.Value, LivePing.ClampMs(Int(p["max"])), Loss(Float(p["loss"])),
                src, n is >= 0 ? n : null, LivePing.ClampMs(Int(p["game"])), LivePing.ClampMs(Int(p["gmax"])),
                Int(p["jit"]) is int j and >= 0 and <= 5000 ? j : null, Loss(Float(p["il"])),
                Count(p["rsc"]), Count(p["cp"]), Count(p["grs"]), Int(p["grms"]) is int g and >= 0 and <= 10000 ? g : null));
        }
        return new HookLiveSnap(ts, phase, Int(o["delay"]), Int(o["stalls"]), LivePing.ClampMs(Int(o["maxRtt"])), serial, peers, ParseNet(o["net"] as JsonObject),
            ParseStatus(o["hs"] as JsonObject)) { LinkHealth = HookLinkHealth.Parse(o) };
    }

    /// <summary>[2026-12-06 netcode active] The <c>"hs"</c> block; null when absent or of an unknown version. A missing or odd
    /// flag reads as -1 (not run), so it can never make a cab look active.</summary>
    internal static HookLiveStatus? ParseStatus(JsonObject? h)
    {
        if (h is null || Int(h["hv"]) is not 1) return null;
        static int Flag(JsonNode? x) => Int(x) switch { 1 => 1, 0 => 0, _ => -1 };
        static int Num(JsonNode? x) => Int(x) is int v and >= 0 and <= 999 ? v : 0;
        var st = new HookLiveStatus(false, Flag(h["dyn"]), Flag(h["pk"]), Num(h["pkn"]), Num(h["od"]), Flag(h["plan"]), Num(h["det"]),
            Flag(h["poll"]), Flag(h["bld"]));
        // the hook's verdict, and only when the parts agree (an "nc":1 with a failed part is not trusted)
        var parts = st.DynamicDelay == 1 && st.PatchCheck == 1 && st.DetourCheck == 1 && st.Detours > 0 && st.DelayPoll == 1 && st.Build != 0;
        return st with { Active = Int(h["nc"]) is 1 && parts };
    }

    /// <summary>The 1.3.0-dev2 "net" block; null when absent or of an unknown version. Out-of-range numbers become null.</summary>
    internal static HookLiveNet? ParseNet(JsonObject? n)
    {
        if (n is null || Int(n["nv"]) is not 1) return null;
        static bool On(JsonNode? x) => Int(x) is 1;
        var asd = Int(n["asd"]) switch { null or 0 => (int?)null, -1 => 0, int a and >= 1 and <= 30 => a, _ => null };
        var ir = Int(n["ir"]) is int k and >= 0 and <= 9 ? k : 0;
        float? F(string key, float lo, float hi) => Float(n[key]) is float f && f >= lo && f <= hi ? f : null;
        return new HookLiveNet(On(n["pacer"]), On(n["ts"]), On(n["sd"]), asd, ir,
            Int(n["start"]) is int st and >= 0 and <= 30 ? st : null,
            F("fps", 1, 1000), F("ft", 0.1f, 10000), F("ftMax", 0.1f, 10000),
            Count(n["sf"]), Count(n["se"]), F("spm", 0, 3600),
            Int(n["buf"]) is int b and > -99 and < 300 ? b : null,
            Int(n["card"]) switch { 1 => true, 0 => false, _ => null },
            Int(n["sync"]) is int sy and >= HookLiveNet.SyncOk and <= HookLiveNet.SyncBad ? sy : null);
    }

    /// <summary>
    /// [2026-11-22 netcode panel] Per seat key: live netcode numbers from every fresh in-battle hook file.
    /// A local cab's own seat gets its delay, stalls, frame time and switches; every seat a local cab sees as a peer
    /// gets ping / jitter / loss (the worst over the local cabs that see it).
    /// </summary>
    public static Dictionary<string, SeatNetLive> CollectNet(uint roomId, IEnumerable<(string Folder, string? Serial)> cabs, DateTimeOffset now)
    {
        var by = new Dictionary<string, SeatNetLive>(StringComparer.Ordinal);
        SeatNetLive Get(string sk) => by.TryGetValue(sk, out var v) ? v : new SeatNetLive(false, null, null, null, null, null, null, null, null, null, null, 0);
        static int? Max(int? a, int? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
        static float? MaxF(float? a, float? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
        static long? Sum(long? a, long? b) => a is null ? b : b is null ? a : a + b;
        foreach (var cab in cabs)
        {
            var snap = Read(cab.Folder, now);
            if (snap is null || !InBattle(snap.Phase)) continue;
            var serial = cab.Serial ?? OwnSerial(snap.Serial, FolderSerial(cab.Folder));
            if (serial is not null)
            {
                var sk = SeatKeys.Serial(roomId, serial);
                var cur = Get(sk);
                by[sk] = cur with { Local = true, Delay = snap.Delay, Stalls180 = snap.Stalls, Net = snap.Net ?? cur.Net };
            }
            foreach (var p in snap.Peers)
            {
                if (serial is not null && string.Equals(p.Serial, serial, StringComparison.Ordinal)) continue;   // never this cab itself
                var sk = SeatKeys.Serial(roomId, p.Serial);
                var cur = Get(sk);
                var jit = p.Jitter ?? (p.Src == "pkt" && p.Max is int m && m >= p.Rtt ? m - p.Rtt : null);
                by[sk] = cur with
                {
                    Rtt = Max(cur.Rtt, p.Rtt), MaxRtt = Max(cur.MaxRtt, p.Max), Jitter = Max(cur.Jitter, jit),
                    Loss = MaxF(cur.Loss, p.Loss), InputLoss = MaxF(cur.InputLoss, p.InputLoss),
                    Rescued = Sum(cur.Rescued, p.Rescued), GameResendMs = Max(cur.GameResendMs, p.GameResendMs),
                    Reporters = cur.Reporters + 1,
                };
            }
        }
        return by;
    }

    /// <summary>
    /// [2026-12-06 desync warning] True while a cab at this Client reports "sync" = desync in a fresh in-battle hook file.
    /// The hook file is only counted in battle phases and only while fresh, so the warning ends with the match, and the hook
    /// starts the next match at "ok".
    /// </summary>
    public static bool Desynced(IEnumerable<SeatNetLive> seats) => seats.Any(x => x.Local && x.Net?.Sync == HookLiveNet.SyncBad);

    /// <summary>Same as the tuple overload, from game folder entries.</summary>
    public static Dictionary<string, SeatNetLive> CollectNet(uint roomId, IEnumerable<GameFolderEntry> folders, DateTimeOffset now) =>
        CollectNet(roomId, folders.Select(f => (f.Path, (string?)null)), now);

    /// <summary>config.ini [config] serial, or null. Never logged. Used only to hash a local cab into a seat key.</summary>
    public static string? FolderSerial(string folder)
    {
        try
        {
            var p = Path.Combine(folder, GameFolderService.ConfigIni);
            if (!File.Exists(p)) return null;
            return CleanSerial(IniText.Parse(File.ReadAllBytes(p)).Get("config", "serial"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    /// <summary>
    /// P2P ping for each seat key in <paramref name="roomId"/>, from every fresh in-battle hook file.
    /// When several local cabs report the same peer, the worse (higher) RTT is kept. A seat that no local hook
    /// measures has no entry (unknown, the page shows a dash or the matchmaker fallback). [2026-11-22] It used to be
    /// 0 ms for a local cab's own seat, which showed "0 ms · game" and was reported to the matchmaker as a real ping.
    /// </summary>
    public static Dictionary<string, LivePing> Collect(uint roomId, IEnumerable<(string Folder, string? Serial)> cabs, DateTimeOffset now)
    {
        var bySk = new Dictionary<string, LivePing>(StringComparer.Ordinal);
        foreach (var cab in cabs)
        {
            var snap = Read(cab.Folder, now);
            if (snap is null || !InBattle(snap.Phase)) continue;
            var serial = cab.Serial ?? OwnSerial(snap.Serial, FolderSerial(cab.Folder));
            foreach (var p in snap.Peers)
            {
                if (serial is not null && string.Equals(p.Serial, serial, StringComparison.Ordinal)) continue;   // never this cab itself
                var sk = SeatKeys.Serial(roomId, p.Serial);
                bySk[sk] = LivePing.Worse(bySk.GetValueOrDefault(sk, LivePing.Unknown), new LivePing(p.Rtt, p.Max, LivePingSource.Game));
            }
        }
        return bySk;
    }

    /// <summary>[2026-11-22] This cab's full serial from its folder alone (config.ini, prefixed like the hook file's
    /// serial of any age). For post-match lookups when the live file may be stale. Never logged.</summary>
    public static string? FolderFullSerial(string folder)
    {
        string? hook = null;
        try
        {
            var path = Path.Combine(folder, FileName);
            if (CabFileIo.ReadShared(path) is { } bytes
                && JsonNode.Parse(System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')) is JsonObject o) hook = Str(o["serial"]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        return OwnSerial(hook, FolderSerial(folder));
    }

    /// <summary>
    /// [2026-11-22] This cab's full PCB serial for its seat key. config.ini [config] serial is the cab's own id but may be
    /// only the short form (e.g. "AbCd", the game prefixes the arcade id: "10000001AbCd"). The hook's top-level
    /// <c>serial</c> is NOT trusted on its own: hook 1.3.0-dev3 writes roster entry 0 there, which in a 2v2 is often
    /// another player (all four cabs claimed a neighbour's seat in the 2026-11-22 cross-server test, so their delay,
    /// stalls and Pacer/Sync pills landed on the wrong rows). The hook serial only lends its prefix.
    /// </summary>
    public static string? OwnSerial(string? hookSerial, string? configSerial)
    {
        var cfg = CleanSerial(configSerial);
        var live = CleanSerial(hookSerial);
        if (cfg is null) return live;
        if (live is null || cfg.Length >= live.Length) return cfg;
        if (live.EndsWith(cfg, StringComparison.Ordinal)) return live;
        return CleanSerial(live[..^cfg.Length] + cfg) ?? cfg;
    }

    /// <summary>Same as <see cref="Collect(uint, IEnumerable{ValueTuple{string, string?}}, DateTimeOffset)"/> from game folder entries.</summary>
    public static Dictionary<string, LivePing> Collect(uint roomId, IEnumerable<GameFolderEntry> folders, DateTimeOffset now) =>
        Collect(roomId, folders.Select(f => (f.Path, (string?)null)), now);

    internal static string? CleanSerial(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim();
        if (t.Length is < 3 or > 31) return null;
        return t.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ? t : null;
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static int? Int(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)) return p;
        return null;
    }
    private static float? Loss(float? v) => v is >= 0f and <= 100f ? v : null;
    private static long? Count(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l is >= 0 and <= 100_000_000 ? l : null;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= 0 && d <= 100_000_000 && d == Math.Floor(d)) return (long)d;
        return null;
    }
    private static float? Float(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (float)d;
        return null;
    }
}
