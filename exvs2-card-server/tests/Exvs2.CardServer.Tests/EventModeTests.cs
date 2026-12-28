using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Microsoft.Extensions.Logging;
using Rsp = Exvs2.CardServer.Protocol.Game.Response.Types;

namespace Exvs2.CardServer.Tests;

/// <summary>EVENT mode, the mode-select tables (crash fix), card starting values, partial warnings and the cab crash watcher.</summary>
public class EventModeTests
{
    private static readonly TimeZoneInfo Pt = EventSchedule.Zone("America/Los_Angeles");
    // Wednesday 2026-11-18 21:48 PT.
    private static readonly DateTimeOffset WedNight = new(2026, 11, 19, 5, 48, 0, TimeSpan.Zero);

    // ---------------------------------------------------------------- event window

    [Theory]
    [InlineData(16, 1u)] [InlineData(17, 2u)] [InlineData(18, 4u)] [InlineData(19, 5u)] [InlineData(20, 10u)] [InlineData(21, 7u)] [InlineData(22, 6u)]
    public void Default_event_follows_the_weekday_rotation(int novDay, uint rule)
    {
        var noonPt = new DateTimeOffset(2026, 11, novDay, 20, 0, 0, TimeSpan.Zero);
        var configs = new[]
        {
            new EventConfig(),
            JsonSerializer.Deserialize<ServerConfig>("{}", ServerConfig.JsonOptions)!.Event,
            JsonSerializer.Deserialize<ServerConfig>(ConfigLoader.StarterJson(), ServerConfig.JsonOptions)!.Event,
        };
        var (start, end, _) = EventSchedule.LocalDay(noonPt, Pt);
        foreach (var cfg in configs)
        {
            Assert.Equal("weekly", cfg.Mode);
            var fes = EventSchedule.Build(cfg, noonPt, Pt)!;
            Assert.Equal(rule, fes.RuleType);
            Assert.Equal((ulong)start, fes.StartDate);
            Assert.Equal((ulong)end, fes.EndDate);
            Assert.Equal(fes.StartDate, fes.PlayableStartDate);
            Assert.Equal(fes.EndDate, fes.PlayableEndDate);
        }
    }

    [Fact]
    public void Event_window_is_the_local_day_with_that_days_rule()
    {
        var fes = EventSchedule.Build(new EventConfig { Mode = "weekly" }, WedNight, Pt)!;
        Assert.Equal(4u, fes.RuleType);                          // Wednesday: attack score battle
        Assert.Equal(1794988800ul, fes.StartDate);               // 2026-11-18 00:00 PT (as captured)
        Assert.Equal(1795075199ul, fes.EndDate);                 // 23:59:59 PT
        Assert.Equal(fes.StartDate, fes.PlayableStartDate);
        Assert.Equal(fes.EndDate, fes.PlayableEndDate);
        Assert.Equal(210u, fes.Timer);
        Assert.True(fes.BurstXrossFlag);
        Assert.Empty(fes.MobileSuitBlocklist);
    }

    [Theory]
    [InlineData(16, 1u)] [InlineData(17, 2u)] [InlineData(18, 4u)] [InlineData(19, 5u)] [InlineData(20, 10u)] [InlineData(21, 7u)] [InlineData(22, 6u)]
    public void Weekly_rules_match_the_numbers_seen_on_the_wire(int novDay, uint rule)
    {
        var noonPt = new DateTimeOffset(2026, 11, novDay, 20, 0, 0, TimeSpan.Zero);
        Assert.Equal(rule, EventSchedule.Build(new EventConfig(), noonPt, Pt)!.RuleType);
    }

