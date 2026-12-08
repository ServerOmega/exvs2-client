using System.Net;
using System.Text.Json;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;
using static Exvs2.CardServer.Tests.ResearchProtocolTests;

namespace Exvs2.CardServer.Tests;

public sealed class ClientResearchTelemetryTests
{
    private static ResearchCabContext Context(string hash = "a") =>
        new("1.2.3+abcdef0", "1.3.6", new string('b', 64), NetcodeFingerprint.Shared, 1, true,
            new string(hash[0], 64), "loaded-dll", "configured", "NA", "wired");

    private static CommittedOnlineResult Result(long card, uint pilot) => new(72, card, Origin + "/match", DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow, new MatchNet.Report(pilot, Room, 0, (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), true, 0, null,
            Array.Empty<MatchNet.Man>(), new MatchNet.Net(3, 4, 0, 2, 8, new[]
            {
                new MatchNet.Peer(Serial, 37, 50, 0.5f),
                new MatchNet.Peer("unmapped-secret-serial", 100, 150, 0.1f),
            }), 2, false));

    [Fact]
    public async Task Fresh_capture_freezes_context_and_uploads_only_own_mapped_numeric_observations()
    {
        await using var c = await TestClient.Start();
        var card = await CurrentRoomTests.MakeCard(c, 990, "PRIVATE-NAME");
        var server = new Server { Pilot = card.Pilot };
        await using var research = new ClientResearchTelemetry(c.Rt, server) { ReadContext = _ => Context() };
        research.MatchStarting(new(card.Pilot, Origin + "/match", 1, 1, 1));
        await research.EnrollPendingAsync();
        research.ResultCommitted(Result(card.Id, card.Pilot) with { IsDuplicate = true });
        Assert.Equal(0, research.Pending);
        research.ReadContext = _ => Context("c");
        research.ResultCommitted(Result(card.Id, card.Pilot));
        research.ResultCommitted(Result(card.Id, card.Pilot));
        Assert.Equal(1, research.Pending);
        var export = ClientLogExport.Plan(c.Rt, new LogExportOptions());
        Assert.DoesNotContain(export.Files, f => f.SourcePath is { } path &&
            (path.EndsWith("research-outbox.json") || path.EndsWith("research-sessions.json") || path.EndsWith("research-consent.json")));
        await research.SendDueAsync();
        var report = Assert.Single(server.Reports);
        Assert.Equal("complete", report["outcome"]!.GetValue<string>());
        Assert.Equal("game-result", report["endSource"]!.GetValue<string>());
        Assert.Equal("result-snapshot", report["delayCoverage"]!.GetValue<string>());
        Assert.Equal("game-result", report["delayMeasurementSource"]!.GetValue<string>());
        Assert.Equal(3, report["inputDelayFrames"]!.GetValue<int>());
        Assert.Equal(8, report["stallFrames"]!.GetValue<int>());
        var link = Assert.Single(report["links"]!.AsArray());
        Assert.Equal(Peer, link!["peerSeatId"]!.GetValue<string>());
        Assert.Equal(37, link["rttMs"]!.GetValue<int>());
        Assert.Null(link["lossSnapshotPercent"]);
        Assert.Null(report["delayMeanFrames"]);
        Assert.Equal(new string('a', 64), report["cohort"]!["settingsSha256"]!.GetValue<string>());
        Assert.True(report["cohort"]!["configurationChanged"]!.GetValue<bool>());
        Assert.Equal("mixed", report["cohort"]!["configurationSource"]!.GetValue<string>());
        var raw = report.ToJsonString();
        foreach (var forbidden in new[] { Serial, "unmapped-secret-serial", "PRIVATE-NAME", "\"pilotId\"", "\"cardId\"", "\"roomId\"", "\"pk\"", "\"sk\"", "uploadToken" })
            Assert.DoesNotContain(forbidden, raw);
        Assert.Equal(0, research.Pending);
    }

    [Fact]
    public async Task Failure_and_closed_capture_remain_unknown_without_invented_duration_or_network_totals()
    {
        await using var c = await TestClient.Start();
        var card = await CurrentRoomTests.MakeCard(c, 991, "PRIVATE");
        var server = new Server { Pilot = card.Pilot };
        await using var research = new ClientResearchTelemetry(c.Rt, server) { ReadContext = _ => Context() };
        research.MatchStarting(new(card.Pilot, Origin + "/match", 1, 1, 1));
        await research.EnrollPendingAsync();
        research.Failed(new FailedBattle(card.Pilot, Room, false, Array.Empty<uint>(), DateTimeOffset.UtcNow));
        await research.SendDueAsync();
        var report = Assert.Single(server.Reports);
        Assert.Equal("unknown", report["outcome"]!.GetValue<string>());
        Assert.Equal("game-failed-battle", report["endSource"]!.GetValue<string>());
        Assert.Null(report["elapsedSeconds"]);
        Assert.Null(report["stallEvents"]);
        Assert.Empty(report["links"]!.AsArray());
    }

