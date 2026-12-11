using System.IO.Compression;
using System.Text.Json;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class EventResponseDiagnosticsTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Entry(LogLevel Level, string Text, Dictionary<string, object?> Fields);
    private sealed class CaptureLogger : ILogger
    {
        public List<Entry> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            var fields = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.Where(p => p.Key != "{OriginalFormat}").ToDictionary(p => p.Key, p => p.Value)
                : new Dictionary<string, object?>();
            Entries.Add(new(level, format(state, error), fields));
        }
    }

    private static Entry Schedule(CaptureLogger log) => Assert.Single(log.Entries, e => e.Text.StartsWith("Generated LoadGameData event schedule", StringComparison.Ordinal));

    private sealed class ThrowingDiagnosticLogger : ILogger
    {
        public int Attempts { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (!format(state, error).StartsWith("Generated ", StringComparison.Ordinal)) return;
            Attempts++;
            throw new InvalidOperationException("Diagnostic logger unavailable");
        }
    }

    [Theory]
    [InlineData(MethodType.MthdLoadGameData)]
    [InlineData(MethodType.MthdCheckTime)]
    public async Task Diagnostic_logger_failure_preserves_the_final_serializable_response(MethodType method)
    {
        await using var server = await TestServer.Start(TestServer.BaseConfig());
        var clock = new Clock(DateTimeOffset.Parse("2026-12-10T07:17:41Z"));
        var logger = new ThrowingDiagnosticLogger();
        var game = new GameService(server.Ctx.Cards, server.Ctx.Config, server.Ctx.Rooms, logger, clock);
        var baseline = new GameService(server.Ctx.Cards, server.Ctx.Config, server.Ctx.Rooms, new CaptureLogger(), clock);
        var request = new FakeCab().R(method);
        var expected = await baseline.HandleAsync(request, default);
        var actual = await game.HandleAsync(request, default);
        Assert.Equal(Error.Success, actual.Error);
        Assert.Equal(expected.ToByteArray(), actual.ToByteArray());
        Assert.Equal(1, logger.Attempts);
    }

    [Fact]
    public async Task Normal_game_endpoint_persists_the_same_event_values_as_its_protobuf_reply()
    {
        var cfg = TestServer.BaseConfig();
        cfg.TimeZone = "America/Denver";
        await using var server = await TestServer.Start(cfg);
        var request = new FakeCab().R(MethodType.MthdLoadGameData);
        request.PcbSerial = "PRIVATE-CAB-SERIAL";
        var response = await server.Send(request);
        var line = Assert.Single(server.AllLogs().Split('\n', StringSplitOptions.RemoveEmptyEntries),
            entry => entry.Contains("Generated LoadGameData event schedule", StringComparison.Ordinal));
        using var entry = JsonDocument.Parse(line);
        var actual = entry.RootElement;
        var fes = response.LoadGameData.FesSetting;
        Assert.True(actual.GetProperty("fesPresent").GetBoolean());
        Assert.Equal(fes.RuleType, actual.GetProperty("ruleType").GetUInt32());
        Assert.Equal(fes.StartDate, actual.GetProperty("startDate").GetUInt64());
        Assert.Equal(fes.EndDate, actual.GetProperty("endDate").GetUInt64());
        Assert.Equal(fes.PlayableStartDate, actual.GetProperty("playableStartDate").GetUInt64());
        Assert.Equal(fes.PlayableEndDate, actual.GetProperty("playableEndDate").GetUInt64());
        Assert.Equal(response.LoadGameData.LoadGameDataVer, actual.GetProperty("loadGameDataVersion").GetUInt32());
        Assert.DoesNotContain(request.PcbSerial, line);
        Assert.DoesNotContain("pcb", line, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Diagnostics_describe_the_final_serializable_response_including_disabled_events(bool enabled)
    {
        var cfg = TestServer.BaseConfig();
        cfg.TimeZone = "America/Denver";
        cfg.Event.Enabled = enabled;
        cfg.Event.FixedRule = "oneOnOneAllCost";
        cfg.GameData.LoadGameDataVersion = 42;
        cfg.GameData.SpotText = "PRIVATE-GAME-TEXT";
        await using var server = await TestServer.Start(cfg);
        var clock = new Clock(DateTimeOffset.Parse("2026-12-10T07:17:41Z"));
        var log = new CaptureLogger();
        var game = new GameService(server.Ctx.Cards, server.Ctx.Config, server.Ctx.Rooms, log, clock);
        var request = new FakeCab().R(MethodType.MthdLoadGameData);
        request.PcbSerial = "PRIVATE-CAB-SERIAL";
        var response = await game.HandleAsync(request, default);
        var wire = Response.Parser.ParseFrom(response.ToByteArray());
        var entry = Schedule(log);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("(not receipt)", entry.Text);
        Assert.Equal(enabled, entry.Fields["FesPresent"]);
        Assert.Equal(wire.LoadGameData.LoadGameDataVer, entry.Fields["LoadGameDataVersion"]);
        Assert.Equal(wire.LoadGameData.FesSetting?.RuleType, entry.Fields["RuleType"]);
        Assert.Equal(wire.LoadGameData.FesSetting?.StartDate, entry.Fields["StartDate"]);
        Assert.Equal(wire.LoadGameData.FesSetting?.EndDate, entry.Fields["EndDate"]);
        Assert.Equal(wire.LoadGameData.FesSetting?.PlayableStartDate, entry.Fields["PlayableStartDate"]);
        Assert.Equal(wire.LoadGameData.FesSetting?.PlayableEndDate, entry.Fields["PlayableEndDate"]);
        if (!enabled)
        {
            Assert.Null(wire.LoadGameData.FesSetting);
            Assert.Null(entry.Fields["RuleType"]);
            Assert.Null(entry.Fields["StartDate"]);
        }
        Assert.Equal(clock.Now, DateTimeOffset.Parse((string)entry.Fields["GeneratedUtc"]!));
        Assert.Equal(clock.Now, DateTimeOffset.Parse((string)entry.Fields["LocalTime"]!));
        Assert.Equal(TimeSpan.FromHours(-7), DateTimeOffset.Parse((string)entry.Fields["LocalTime"]!).Offset);
        Assert.Equal(EventSchedule.Zone(cfg.TimeZone).Id, entry.Fields["TimeZone"]);
        Assert.DoesNotContain(request.PcbSerial, entry.Text);
        Assert.DoesNotContain(cfg.GameData.SpotText, entry.Text);
        Assert.Equal(new[]
        {
            "EndDate", "FesPresent", "GeneratedUtc", "LoadGameDataVersion", "LocalTime",
            "PlayableEndDate", "PlayableStartDate", "RuleType", "StartDate", "TimeZone",
        }, entry.Fields.Keys.Order().ToArray());
    }

    [Fact]
    public async Task Clock_and_event_diagnostics_follow_the_actual_response_across_local_midnight()
    {
        var cfg = TestServer.BaseConfig();
        cfg.TimeZone = "America/Denver";
        await using var server = await TestServer.Start(cfg);
        var clock = new Clock(DateTimeOffset.Parse("2026-12-10T06:59:52Z"));
        var log = new CaptureLogger();
        var game = new GameService(server.Ctx.Cards, server.Ctx.Config, server.Ctx.Rooms, log, clock);
        var cab = new FakeCab();
        var first = await game.HandleAsync(cab.R(MethodType.MthdLoadGameData), default);
        var firstEntry = Schedule(log);
        Assert.Equal(7, (long)first.LoadGameData.FesSetting.EndDate - clock.Now.ToUnixTimeSeconds());
        log.Entries.Clear();
        clock.Now = DateTimeOffset.Parse("2026-12-10T07:00:01Z");
        var second = await game.HandleAsync(cab.R(MethodType.MthdLoadGameData), default);
        var secondEntry = Schedule(log);
        Assert.Equal(first.LoadGameData.FesSetting.EndDate + 1, second.LoadGameData.FesSetting.StartDate);
        Assert.Equal(second.LoadGameData.FesSetting.StartDate, secondEntry.Fields["PlayableStartDate"]);
        Assert.NotEqual(firstEntry.Fields["StartDate"], secondEntry.Fields["StartDate"]);
        var check = await game.HandleAsync(cab.R(MethodType.MthdCheckTime), default);
        var checkEntry = Assert.Single(log.Entries, e => e.Text.StartsWith("Generated CheckTime response", StringComparison.Ordinal));
        Assert.Equal(check.CheckTime.At, checkEntry.Fields["CheckTimeAt"]);
        Assert.Equal((ulong)clock.Now.ToUnixTimeSeconds(), checkEntry.Fields["CheckTimeAt"]);
        Assert.Contains("(not receipt)", checkEntry.Text);
        var count = log.Entries.Count;
        await game.HandleAsync(cab.R(MethodType.MthdPing), default);
        Assert.Equal(count, log.Entries.Count);
    }

    [Theory]
    [InlineData(true, "2026-12-10T06:59:52Z")]
    [InlineData(true, "2026-12-10T07:00:01Z")]
    [InlineData(false, "2026-12-10T07:17:41Z")]
    public async Task Existing_log_export_keeps_generated_schedule_fields_and_still_redacts_private_values(bool enabled, string now)
    {
        var cfg = TestServer.BaseConfig();
        cfg.TimeZone = "America/Denver";
        cfg.Event.Enabled = enabled;
        cfg.Matchmaking.Label = "PRIVATE-MATCHMAKER-LABEL";
        await using var server = await TestServer.Start(cfg);
        var clock = new Clock(DateTimeOffset.Parse(now));
        var log = new CaptureLogger();
        var game = new GameService(server.Ctx.Cards, server.Ctx.Config, server.Ctx.Rooms, log, clock);
        await game.HandleAsync(new FakeCab().R(MethodType.MthdLoadGameData), default);
        await game.HandleAsync(new FakeCab().R(MethodType.MthdCheckTime), default);
        var schedule = Schedule(log);
        var exportDir = Path.Combine(server.Dir, "export-fixture");
        Directory.CreateDirectory(exportDir);
        var configPath = Path.Combine(exportDir, "cardserver.json");
        File.WriteAllText(configPath, """{"timeZone":"America/Denver","password":"PRIVATE-CONFIG-PASSWORD","tagSecret":"PRIVATE-CONFIG-KEY"}""");
        var logDir = Path.Combine(exportDir, "logs");
        Directory.CreateDirectory(logDir);
        var lines = log.Entries.Where(e => e.Text.StartsWith("Generated ", StringComparison.Ordinal)).Select(e =>
            JsonSerializer.Serialize(new { t = clock.Now.ToString("O"), msg = e.Text, fields = e.Fields })).ToList();
        lines.Add(JsonSerializer.Serialize(new { t = clock.Now.ToString("O"), msg = "token=PRIVATE-LOG-TOKEN peer 203.0.113.1" }));
        File.WriteAllLines(Path.Combine(logDir, "cardserver-20261210.jsonl"), lines);
        var feed = log.Entries.Select((e, i) => new LogLine(i, clock.Now, "info", "game", e.Text)).ToArray();
        var options = new LogExportOptions { Range = "all", RedactIps = true, MaxMb = 10 };
        var plan = ClientLogExport.BuildPlan(exportDir, configPath, Array.Empty<LogExportCab>(), feed, options, "diagnostic fixture", clock.Now);
        var feedText = string.Join("\n", feed.Select(e => e.Text));
        var zip = ClientLogExport.ZipWithFeed(plan, options, feedText);
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        string Read(string path)
        {
            using var reader = new StreamReader(archive.GetEntry(path)!.Open());
            return reader.ReadToEnd();
        }
        var exportedFeed = Read("client/log-feed.txt");
        var exportedLog = Read("logs/cardserver-20261210.jsonl");
        Assert.Contains(schedule.Text, exportedFeed);
        foreach (var field in new[] { "FesPresent", "RuleType", "StartDate", "EndDate", "PlayableStartDate", "PlayableEndDate", "LoadGameDataVersion" })
            Assert.Contains("\"" + field + "\":", exportedLog);
        var exportedScheduleLine = Assert.Single(exportedLog.Split('\n', StringSplitOptions.RemoveEmptyEntries),
            line => line.Contains("Generated LoadGameData event schedule", StringComparison.Ordinal));
        using var exportedSchedule = JsonDocument.Parse(exportedScheduleLine);
        Assert.Equal(JsonSerializer.Serialize(schedule.Fields), exportedSchedule.RootElement.GetProperty("fields").GetRawText());
        Assert.Contains("\"CheckTimeAt\":", exportedLog);
        Assert.Contains("not receipt", exportedLog);
        var all = exportedFeed + exportedLog + Read("config/cardserver.json");
        Assert.DoesNotContain("PRIVATE-CONFIG-PASSWORD", all);
        Assert.DoesNotContain("PRIVATE-CONFIG-KEY", all);
        Assert.DoesNotContain("PRIVATE-LOG-TOKEN", all);
        Assert.DoesNotContain("203.0.113.1", all);
        Assert.DoesNotContain("PRIVATE-MATCHMAKER-LABEL", all);
        Assert.Contains(LogExportRedactor.Secret, all);
    }
}