    [Fact]
    public void Per_rule_blocklists_and_fixed_mode()
    {
        var cfg = new EventConfig { Mode = "fixed", FixedRule = "oneOnOneAllCost" };
        var fes = EventSchedule.Build(cfg, WedNight, Pt)!;
        Assert.Equal(10u, fes.RuleType);
        Assert.Equal(new uint[] { 24, 235, 199, 133, 252 }, fes.MobileSuitBlocklist);
        Assert.Null(EventSchedule.Build(new EventConfig { Enabled = false }, WedNight, Pt));
        Assert.Equal(4u, EventSchedule.Build(new EventConfig { Mode = "fixed", FixedRule = "nonsense" }, WedNight, Pt)!.RuleType);   // falls back
    }

    [Fact]
    public void Day_with_a_clock_change_is_25_hours()
    {
        var (start, end, _) = EventSchedule.LocalDay(new DateTimeOffset(2026, 11, 1, 18, 0, 0, TimeSpan.Zero), Pt);   // DST ends 2026-11-01
        Assert.Equal(25 * 3600 - 1, end - start);
    }


    // ---------------------------------------------------------------- default-event migration

    static EventConfig DailyOneOnOneDefault(int version = 1) => new()
    {
        Enabled = true,
        Mode = "fixed",
        FixedRule = "oneOnOneAllCost",
        Monday = "dualSelect",
        Tuesday = "scoreBattle",
        Wednesday = "attackScoreBattle",
        Thursday = "attackBoost",
        Friday = "oneOnOneAllCost",
        Saturday = "exMugenShooting",
        Sunday = "unlimitedExBurst",
        TimerSeconds = 210,
        BurstXross = true,
        MatchingBorder = 0,
        EventDefaultsVersion = version,
    };

    static EventConfig WeeklyDefault() => new()
    {
        Enabled = true,
        Mode = "weekly",
        FixedRule = "attackScoreBattle",
        Monday = "dualSelect",
        Tuesday = "scoreBattle",
        Wednesday = "attackScoreBattle",
        Thursday = "attackBoost",
        Friday = "oneOnOneAllCost",
        Saturday = "exMugenShooting",
        Sunday = "unlimitedExBurst",
        TimerSeconds = 210,
        BurstXross = true,
        MatchingBorder = 0,
    };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Untouched_daily_one_on_one_default_migrates_to_the_weekday_rotation(int version)
    {
        var c = DailyOneOnOneDefault(version);
        Assert.True(EventConfig.ApplyDefaultMigration(c));
        Assert.Equal("weekly", c.Mode);
        Assert.Equal("attackScoreBattle", c.FixedRule);
        Assert.Equal(EventConfig.CurrentDefaultsVersion, c.EventDefaultsVersion);
        Assert.Equal("dualSelect", c.Monday);
        Assert.Equal("scoreBattle", c.Tuesday);
        Assert.Equal("attackScoreBattle", c.Wednesday);
        Assert.Equal("attackBoost", c.Thursday);
        Assert.Equal("oneOnOneAllCost", c.Friday);
        Assert.Equal("exMugenShooting", c.Saturday);
        Assert.Equal("unlimitedExBurst", c.Sunday);
        Assert.Equal(210u, c.TimerSeconds);
        Assert.True(c.Enabled);
        Assert.True(c.BurstXross);
        Assert.Equal(0u, c.MatchingBorder);
    }

    [Fact]
    public void Untouched_weekly_default_stays_weekly()
    {
        var c = WeeklyDefault();
        Assert.True(EventConfig.ApplyDefaultMigration(c));
        Assert.Equal("weekly", c.Mode);
        Assert.Equal("attackScoreBattle", c.FixedRule);
        Assert.Equal(EventConfig.CurrentDefaultsVersion, c.EventDefaultsVersion);
        Assert.True(EventConfig.MatchesWeeklyDefault(c));
    }

