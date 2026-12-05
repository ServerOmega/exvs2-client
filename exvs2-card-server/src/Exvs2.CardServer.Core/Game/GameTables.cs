using System.Collections.Concurrent;
using System.Text.Json;
using Exvs2.CardServer.Core.Config;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Rsp = Exvs2.CardServer.Protocol.Game.Response.Types;

namespace Exvs2.CardServer.Core.Game;

/// <summary>
/// The boot tables a cab reads before and on the VERSUS MODE select screen: LoadGameData, LoadClassMatch,
/// LoadRankMatch and LoadBlackList. A cab crashed (access violation) right after picking a mode when these lists
/// were empty and the rule values were 0, so every reply carries the full set when the local tables file is present.
///
/// The values live outside the repository as <c>data/gamedata-defaults.json</c> next to the program (docs/EVENT-MODE.md).
/// They were captured on the wire from the previous card server's replies with a black-box client, 2026-11-18; no
/// source was copied. Settings in <c>gameData</c> override them where set. Dates (event window, class schedule, rank
/// season) are computed per day. If the file is missing or unreadable the server keeps running, logs one WARN, and
/// sends incomplete tables (a cab may then crash after picking a mode).
/// [2026-11-22] A Client build may also carry a built-in copy (<see cref="BundledResource"/>), used when no file is there.
/// </summary>
public static class GameTables
{
    /// <summary>The version the local tables were captured with. Config values of 0 or 1 (the old placeholder) mean "use this".</summary>
    public const uint BuiltInVersion = 8;

    /// <summary>File name of the local tables, under <c>data/</c> next to the program.</summary>
    public const string FileName = "gamedata-defaults.json";

