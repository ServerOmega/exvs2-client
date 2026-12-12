using System.Text.Json;
using System.IO.Compression;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class PostMatchDiagnosticsTests
{
    private sealed class Capture : ILogger
    {
        public readonly List<Dictionary<string, object?>> Entries = new();
        public bool Throw { get; set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (!format(state, error).StartsWith("Post-match observation", StringComparison.Ordinal)) return;
            if (Throw) throw new InvalidOperationException("Diagnostic sink unavailable");
            Entries.Add(((IEnumerable<KeyValuePair<string, object?>>)state!).Where(x => x.Key != "{OriginalFormat}").ToDictionary(x => x.Key, x => x.Value));
        }
    }

    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-12T05:55:16Z");
    private static Request Result(uint room = 123) => new()
    {
        Type = MethodType.MthdSaveVsmOnResult,
        SaveVsmOnResult = new()
        {
            PilotId = 2123456789, SessionId = "PRIVATE-SESSION", ShuffleFlag = false,
            Result = new()
            {
                RoomId = room, PlayedAt = 42, OnlineMatchingMode = OnlineMatchingMode.OmmPrivate,
                WinFlag = true, ConsecutiveWin = 2, InstantTeamFlag = false, PartnerRecruitFlag = false,
                Partner = new() { PilotId = 2123456790, CpuFlag = 0, LocId = "PRIVATE-CONTACT" },
            },
        },
    };
    private static Response Ok() => new() { Error = Error.Success };

    [Fact]
    public void Actual_fields_and_followup_requests_share_only_process_local_correlation()
    {
        var tracker = new PostMatchDiagnostics();
        var log = new Capture();
        tracker.Observe(Result(), Ok(), "PRIVATE-PCB", At, log);
        var first = Assert.Single(log.Entries);
        Assert.Equal(123u, first["RoomId"]);
        Assert.Equal(5, first["MatchingMode"]);
        Assert.Equal(true, first["Win"]);
        Assert.Equal(false, first["Shuffle"]);
        Assert.Equal(2u, first["ConsecutiveWin"]);
        Assert.Equal(true, first["PartnerPresent"]);
        Assert.Equal(0u, first["PartnerCpuFlag"]);
        Assert.Equal(false, first["TagTeamPresent"]);
        Assert.Equal(new[]
        {
            "AfterResultMs", "BodyPresent", "ChargeItems", "CommunicationPeers", "ConsecutiveWin",
            "DiagnosticBoot", "DiagnosticCab", "DiagnosticEpisode", "DiagnosticRun", "DiagnosticSession",
            "FoundPlayer", "InstantTeam", "MatchingMode", "PartnerCpuFlag", "PartnerPresent", "PartnerRecruit",
            "ReceivedUtc", "ResponseError", "RoomId", "Shuffle", "TagTeamPresent", "Transition", "Win",
        }, first.Keys.Order().ToArray());
        tracker.Observe(new FakeCab().RegisterPcb(), Ok(), "PRIVATE-PCB", At.AddSeconds(29), log);
        tracker.Observe(new Request { Type = MethodType.MthdPreLoadCard, PreLoadCard = new() },
            new Response { Error = Error.Success, PreLoadCard = new() { SessionId = "NEW-PRIVATE-SESSION" } },
            "PRIVATE-PCB", At.AddSeconds(42), log);
        var boot = log.Entries[1];
        var preload = log.Entries[2];
        Assert.Equal(first["DiagnosticRun"], boot["DiagnosticRun"]);
        Assert.Equal(first["DiagnosticCab"], preload["DiagnosticCab"]);
        Assert.Equal(first["DiagnosticEpisode"], preload["DiagnosticEpisode"]);
        Assert.Equal(1, boot["DiagnosticBoot"]);
        Assert.Equal(1, preload["DiagnosticSession"]);
        Assert.Equal(42000L, preload["AfterResultMs"]);
        Assert.Equal("card-preload", preload["Transition"]);
        Assert.Null(preload["Win"]);
        var text = JsonSerializer.Serialize(log.Entries);
        Assert.DoesNotContain("PRIVATE", text);
        Assert.DoesNotContain("2123456789", text);
        Assert.DoesNotContain("2123456790", text);
        tracker.Observe(new Request { Type = MethodType.MthdPreLoadCard, PreLoadCard = new() },
            new Response { Error = Error.Success, PreLoadCard = new() { SessionId = "ANOTHER-PRIVATE-SESSION" } },
            "PRIVATE-PCB", At.AddSeconds(50), log);
        Assert.Equal(2, log.Entries.Last()["DiagnosticSession"]);
    }

    [Fact]
    public void Omitted_flags_are_null_not_false_and_observations_are_bounded()
    {
        var tracker = new PostMatchDiagnostics();
        var log = new Capture();
        var request = Result();
        request.SaveVsmOnResult.ClearShuffleFlag();
        request.SaveVsmOnResult.Result.ClearWinFlag();
        request.SaveVsmOnResult.Result.Partner = null;
        tracker.Observe(request, Ok(), "cab", At, log);
        Assert.Null(log.Entries[0]["Shuffle"]);
        Assert.Null(log.Entries[0]["Win"]);
        Assert.Null(log.Entries[0]["PartnerCpuFlag"]);
        for (var i = 0; i < 100; i++)
        {
            tracker.Observe(request, Ok(), "cab", At.AddSeconds(1), log);
            tracker.Observe(new Request { Type = MethodType.MthdCheckCommunication }, Ok(), "cab", At.AddSeconds(2), log);
        }
        Assert.Equal(2, log.Entries.Count);
        Assert.Equal(false, log.Entries[1]["BodyPresent"]);
        Assert.Null(log.Entries[1]["FoundPlayer"]);
        tracker.Observe(new Request { Type = MethodType.MthdCheckCommunication, CheckCommunication = new() { FoundPlayerFlag = false } },
            Ok(), "cab", At.AddSeconds(3), log);
        Assert.Equal(false, log.Entries.Last()["FoundPlayer"]);
        tracker.Observe(new Request { Type = MethodType.MthdLoadCard }, Ok(), "other-cab", At.AddSeconds(4), log);
        Assert.Equal(3, log.Entries.Count);
        tracker.Observe(new Request { Type = MethodType.MthdLoadCard }, Ok(), "cab", At + PostMatchDiagnostics.Window + TimeSpan.FromSeconds(1), log);
        Assert.Equal(3, log.Entries.Count);
    }

    [Fact]
    public void A_late_retry_of_an_earlier_result_does_not_replace_the_latest_episode()
    {
        var tracker = new PostMatchDiagnostics();
        var log = new Capture();
        tracker.Observe(Result(), Ok(), "cab", At, log);
        tracker.Observe(Result(124), Ok(), "cab", At.AddSeconds(60), log);
        tracker.Observe(Result(), Ok(), "cab", At.AddSeconds(70), log);
        tracker.Observe(new FakeCab().Charge(), Ok(), "cab", At.AddSeconds(75), log);
        Assert.Equal(3, log.Entries.Count);
        Assert.Equal(124u, log.Entries.Last()["RoomId"]);
        Assert.Equal(15000L, log.Entries.Last()["AfterResultMs"]);
    }

    [Fact]
    public void Failed_and_waiting_practice_results_do_not_start_a_postmatch_episode()
    {
        var tracker = new PostMatchDiagnostics();
        var log = new Capture();
        tracker.Observe(Result(), new Response { Error = Error.ErrServer }, "cab", At, log);
        tracker.Observe(Result(GameService.WaitingPracticeRoomBase), Ok(), "cab", At, log);
        tracker.Observe(new FakeCab().Charge(), Ok(), "cab", At.AddSeconds(1), log);
        Assert.Empty(log.Entries);
        for (var i = 0; i < PostMatchDiagnostics.MaxCabs + 5; i++)
            tracker.Observe(Result(), Ok(), "cab" + i, At, log);
        Assert.InRange(log.Entries.Count, 1, PostMatchDiagnostics.MaxCabs);
    }

    [Fact]
    public void Cabinet_contexts_are_isolated_and_repeated_boots_cannot_spam_an_episode()
    {
        var tracker = new PostMatchDiagnostics();
        var log = new Capture();
        tracker.Observe(Result(), Ok(), "", At, log);
        Assert.Empty(log.Entries);
        tracker.Observe(Result(), Ok(), "cab-one", At, log);
        tracker.Observe(Result(124), Ok(), "cab-two", At, log);
        Assert.NotEqual(log.Entries[0]["DiagnosticCab"], log.Entries[1]["DiagnosticCab"]);
        tracker.Observe(new Request { Type = MethodType.MthdLoadCard }, new Response { Error = Error.ErrServer }, "cab-two", At.AddSeconds(1), log);
        Assert.Equal(124u, log.Entries.Last()["RoomId"]);
        Assert.Equal("ErrServer", log.Entries.Last()["ResponseError"]);
        for (var i = 0; i < 30; i++) tracker.Observe(new FakeCab().RegisterPcb(), Ok(), "cab-one", At.AddSeconds(2), log);
        Assert.Equal(16, log.Entries.Count(x => Equals(x["DiagnosticCab"], log.Entries[0]["DiagnosticCab"])));
    }

    [Fact]
    public async Task Actual_endpoint_logs_result_then_reentry_and_existing_export_retains_safe_fields()
    {
        await using var server = await TestServer.Start();
        var cab = new FakeCab("PRIVATE-PCB-SERIAL");
        var (session, pilot) = await cab.Login(server, FakeCard.Make(87));
        var request = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmPrivate, 42, teamId: 99);
        request.SaveVsmOnResult.Result.RoomId = 123;
        Assert.Equal(Error.Success, (await server.Send(request)).Error);
        Assert.Equal(Error.Success, (await server.Send(cab.Charge())).Error);
        var lines = server.AllLogs().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(x => x.Contains("Post-match observation", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, lines.Length);
        using var entry = JsonDocument.Parse(lines[0]);
        Assert.Equal(123u, entry.RootElement.GetProperty("roomId").GetUInt32());
        Assert.Equal("online-result", entry.RootElement.GetProperty("transition").GetString());
        Assert.Contains("not button choice or receipt", lines[0]);
        var redacted = Exvs2.CardServer.Web.LogExportRedactor.Text(lines[0], true);
        Assert.Contains("online-result", redacted);
        Assert.Contains("\"roomId\":123", redacted);
        Assert.DoesNotContain(cab.Serial, redacted);
        Assert.DoesNotContain(session, redacted);
        Assert.DoesNotContain(pilot.ToString(), redacted);
        var exportDir = Path.Combine(server.Dir, "postmatch-export");
        Directory.CreateDirectory(Path.Combine(exportDir, "logs"));
        File.WriteAllLines(Path.Combine(exportDir, "logs", "cardserver-20261212.jsonl"), lines);
        var configPath = Path.Combine(exportDir, "cardserver.json");
        File.WriteAllText(configPath, """{"password":"PRIVATE-PASSWORD"}""");
        var feed = new[] { new LogLine(1, At, "info", "game", "Post-match observation fixture") };
        var options = new LogExportOptions { Range = "all", RedactIps = true, MaxMb = 10 };
        var plan = ClientLogExport.BuildPlan(exportDir, configPath, Array.Empty<LogExportCab>(), feed, options, "postmatch fixture", DateTimeOffset.UtcNow);
        using var archive = new ZipArchive(new MemoryStream(ClientLogExport.ZipWithFeed(plan, options, "")), ZipArchiveMode.Read);
        using var reader = new StreamReader(archive.GetEntry("logs/cardserver-20261212.jsonl")!.Open());
        var exported = await reader.ReadToEndAsync();
        Assert.Contains("\"transition\":\"online-result\"", exported);
        Assert.Contains("\"roomId\":123", exported);
        Assert.Contains("\"transition\":\"charge\"", exported);
        Assert.Contains("\"diagnosticRun\":", exported);
        Assert.Contains("\"diagnosticSession\":", exported);
        Assert.DoesNotContain(cab.Serial, exported);
        Assert.DoesNotContain(session, exported);
    }

    [Fact]
    public async Task Throwing_diagnostic_logger_cannot_fail_successful_result_or_reentry()
    {
        await using var server = await TestServer.Start();
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(server, FakeCard.Make(88));
        var game = new GameService(server.Ctx.Cards, server.Ctx.Config, server.Ctx.Rooms, new Capture { Throw = true });
        var request = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmPrivate, 42);
        request.SaveVsmOnResult.Result.RoomId = 123;
        var response = await game.HandleAsync(request, default);
        Assert.Equal(Error.Success, Response.Parser.ParseFrom(response.ToByteArray()).Error);
        var boot = await game.HandleAsync(cab.RegisterPcb(), default);
        Assert.Equal(Error.Success, boot.Error);
        Assert.NotNull(boot.RegisterPcb);
    }
}