    [Theory]
    [InlineData("timer")]
    [InlineData("off")]
    [InlineData("friday")]
    [InlineData("fixedRule")]
    [InlineData("mode")]
    public void Customized_event_config_is_left_alone_but_gets_the_marker(string what)
    {
        var c = DailyOneOnOneDefault();
        switch (what)
        {
            case "timer": c.TimerSeconds = 180; break;
            case "off": c.Enabled = false; break;
            case "friday": c.Friday = "dualSelect"; break;
            case "fixedRule": c.FixedRule = "scoreBattle"; break;
            case "mode": c.Mode = "weekly"; c.FixedRule = "attackScoreBattle"; break;
        }
        Assert.True(EventConfig.ApplyDefaultMigration(c));
        Assert.Equal(EventConfig.CurrentDefaultsVersion, c.EventDefaultsVersion);
        switch (what)
        {
            case "timer":
                Assert.Equal("fixed", c.Mode);
                Assert.Equal("oneOnOneAllCost", c.FixedRule);
                Assert.Equal(180u, c.TimerSeconds);
                break;
            case "off":
                Assert.False(c.Enabled);
                Assert.Equal("fixed", c.Mode);
                Assert.Equal("oneOnOneAllCost", c.FixedRule);
                break;
            case "friday":
                Assert.Equal("fixed", c.Mode);
                Assert.Equal("oneOnOneAllCost", c.FixedRule);
                Assert.Equal("dualSelect", c.Friday);
                break;
            case "fixedRule":
                Assert.Equal("fixed", c.Mode);
                Assert.Equal("scoreBattle", c.FixedRule);
                break;
            case "mode":
                Assert.Equal("weekly", c.Mode);
                Assert.Equal("attackScoreBattle", c.FixedRule);
                break;
        }
    }

    [Fact]
    public void Marker_stops_a_second_migration()
    {
        var c = DailyOneOnOneDefault();
        Assert.True(EventConfig.ApplyDefaultMigration(c));
        Assert.False(EventConfig.ApplyDefaultMigration(c));
        Assert.Equal("weekly", c.Mode);
        Assert.Equal("attackScoreBattle", c.FixedRule);
        Assert.Equal(EventConfig.CurrentDefaultsVersion, c.EventDefaultsVersion);
    }

    [Fact]
    public void User_who_chooses_daily_one_on_one_after_migration_stays_daily_one_on_one()
    {
        var c = DailyOneOnOneDefault();
        Assert.True(EventConfig.ApplyDefaultMigration(c));
        Assert.Equal("weekly", c.Mode);
        Assert.Equal("attackScoreBattle", c.FixedRule);
        c.Mode = "fixed";
        c.FixedRule = "oneOnOneAllCost";
        Assert.False(EventConfig.ApplyDefaultMigration(c));
        Assert.Equal("fixed", c.Mode);
        Assert.Equal("oneOnOneAllCost", c.FixedRule);
        Assert.Equal(EventConfig.CurrentDefaultsVersion, c.EventDefaultsVersion);
    }

    [Fact]
    public void Fresh_install_uses_the_weekday_rotation()
    {
        var fresh = new EventConfig();
        Assert.Equal("weekly", fresh.Mode);
        Assert.Equal("attackScoreBattle", fresh.FixedRule);
        Assert.Equal(0, fresh.EventDefaultsVersion);
        Assert.True(EventConfig.ApplyDefaultMigration(fresh));
        Assert.Equal("weekly", fresh.Mode);
        Assert.Equal("attackScoreBattle", fresh.FixedRule);
        Assert.Equal(EventConfig.CurrentDefaultsVersion, fresh.EventDefaultsVersion);

        var fromStarter = JsonSerializer.Deserialize<ServerConfig>(ConfigLoader.StarterJson(), ServerConfig.JsonOptions)!.Event;
        Assert.Equal("weekly", fromStarter.Mode);
        Assert.Equal("attackScoreBattle", fromStarter.FixedRule);
        Assert.Equal(EventConfig.CurrentDefaultsVersion, fromStarter.EventDefaultsVersion);
        Assert.False(EventConfig.ApplyDefaultMigration(fromStarter));
    }