    /// <summary><c>data/gamedata-defaults.json</c> next to the program (or the test host).</summary>
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "data", FileName);

    /// <summary>
    /// [2026-11-22] Logical name of the built-in copy. It is embedded at build time from a file outside the repository
    /// (MSBuild property <c>Exvs2GameTables</c> / env <c>EXVS2_GAME_TABLES</c>, see docs/EVENT-MODE.md); a build without
    /// that file has no built-in copy. The repository never holds the values.
    /// </summary>
    public const string BundledResource = "Exvs2.GameTables.Bundled.json";

    /// <summary>
    /// Opens the built-in copy, or null when this build has none. Settable so the test assembly can turn it off (tests
    /// never see the real values); production never changes it.
    /// </summary>
    internal static Func<Stream?>? Bundled { get; set; } = () => typeof(GameTables).Assembly.GetManifestResourceStream(BundledResource);

    /// <summary>True when this build carries a built-in copy of the tables.</summary>
    public static bool HasBundled
    {
        get { using var s = Bundled?.Invoke(); return s is not null; }
    }

    /// <summary>An explicit <c>gameData.tablesPath</c>, or <see cref="DefaultPath"/> when that setting is empty.</summary>
    public static string ResolvePath(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? DefaultPath : Path.GetFullPath(configured);

    /// <summary>Last-write times of the configured and default tables files ("-" when absent).</summary>
    private static string StampOf(string path)
    {
        static string One(string f) { try { return File.Exists(f) ? File.GetLastWriteTimeUtc(f).Ticks + ":" + new FileInfo(f).Length : "-"; } catch (Exception) { return "?"; } }
        return One(path) + "|" + One(DefaultPath);
    }

    private sealed record Loaded
    {
        public string Stamp { get; init; } = "";
        public required bool Ok { get; init; }
        public required string Path { get; init; }
        /// <summary>"file" (the path above), "bundled" (the built-in copy) or "none".</summary>
        public string Source { get; init; } = "none";
        public required Rsp.LoadGameData GameData { get; init; }
        public required Rsp.LoadClassMatch ClassMatch { get; init; }
        public required Rsp.LoadRankMatch RankMatch { get; init; }
        public required Rsp.LoadBlackList BlackList { get; init; }
    }

    private static readonly ConcurrentDictionary<string, Lazy<Loaded>> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> Warned = new(StringComparer.Ordinal);
    private static readonly JsonParser Parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    /// <summary>Load (or reuse) the tables for this config and log one WARN if they are missing. Safe to call at startup.</summary>
    public static bool Ensure(ServerConfig cfg, ILogger? log = null) => Load(cfg.GameData.TablesPath, log).Ok;

    public static bool IsAvailable(string? configured, ILogger? log = null) => Load(configured, log).Ok;

    /// <summary>Where the tables in use come from: "file", "bundled" or "none".</summary>
    public static string SourceOf(string? configured) => Load(configured, null).Source;

    /// <summary>True when there is a readable tables file at the configured (or default) path, ignoring the built-in copy.</summary>
    public static bool HasFile(string? configured) => Load(configured, null).Source == "file";

    /// <summary>Drop cached tables so a file that was just added or replaced is read on the next request.</summary>
    public static void ClearCache()
    {
        Cache.Clear();
        Warned.Clear();
        Noted.Clear();
    }

    public static uint Version(GameDataConfig g) => g.LoadGameDataVersion <= 1 ? BuiltInVersion : g.LoadGameDataVersion;

    /// <summary>Start of the local day, so dates stay the same across one day's boots.</summary>
    private static long DayStart(DateTimeOffset now, TimeZoneInfo tz) => EventSchedule.LocalDay(now, tz).Start;

    public static Rsp.LoadGameData GameData(ServerConfig cfg, DateTimeOffset now, TimeZoneInfo tz, ILogger? log = null)
    {
        var g = cfg.GameData;
        var d = Load(g.TablesPath, log).GameData.Clone();
        d.LoadGameDataVer = Version(g);
        if (g.TrainingTimeLimitMinutes > 0) d.TrainingTimeLimit = g.TrainingTimeLimitMinutes;
        if (g.ReleaseMobileSuitIds.Count > 0)
        {
            d.ReleaseMsId.Clear(); d.ReleaseMsId.AddRange(g.ReleaseMobileSuitIds);
            d.DisplayableMsId.Clear(); d.DisplayableMsId.AddRange(g.ReleaseMobileSuitIds);
        }
        if (g.NewMobileSuitIds.Count > 0) { d.NewMsId.Clear(); d.NewMsId.AddRange(g.NewMobileSuitIds); }
        if (g.UpdatedMobileSuitIds.Count > 0) { d.UpdateMsId.Clear(); d.UpdateMsId.AddRange(g.UpdatedMobileSuitIds); }
        if (g.MobileSuitBlocklist.Count > 0) { d.MobileSuitBlocklist.Clear(); d.MobileSuitBlocklist.AddRange(g.MobileSuitBlocklist); }
        d.GpuHealthCheckReportAvailableFlag = false;
        if (EventSchedule.Build(cfg.Event, now, tz) is { } fes) d.FesSetting = fes; else d.FesSetting = null;
        return d;
    }

    public static Rsp.LoadClassMatch ClassMatch(ServerConfig cfg, DateTimeOffset now, TimeZoneInfo tz, ILogger? log = null)
    {
        var c = Load(cfg.GameData.TablesPath, log).ClassMatch.Clone();
        if (cfg.GameData.InitialClassRate > 0) c.InitialRate = cfg.GameData.InitialClassRate;
        // The hour row (0–27, arcade day) is in the tables; add a unix-time row as well, covering this season.
        var start = DayStart(now, tz) - 10 * 86400L;
        c.ClassMatchingTimeSchedule.Add(new Rsp.LoadClassMatch.Types.ClassMatchingTimeSchedule
        {
            StartAt = (ulong)start, EndAt = (ulong)(start + 375 * 86400L), PatternId = c.ClassMatchingTimeSchedule.FirstOrDefault()?.PatternId ?? 1,
        });
        return c;
    }

    /// <summary>[2026-11-25 class-rank] The grade bands this Client sends the cabs in LoadClassMatch (empty when no tables
    /// file is loaded), for showing a grade the cab didn't report.</summary>
    public static IReadOnlyList<Rsp.LoadClassMatch.Types.ClassGradeThreshold> GradeThresholds(string? tablesPath) =>
        Load(tablesPath, null).ClassMatch.GradeThresholds;

    /// <summary>[2026-11-25 class-rank] The loaded LoadClassMatch tables, read-only (grade bands, class change rates).</summary>
    public static Rsp.LoadClassMatch ClassTables(string? tablesPath) => Load(tablesPath, null).ClassMatch;

    public static Rsp.LoadRankMatch RankMatch(DateTimeOffset now, TimeZoneInfo tz, string? tablesPath = null, ILogger? log = null)
    {
        var r = Load(tablesPath, log).RankMatch.Clone();
        var start = DayStart(now, tz) - 10 * 86400L;
        var end = start + 375 * 86400L;
        r.RankMatchSeason.Clear();
        r.RankMatchSeason.Add(new Rsp.LoadRankMatch.Types.RankMatchSeasonInfo { SeasonId = 10, StartDate = (ulong)start, EndDate = (ulong)end, OffEndDate = (ulong)(end + 86400) });
        return r;
    }

    public static Rsp.LoadBlackList BlackList(GameDataConfig g, ILogger? log = null)
    {
        var b = Load(g.TablesPath, log).BlackList.Clone();
        if (g.BlacklistThresholdRtt > 0) b.ThresholdDelayedRtt = g.BlacklistThresholdRtt;
        if (g.BlacklistMax > 0) b.MaxBlacklistNum = g.BlacklistMax;
        return b;
    }

    /// <summary>
    /// [2026-11-22] Whether a tables file the operator picked is usable, checked the way <see cref="Read"/> parses it:
    /// each part parses as its reply message and the lists a cab reads on the VERSUS mode select are not empty.
    /// One plain line per problem; empty means usable. Used before a picked file replaces anything.
    /// </summary>
    public static IReadOnlyList<string> Validate(string json)
    {
        var problems = new List<string>();
        JsonElement root;
        try { using var doc = JsonDocument.Parse(json); root = doc.RootElement.Clone(); }
        catch (JsonException) { return new[] { "it isn't valid JSON" }; }
        if (root.ValueKind != JsonValueKind.Object) return new[] { "it isn't a JSON object" };
        T? Part<T>(string name) where T : class, IMessage<T>, new()
        {
            if (!root.TryGetProperty(name, out var p)) { problems.Add(name + " is missing"); return null; }
            try { return Parser.Parse<T>(p.GetRawText()); }
            catch (Exception) { problems.Add(name + " can't be read"); return null; }
        }
        void Need(bool ok, string what) { if (!ok) problems.Add(what); }
        if (Part<Rsp.LoadGameData>("loadGameData") is { } g)
        {
            Need(g.ReleaseMsId.Count > 0, "loadGameData has no suits (release_ms_id)");
            Need(g.FreeMatchingTables.Count > 0, "loadGameData has no free_matching_tables");
            Need(g.OnVsInfo is { RuleTimeLimitFree: > 0 }, "loadGameData has no battle timers (on_vs_info)");
        }
        if (Part<Rsp.LoadClassMatch>("loadClassMatch") is { } c)
        {
            Need(c.GradeThresholds.Count > 0, "loadClassMatch has no grade_thresholds");
            Need(c.ClassMatchingPatternTable.Count > 0, "loadClassMatch has no class_matching_pattern_table");
        }
        if (Part<Rsp.LoadRankMatch>("loadRankMatch") is { } r)
            Need(r.RankMatchActive.Count > 0, "loadRankMatch has no rank_match_active");
        Part<Rsp.LoadBlackList>("loadBlackList");
        return problems;
    }

    /// <summary>
    /// [2026-11-22] Load order: <c>gameData.tablesPath</c> when set, then <c>data/gamedata-defaults.json</c>; when both files
    /// is missing or unreadable, the built-in copy (if this build has one). The WARN is logged only when neither exists.
    /// </summary>
    private static Loaded Load(string? configured, ILogger? log)
    {
        var path = ResolvePath(configured);
        var lazy = Cache.GetOrAdd(path, p => new Lazy<Loaded>(() => ReadChain(p, Bundled, DefaultPath) with { Stamp = StampOf(p) }));
        var loaded = lazy.Value;
        // [2026-11-22] a "not found" (or built-in) result isn't kept once a tables file appears or changes (copied in by
        // hand, or written by an import that didn't clear the cache): drop it and read the file now
        if (loaded.Source != "file" && StampOf(path) != loaded.Stamp)
        {
            Cache.TryRemove(new KeyValuePair<string, Lazy<Loaded>>(path, lazy));
            Warned.TryRemove(path, out _);
            Noted.TryRemove(path, out _);
            loaded = Cache.GetOrAdd(path, p => new Lazy<Loaded>(() => ReadChain(p, Bundled, DefaultPath) with { Stamp = StampOf(p) })).Value;
        }
        if (!loaded.Ok) Warn(path, log);
        else if (loaded.Source == "bundled") Note(path, log);
        return loaded;
    }

    /// <summary>The file at <paramref name="path"/>, else the built-in copy from <paramref name="bundled"/>. Not cached.</summary>
    internal static (bool Ok, string Source, Rsp.LoadGameData GameData, Rsp.LoadClassMatch ClassMatch) ReadForTest(string path, Func<Stream?>? bundled, string? defaultPath = null)
    {
        var l = ReadChain(path, bundled, defaultPath);
        return (l.Ok, l.Source, l.GameData, l.ClassMatch);
    }

    private static Loaded ReadChain(string path, Func<Stream?>? bundled, string? defaultPath = null)
    {
        var file = Read(path);
        if (file.Ok) return file;
        if (defaultPath is not null && !string.Equals(path, defaultPath, StringComparison.Ordinal))
        {
            var local = Read(defaultPath);
            if (local.Ok) return local;
        }
        Stream? s = null;
        try { s = bundled?.Invoke(); } catch (Exception) { s = null; }
        if (s is null) return file;
        using (s)
        {
            string json;
            using (var r = new StreamReader(s)) json = r.ReadToEnd();
            var b = Parse(path, json, "bundled");
            return b.Ok ? b : file;
        }
    }

    private static Loaded Read(string path)
    {
        if (!File.Exists(path)) return Empty(path);
        try { return Parse(path, File.ReadAllText(path), "file"); }
        catch (Exception) { return Empty(path); }
    }

    private static Loaded Parse(string path, string json, string source)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement.Clone();
            var game = PartOrEmpty<Rsp.LoadGameData>(root, "loadGameData");
            var ok = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("loadGameData", out _);
            return new Loaded
            {
                Ok = ok,
                Path = path,
                Source = ok ? source : "none",
                GameData = game,
                ClassMatch = PartOrEmpty<Rsp.LoadClassMatch>(root, "loadClassMatch"),
                RankMatch = PartOrEmpty<Rsp.LoadRankMatch>(root, "loadRankMatch"),
                BlackList = PartOrEmpty<Rsp.LoadBlackList>(root, "loadBlackList"),
            };
        }
        catch (Exception)
        {
            return Empty(path);
        }
    }

    private static Loaded Empty(string path) => new()
    {
        Ok = false,
        Path = path,
        GameData = new Rsp.LoadGameData(),
        ClassMatch = new Rsp.LoadClassMatch(),
        RankMatch = new Rsp.LoadRankMatch(),
        BlackList = new Rsp.LoadBlackList(),
    };

    private static T PartOrEmpty<T>(JsonElement root, string name) where T : IMessage<T>, new()
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var p)) return new T();
        try { return Parser.Parse<T>(p.GetRawText()); }
        catch (Exception) { return new T(); }
    }

    private static readonly ConcurrentDictionary<string, byte> Noted = new(StringComparer.Ordinal);

    private static void Note(string path, ILogger? log)
    {
        if (log is null || !Noted.TryAdd(path, 0)) return;
        log.LogInformation("Using the game data tables built into this Client ({Path} is not there; a file there takes priority).", path);
    }

    private static void Warn(string path, ILogger? log)
    {
        if (log is null) return;
        if (!Warned.TryAdd(path, 0)) return;
        log.LogWarning("Game data tables were not found or could not be read at {Path}, and this build has no built-in copy. Mode-select replies will be incomplete and a cab may crash after picking a mode. Place {File} next to the program under data/ (see docs/EVENT-MODE.md).", path, FileName);
    }
}