    [Fact]
    public async Task Opt_out_purges_and_withdraws_without_backfilling_or_reenabling_saved_false()
    {
        await using var c = await TestClient.Start();
        var card = await CurrentRoomTests.MakeCard(c, 992, "PRIVATE");
        var server = new Server { Pilot = card.Pilot };
        await using var research = new ClientResearchTelemetry(c.Rt, server) { ReadContext = _ => Context() };
        research.MatchStarting(new(card.Pilot, Origin + "/match", 1, 1, 1));
        await research.EnrollPendingAsync();
        research.ResultCommitted(Result(card.Id, card.Pilot));
        Assert.Equal(1, research.Pending);
        await research.SetPreferenceAsync(card.Id, false);
        Assert.Equal(0, research.Pending);
        Assert.Equal(1, server.WithdrawCalls);
        research.MatchStarting(new(card.Pilot, Origin + "/match", 2, 1, 1));
        await research.EnrollPendingAsync();
        await research.SendDueAsync();
        Assert.Empty(server.Reports);
        Assert.Equal(1, server.EnrollCalls);
        await using var reloaded = new ClientResearchTelemetry(c.Rt, new Server { Pilot = card.Pilot });
        Assert.False(reloaded.Preference(card.Id));
        await research.SetPreferenceAsync(card.Id, true);
        research.ResultCommitted(Result(card.Id, card.Pilot));
        Assert.Equal(0, research.Pending);
    }

    [Fact]
    public async Task Old_server_skips_research_and_late_enrollment_cannot_capture_an_ended_match()
    {
        await using var c = await TestClient.Start();
        var card = await CurrentRoomTests.MakeCard(c, 993, "PRIVATE");
        var old = new Server { Supported = false, Pilot = card.Pilot };
        await using (var research = new ClientResearchTelemetry(c.Rt, old) { ReadContext = _ => Context() })
        {
            research.MatchStarting(new(card.Pilot, Origin + "/match", 1, 1, 1));
            await research.EnrollPendingAsync();
            research.MatchStarting(new(card.Pilot, Origin + "/match", 2, 1, 1));
            await research.EnrollPendingAsync();
            Assert.Equal(1, old.DiscoveryCalls);
            Assert.Equal(0, old.EnrollCalls);
            Assert.Equal(0, research.Pending);
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new Server { Pilot = card.Pilot, BeforeSessionReply = async _ => { entered.SetResult(); await release.Task; } };
        await using var next = new ClientResearchTelemetry(c.Rt, late) { ReadContext = _ => Context() };
        next.MatchStarting(new(card.Pilot, Origin + "/match", 3, 1, 1));
        var enrollment = next.EnrollPendingAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        next.ResultCommitted(Result(card.Id, card.Pilot));
        release.SetResult();
        await enrollment;
        Assert.Equal(0, next.Pending);
        await next.SendDueAsync();
        Assert.Empty(late.Reports);
    }

    [Fact]
    public async Task Persisted_open_session_recovers_as_incomplete_with_frozen_context_not_historical_game_data()
    {
        await using var c = await TestClient.Start();
        var card = await CurrentRoomTests.MakeCard(c, 995, "PRIVATE");
        var sessionPath = Path.Combine(c.Data, "research-sessions.json");
        string beforeCrash;
        await using (var first = new ClientResearchTelemetry(c.Rt, new Server { Pilot = card.Pilot }) { ReadContext = _ => Context() })
        {
            first.MatchStarting(new(card.Pilot, Origin + "/match", 1, 1, 1));
            await first.EnrollPendingAsync();
            beforeCrash = File.ReadAllText(sessionPath);
        }
        File.Delete(Path.Combine(c.Data, "research-outbox.json"));
        File.WriteAllText(sessionPath, beforeCrash);
        var server = new Server { Pilot = card.Pilot };
        await using var recovered = new ClientResearchTelemetry(c.Rt, server) { ReadContext = _ => Context("c") };
        recovered.Start();
        var report = await server.Reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("unknown", report["outcome"]!.GetValue<string>());
        Assert.Equal("client-restarted", report["endSource"]!.GetValue<string>());
        Assert.Equal(new string('a', 64), report["cohort"]!["settingsSha256"]!.GetValue<string>());
        Assert.Null(report["elapsedSeconds"]);
        Assert.Equal(0, server.EnrollCalls);
        Assert.Equal(0, server.DiscoveryCalls);
    }

    [Fact]
    public async Task Research_controls_are_owner_only_and_do_not_change_profile_or_normal_room_settings()
    {
        await using var c = await TestClient.Start();
        var card = await CurrentRoomTests.MakeCard(c, 994, "PRIVATE");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/research", new { enabled = false })).StatusCode);
        var fake = FakeCard.Make(994);
        await c.Post("api/card/login", new { accessCode = fake.AccessCode, chipId = fake.ChipId });
        Assert.True((await c.Get("api/card/research"))["enabled"]!.GetValue<bool>());
        await c.Post("api/card/research", new { enabled = false, cardId = card.Id + 1 });
        Assert.False((await c.Get("api/card/research"))["enabled"]!.GetValue<bool>());
        Assert.True(c.Rt.Parity.Share.IsSharing(card.Id));
        Assert.True(c.Rt.Settings.ResearchUploads);
        await c.Post("api/op/research", new { enabled = false });
        Assert.False(c.Rt.Settings.ResearchUploads);
        Assert.False(ClientSettings.Load(c.Data).ResearchUploads);
    }
}