    [Fact]
    public void Load_migrates_an_untouched_daily_one_on_one_default_and_saves_the_marker()
    {
        var dir = Directory.CreateTempSubdirectory("exvs2ev-mig-");
        try
        {
            var path = Path.Combine(dir.FullName, "cardserver.json");
            File.WriteAllText(path, """
                { "matchmaking": { "label": "local" },
                  "event": { "enabled": true, "mode": "fixed", "fixedRule": "oneOnOneAllCost", "timerSeconds": 210, "eventDefaultsVersion": 1 } }
                """);
            var lc = ConfigLoader.Load(path);
            Assert.Equal("weekly", lc.Config.Event.Mode);
            Assert.Equal("attackScoreBattle", lc.Config.Event.FixedRule);
            Assert.Equal(EventConfig.CurrentDefaultsVersion, lc.Config.Event.EventDefaultsVersion);
            Assert.Equal("local", lc.Config.Matchmaking.Label);
            var saved = File.ReadAllText(path);
            Assert.Contains("attackScoreBattle", saved, StringComparison.Ordinal);
            Assert.Contains("eventDefaultsVersion", saved, StringComparison.Ordinal);
            Assert.Contains("\"mode\": \"weekly\"", saved, StringComparison.Ordinal);
            var first = saved;
            ConfigLoader.Load(path);
            Assert.Equal(first, File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Load_keeps_a_customized_config_and_saves_only_the_marker()
    {
        var dir = Directory.CreateTempSubdirectory("exvs2ev-custom-");
        try
        {
            var path = Path.Combine(dir.FullName, "cardserver.json");
            File.WriteAllText(path, """
                { "event": { "enabled": true, "mode": "fixed", "fixedRule": "oneOnOneAllCost",
                             "friday": "dualSelect", "timerSeconds": 210, "eventDefaultsVersion": 1 } }
                """);
            var lc = ConfigLoader.Load(path);
            Assert.Equal("fixed", lc.Config.Event.Mode);
            Assert.Equal("oneOnOneAllCost", lc.Config.Event.FixedRule);
            Assert.Equal("dualSelect", lc.Config.Event.Friday);
            Assert.Equal(EventConfig.CurrentDefaultsVersion, lc.Config.Event.EventDefaultsVersion);
            var again = ConfigLoader.Load(path);
            Assert.Equal("fixed", again.Config.Event.Mode);
            Assert.Equal("dualSelect", again.Config.Event.Friday);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void LoadOrCreate_fresh_file_keeps_the_weekday_rotation()
    {
        var dir = Directory.CreateTempSubdirectory("exvs2ev-fresh-");
        try
        {
            var path = Path.Combine(dir.FullName, "cardserver.json");
            var lc = ConfigLoader.LoadOrCreate(path);
            Assert.Equal("weekly", lc.Config.Event.Mode);
            Assert.Equal("attackScoreBattle", lc.Config.Event.FixedRule);
            Assert.Equal(EventConfig.CurrentDefaultsVersion, lc.Config.Event.EventDefaultsVersion);
            var first = File.ReadAllText(path);
            ConfigLoader.LoadOrCreate(path);
            Assert.Equal(first, File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }


    [Fact]
    public void Zone_accepts_windows_and_iana_names_and_never_throws()
    {
        Assert.NotNull(EventSchedule.Zone("Pacific Standard Time"));
        Assert.NotNull(EventSchedule.Zone("America/Los_Angeles"));
        Assert.Equal(TimeZoneInfo.Local, EventSchedule.Zone("Not/AZone"));
    }

    // ---------------------------------------------------------------- crash fix: full mode-select tables

    [Fact]
    public async Task Boot_tables_are_complete_and_event_is_open()
    {
        var tables = Environment.GetEnvironmentVariable("EXVS2_GAMEDATA_DEFAULTS");
        // Tables live outside the repo; the missing-file test covers the fallback. Set EXVS2_GAMEDATA_DEFAULTS to run these checks.
        if (string.IsNullOrWhiteSpace(tables) || !File.Exists(tables)) return;
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var gd = (await s.Send(cab.R(MethodType.MthdLoadGameData))).LoadGameData;
        Assert.NotNull(gd.FesSetting);
        Assert.True(gd.FesSetting.StartDate <= (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() && (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() <= gd.FesSetting.EndDate);
        Assert.Equal(GameTables.BuiltInVersion, gd.LoadGameDataVer);
        Assert.Equal(400, gd.ReleaseMsId.Count);
        Assert.Equal(400, gd.DisplayableMsId.Count);
        Assert.Equal(100, gd.ReleaseGuestNavId.Count);
        Assert.Equal(3, gd.FreeMatchingTables.Count);
        Assert.Equal(10, gd.FreeMatchRankTables.Count);
        Assert.Equal(7, gd.ScoreDisplayInterval.Count);
        Assert.True(gd.OnVsInfo.RuleTimeLimitClass > 0 && gd.OnVsInfo.RuleTimeLimitFree > 0);
        Assert.True(gd.OnVsInfo.RuleDamageLevelTeam > 0 && gd.OnVsInfo.RuleDamageLevelShuffle > 0);
        Assert.True(gd.ScoreBattlePoint.ScoreBattle3000Point > 0);

        var cm = (await s.Send(cab.R(MethodType.MthdLoadClassMatch))).LoadClassMatch;
        Assert.Equal(2, cm.ClassMatchingTimeSchedule.Count);
        Assert.Contains(cm.ClassMatchingTimeSchedule, r => r.StartAt == 0 && r.EndAt == 27);
        Assert.NotEmpty(cm.ClassMatchingPatternTable);
        Assert.NotEmpty(cm.ClassMatchingRequestTable);
        Assert.Equal(16, cm.SearchRatios.SearchRatioSolo.Count);
        Assert.Equal(70, cm.GradeThresholds.Count);
        Assert.True(cm.ConstantRate > 0 && cm.WinScoreCoefficient > 0);

        var rm = (await s.Send(cab.R(MethodType.MthdLoadRankMatch))).LoadRankMatch;
        Assert.Single(rm.RankMatchSeason);
        Assert.NotEmpty(rm.RankMatchActive);
        var bl = (await s.Send(cab.R(MethodType.MthdLoadBlackList))).LoadBlackList;
        Assert.Equal(300u, bl.ThresholdDelayedRtt);
        Assert.Equal(GameTables.BuiltInVersion, (await s.Send(cab.R(MethodType.MthdSaveLog))).SaveLog.LoadGameDataVer);
    }

    [Fact]
    public async Task Event_off_hides_the_event_and_config_overrides_apply()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Event.Enabled = false;
        cfg.GameData.ReleaseMobileSuitIds = new() { 1, 2, 3 };
        cfg.GameData.LoadGameDataVersion = 12;
        cfg.GameData.BlacklistThresholdRtt = 150;
        await using var s = await TestServer.Start(cfg);
        var cab = new FakeCab();
        var gd = (await s.Send(cab.R(MethodType.MthdLoadGameData))).LoadGameData;
        Assert.Null(gd.FesSetting);
        Assert.Equal(new uint[] { 1, 2, 3 }, gd.ReleaseMsId);
        Assert.Equal(new uint[] { 1, 2, 3 }, gd.DisplayableMsId);
        Assert.Equal(12u, gd.LoadGameDataVer);
        Assert.Equal(150u, (await s.Send(cab.R(MethodType.MthdLoadBlackList))).LoadBlackList.ThresholdDelayedRtt);
    }

    [Fact]
    public void Missing_tables_file_warns_once_and_does_not_throw()
    {
        var log = new ListLogger();
        var cfg = new ServerConfig();
        cfg.GameData.TablesPath = Path.Combine(Path.GetTempPath(), "exvs2-no-tables-" + Guid.NewGuid().ToString("n"), GameTables.FileName);
        var gd = GameTables.GameData(cfg, DateTimeOffset.UtcNow, Pt, log);
        Assert.Empty(gd.ReleaseMsId);
        Assert.Empty(gd.FreeMatchingTables);
        Assert.NotNull(gd.FesSetting);   // event window is computed even without the file
        var cm = GameTables.ClassMatch(cfg, DateTimeOffset.UtcNow, Pt, log);
        Assert.DoesNotContain(cm.ClassMatchingTimeSchedule, r => r.StartAt == 0 && r.EndAt == 27);
        var warn = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Warning, warn.Level);
        Assert.Contains("gamedata-defaults.json", warn.Text);
        GameTables.GameData(cfg, DateTimeOffset.UtcNow, Pt, log);
        Assert.Single(log.Lines);   // one WARN per path
    }

    [Fact]
    public void Boot_methods_are_no_longer_partial()
    {
        foreach (var m in new[] { MethodType.MthdLoadGameData, MethodType.MthdLoadClassMatch, MethodType.MthdLoadRankMatch, MethodType.MthdLoadBlackList })
            Assert.Equal(Coverage.Implemented, GameService.Table[m]);
    }

    // ---------------------------------------------------------------- card starting values

    [Fact]
    public async Task New_card_gets_the_starting_values_a_cab_expects()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(7));
        var pre = (await s.Send(cab.PreLoad(FakeCard.Make(7)))).PreLoadCard;
        Assert.Equal(1u, pre.LoadPlayer.ClassIdSolo);
        Assert.Equal(1u, pre.LoadPlayer.ClassIdTeam);
        Assert.Equal(CardDefaults.StartingGp, pre.User.Gp);
        Assert.Equal(2u, pre.User.GamePadStyle);
        var lc = (await s.Send(cab.Load(pre.SessionId, pre.LoadPlayer.PilotId))).LoadCard;
        Assert.NotNull(lc.MobileUserGroup.Gamepad);
        Assert.Equal(3u, lc.MobileUserGroup.Gamepad.AKey);
        Assert.Equal(1u, lc.PilotDataGroup.Training.MstMobileSuitId);
        Assert.Equal(1u, lc.PilotDataGroup.Training.CpuLevel);
        var st = Assert.Single(lc.MobileUserGroup.PlayerSticker);
        Assert.Equal(3, st.Tracker.Count);
    }

    [Fact]
    public void Normalize_fills_only_gaps_and_keeps_real_values()
    {
        var empty = Exvs2.CardServer.Protocol.ProtoRequired.Fill(new Response.Types.LoadCard { PilotDataGroup = new(), MobileUserGroup = new() });
        var filled = CardDefaults.Normalize(null, null, empty);
        Assert.Contains("gamepad", filled); Assert.Contains("training", filled); Assert.Contains("sticker", filled);

        var real = empty.Clone();
        real.MobileUserGroup.Gamepad.AKey = 9;
        real.PilotDataGroup.Training.MstMobileSuitId = 42;
        Assert.Empty(CardDefaults.Normalize(null, null, real));
        Assert.Equal(9u, real.MobileUserGroup.Gamepad.AKey);
        Assert.Equal(42u, real.PilotDataGroup.Training.MstMobileSuitId);

        var p = new Rsp.PreLoadCard.Types.LoadPlayer { ClassIdSolo = 3 };
        CardDefaults.Normalize(p, null, null);
        Assert.Equal(3u, p.ClassIdSolo);
        Assert.Equal(1u, p.ClassIdTeam);
    }

    // ---------------------------------------------------------------- partial warning

    [Fact]
    public void Partial_replies_warn_once_per_method()
    {
        var log = new ListLogger();
        var w = new PartialWarning(new Dictionary<MethodType, Coverage> { [MethodType.MthdSaveVsmResult] = Coverage.Partial, [MethodType.MthdLoadGameData] = Coverage.Implemented });
        Assert.False(new PartialWarning().Once(MethodType.MthdSaveVsmOnResult, log));   // result saves are full replies now
        Assert.True(w.Once(MethodType.MthdSaveVsmResult, log));
        Assert.False(w.Once(MethodType.MthdSaveVsmResult, log));
        Assert.False(w.Once(MethodType.MthdLoadGameData, log));   // implemented: no warning
        var line = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("MthdSaveVsmResult", line.Text);
        Assert.Equal("warn", LogFeed.LevelName(line.Level));
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel l) => true;
        public void Log<TState>(LogLevel l, EventId id, TState st, Exception? ex, Func<TState, Exception?, string> f) => Lines.Add((l, f(st, ex)));
    }

    // ---------------------------------------------------------------- operator settings

    [Fact]
    public void Event_edit_validates_and_saves_only_its_section()
    {
        var next = EventWeb.Apply(new EventConfig(), new EventWeb.EventEdit { Mode = "fixed", FixedRule = "Score Battle", TimerSeconds = 180, Week = new() { ["friday"] = "dualSelect" } });
        Assert.Equal("scoreBattle", next.FixedRule);
        Assert.Equal("dualSelect", next.Friday);
        Assert.Equal(180u, next.TimerSeconds);
        Assert.Throws<Http.ApiException>(() => EventWeb.Apply(new EventConfig(), new EventWeb.EventEdit { FixedRule = "nope" }));
        Assert.Throws<Http.ApiException>(() => EventWeb.Apply(new EventConfig(), new EventWeb.EventEdit { TimerSeconds = 5 }));
        Assert.Throws<Http.ApiException>(() => EventWeb.Apply(new EventConfig(), new EventWeb.EventEdit { Mode = "monthly" }));

        var dir = Directory.CreateTempSubdirectory("exvs2ev-");
        try
        {
            var path = Path.Combine(dir.FullName, "cardserver.json");
            File.WriteAllText(path, "{ // comment\n \"matchmaking\": { \"label\": \"Server A\" }, \"timeZone\": \"Pacific Standard Time\" }");
            EventWeb.Save(path, next);
            var root = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.Equal("Server A", root["matchmaking"]!["label"]!.GetValue<string>());
            Assert.Equal("fixed", root["event"]!["mode"]!.GetValue<string>());
            var loaded = ConfigLoader.Load(path).Config;
            Assert.Equal("scoreBattle", loaded.Event.FixedRule);
        }
        finally { dir.Delete(true); }
    }

    // ---------------------------------------------------------------- crash watcher

    private sealed class FakeProbe : IProcessProbe
    {
        public List<WatchedProc> Procs { get; } = new();
        public Dictionary<int, int?> Codes { get; } = new();
        public Dictionary<int, uint?> Crash { get; } = new();
        public IEnumerable<WatchedProc> Running(string exeName) => Procs.Where(p => Path.GetFileName(p.Path.Replace('\\', '/')).Equals(exeName, StringComparison.OrdinalIgnoreCase)).ToList();
        public void Track(int pid) { }
        public int? ExitCode(int pid) => Codes.GetValueOrDefault(pid);
        public Task<uint?> CrashCodeAsync(int pid, string exePath, DateTime exitedUtc, CancellationToken ct) => Task.FromResult(Crash.GetValueOrDefault(pid));
    }

    [Fact]
    public async Task Cab_crash_is_logged_as_an_error_with_name_time_and_code()
    {
        var root = Directory.CreateTempSubdirectory("exvs2watch-").FullName;
        try
        {
            var p1 = Path.Combine(root, "EXVS2IB_V29"); var p2 = Path.Combine(root, "EXVS2IB_V29_P2"); var other = Path.Combine(root, "OTHER");
            var folders = new List<GameFolderEntry> { new() { Name = "EXVS2IB_V29", Path = p1 }, new() { Name = "EXVS2IB_V29_P2", Path = p2 } };
            var feed = new LogFeed();
            var probe = new FakeProbe();
            var at = new DateTime(2026, 11, 19, 5, 48, 13, DateTimeKind.Utc);
            var w = new CabWatch(() => folders, feed, probe, () => at, Pt);
            probe.Procs.Add(new(100, Path.Combine(p1, "vsac29_Release.exe")));
            probe.Procs.Add(new(200, Path.Combine(p2, "vsac29_Release.exe")));
            probe.Procs.Add(new(300, Path.Combine(other, "vsac29_Release.exe")));     // not a configured folder
            probe.Procs.Add(new(400, Path.Combine(p1, "vsac29_Release_LM.exe")));
            await w.TickAsync();
            Assert.Empty(feed.Since(0));

            probe.Procs.RemoveAll(p => p.Pid is 200 or 300 or 100 or 400);
            probe.Codes[200] = unchecked((int)0xC0000005);
            probe.Codes[100] = 0;
            probe.Codes[400] = 1;
            await w.TickAsync();
            var lines = feed.Since(0);
            Assert.Equal(3, lines.Count);
            var crash = Assert.Single(lines, l => l.Text.Contains("V29_P2"));
            Assert.Equal("error", crash.Level);
            Assert.Equal("Cab 2 (EXVS2IB_V29_P2) crashed at 9:48 PM, exit code 0xC0000005.", crash.Text);
            Assert.Equal("info", Assert.Single(lines, l => l.Text.StartsWith("Cab 1")).Level);
            var lm = Assert.Single(lines, l => l.Text.StartsWith("LM (EXVS2IB_V29)"));
            Assert.Equal("error", lm.Level);
            Assert.Contains("exited unexpectedly", lm.Text);
            Assert.DoesNotContain(lines, l => l.Text.Contains("OTHER"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Unknown_exit_code_uses_the_application_error_record()
    {
        var folders = new List<GameFolderEntry> { new() { Name = "Cab A", Path = "/games/EXVS2IB_V29_P2" } };
        var feed = new LogFeed(); var probe = new FakeProbe();
        var w = new CabWatch(() => folders, feed, probe, () => new DateTime(2026, 11, 19, 5, 49, 14, DateTimeKind.Utc), Pt);
        probe.Procs.Add(new(7, "/games/EXVS2IB_V29_P2/vsac29_Release.exe"));
        await w.TickAsync();
        probe.Procs.Clear(); probe.Crash[7] = 0xC0000005;
        await w.TickAsync();
        var l = Assert.Single(feed.Since(0));
        Assert.Equal("error", l.Level);
        Assert.Equal("Cab A (EXVS2IB_V29_P2) crashed at 9:49 PM, exit code 0xC0000005.", l.Text);

        probe.Procs.Add(new(8, "/games/EXVS2IB_V29_P2/vsac29_Release.exe"));
        await w.TickAsync();
        probe.Procs.Clear();
        await w.TickAsync();
        Assert.Equal("info", feed.Since(l.Seq).Single().Level);   // no code, no record: just "closed"
    }

    [Fact]
    public void Application_error_parser_reads_only_the_code_for_that_process()
    {
        var text = "Event[0]:\n  Log Name: Application\n  Source: Application Error\n  Event ID: 1000\n  Description:\nFaulting application name: vsac29_Release.exe, version: 1.0.0.0\n" +
                   "Exception code: 0xc0000005\nFault offset: 0x00000000DEADBEEF\nFaulting process id: 0x1f40\nFaulting application path: C:\\Games\\EXVS2IB_V29_P2\\vsac29_Release.exe\n" +
                   "Event[1]:\nException code: 0xc0000409\nFaulting process id: 0x10\nFaulting application path: C:\\Games\\EXVS2IB_V29\\vsac29_Release.exe\n";
        Assert.Equal(0xC0000005u, AppErrorParser.Find(text, 0x1f40, @"C:\Games\EXVS2IB_V29_P2\vsac29_Release.exe"));
        Assert.Null(AppErrorParser.Find(text, 0x1f41, @"C:\Games\EXVS2IB_V29_P2\vsac29_Release.exe"));
        Assert.Equal("0xC0000005", CabWatch.Code(unchecked((int)0xC0000005)));
        Assert.Equal("1", CabWatch.Code(1));
    }
}
