using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Web;
using System.Globalization;
using System.IO.Compression;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class ContinueHookLogTests
{
    [Fact]
    public void Reader_emits_only_allowed_labels_and_correct_utc_after_result()
    {
        var path = Path.GetTempFileName();
        try
        {
            var at = DateTimeOffset.Parse("2026-12-13T02:46:06Z");
            var zone = TimeZoneInfo.CreateCustomTimeZone("fixture", TimeSpan.FromHours(-8), "fixture", "fixture");
            File.WriteAllText(path,
                "2026-12-12 18:46:01.000 FastRoomFail diag: mediator shutdown (old)\n" +
                "2026-12-12 18:46:28.606 FastRoomFail diag: mediator shutdown (PRIVATE-CARD-IP)\n" +
                "2026-12-12 18:46:28.709 FastRoomFail: the game is redoing the entry: PRIVATE-SECRET\n" +
                "2026-12-12 18:46:29.000 ClientCard: PRIVATE-CARD\n" +
                "2026-12-12 18:46:30.000 FastRoomFail diag: node tree raw payload\n");
            var result = ContinueHookLog.Read(path, 0, zone, at);
            Assert.Equal(new[] { "mediator-shutdown", "entry-redo" }, result.Observations.Select(x => x.Transition));
            Assert.Equal(DateTimeOffset.Parse("2026-12-13T02:46:28.606Z"), result.Observations[0].At);
            Assert.DoesNotContain("PRIVATE", string.Join(",", result.Observations));
            Assert.Empty(ContinueHookLog.Read(path, result.Offset, zone, at).Observations);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Partial_lines_are_retained_and_empty_files_are_safe()
    {
        var path = Path.GetTempFileName();
        try
        {
            var at = DateTimeOffset.Parse("2026-12-13T02:46:06Z");
            Assert.Empty(ContinueHookLog.Read(path, 0, TimeZoneInfo.Utc, at).Observations);
            File.WriteAllText(path, "2026-12-13 02:46:28.606 FastRoomFail diag: mediator close (");
            Assert.Equal(0, ContinueHookLog.Read(path, 0, TimeZoneInfo.Utc, at).Offset);
            File.AppendAllText(path, "done)\n");
            Assert.Equal("mediator-close", Assert.Single(ContinueHookLog.Read(path, 0, TimeZoneInfo.Utc, at).Observations).Transition);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Oversized_tail_and_reset_report_limited_coverage()
    {
        var path = Path.GetTempFileName();
        try
        {
            var at = DateTimeOffset.Parse("2026-12-13T02:46:06Z");
            File.WriteAllText(path, new string('x', ContinueHookLog.MaxReadBytes + 100) + "\n" +
                "2026-12-13 02:46:28.709 FastRoomFail: the game is redoing the entry: test\n");
            var result = ContinueHookLog.Read(path, 0, TimeZoneInfo.Utc, at);
            Assert.True(result.Truncated);
            Assert.Single(result.Observations);
            File.WriteAllText(path, "2026-12-13 02:46:29.709 FastRoomFail: the game is redoing the entry: test\n");
            Assert.True(ContinueHookLog.Read(path, result.Offset, TimeZoneInfo.Utc, at).Reset);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("ClientCard: secret")]
    [InlineData("FastRoomFail diag: node tree entry leave raw")]
    [InlineData("Continue button pressed")]
    public void Unobserved_buttons_and_raw_hook_payloads_are_not_exported(string line)
        => Assert.Null(ContinueHookLog.Transition(line));

    [Fact]
    public async Task Setting_defaults_on_and_preserves_explicit_opt_out()
    {
        await using var client = await TestClient.Start();
        var before = await client.Get("api/op/settings");
        Assert.True(before["continueHookDiagnostics"]!.GetValue<bool>());
        await client.Post("api/op/settings", new { continueHookDiagnostics = true });
        Assert.True((await client.Get("api/op/settings"))["continueHookDiagnostics"]!.GetValue<bool>());
        await client.Post("api/op/settings", new { continueHookDiagnostics = false });
        Assert.False((await client.Get("api/op/settings"))["continueHookDiagnostics"]!.GetValue<bool>());
        Assert.False(ClientSettings.Load(client.Data).ContinueHookDiagnostics);
    }

    [Fact]
    public async Task Paired_result_collects_sanitized_new_lines_without_changing_hook_settings()
    {
        var (client, _) = await ParityWebTests.Start();
        await using var lifetime = client;
        var folder = ParityFixtures.GameFolderOnline(client.Dir, "cab");
        File.AppendAllText(Path.Combine(folder, "config.ini"), "IpAddress=127.0.0.1\r\nserial=" + FakeCab.DefaultSerial);
        client.Rt.Games.Add(folder, "cab");
        client.Rt.Settings.ContinueHookDiagnostics = false;
        var ini = Path.Combine(folder, "xinput-hook.ini");
        const string original = "[hook]\r\nLog=1\r\nRelayFallback=0\r\nTrace=0\r\n";
        File.WriteAllText(ini, original);
        var log = Path.Combine(folder, "xinput-hook.log");
        File.WriteAllText(log, "");
        await ParityWebTests.CardIn(client, FakeCard.Make(99));
        var id = client.Rt.Parity.Here.Active().Single();
        var ctx = client.Rt.Server!.Context;
        var card = ctx.Cards.FindById(id)!;
        var payload = CurrentRoomTests.Payload(card.PilotId, 123, 124, 125, 1001, true, "fixture",
            Array.Empty<(string, uint, uint, float)>(), room: 999, played: (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        ctx.Cards.RecordResult(id, card.Uid, "vsm-on", payload, DateTimeOffset.UtcNow, 5, true, "fixture", null);
        client.Rt.Parity.ContinueDiagnostics.ResultSaved(id);
        Assert.DoesNotContain(client.Rt.Log.Since(0), x => x.Source == "continue-diagnostic");
        client.Rt.Settings.ContinueHookDiagnostics = true;
        client.Rt.Parity.ContinueDiagnostics.ResultSaved(id);
        File.AppendAllText(log, DateTime.Now.AddSeconds(1).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) +
            " FastRoomFail diag: mediator shutdown (PRIVATE-PAYLOAD 203.0.113.1)\n");
        client.Rt.Parity.ContinueDiagnostics.Poll();
        client.Rt.Parity.ContinueDiagnostics.Poll();
        var lines = client.Rt.Log.Since(0).Where(x => x.Source == "continue-diagnostic").Select(x => x.Text).ToArray();
        Assert.Contains(lines, x => x.Contains("availability=relay-fallback-off"));
        Assert.Single(lines, x => x.Contains("transition=mediator-shutdown"));
        Assert.DoesNotContain("PRIVATE", string.Join("\n", lines));
        Assert.DoesNotContain("203.0.113.1", string.Join("\n", lines));
        Assert.Equal(original, File.ReadAllText(ini));
        var data = Path.Combine(client.Dir, "export-fixture");
        Directory.CreateDirectory(data);
        var config = Path.Combine(data, "cardserver.json");
        File.WriteAllText(config, "{}");
        var options = new LogExportOptions { Range = "all", RedactIps = true, MaxMb = 10 };
        var feed = client.Rt.Log.Since(0).Where(x => x.Source == "continue-diagnostic").ToArray();
        var plan = ClientLogExport.BuildPlan(data, config, Array.Empty<LogExportCab>(), feed, options, "fixture", DateTimeOffset.UtcNow);
        using var archive = new ZipArchive(new MemoryStream(ClientLogExport.ZipWithFeed(plan, options, string.Join("\n", lines))), ZipArchiveMode.Read);
        using var reader = new StreamReader(archive.GetEntry("client/log-feed.txt")!.Open());
        var exported = await reader.ReadToEndAsync();
        Assert.Contains("transition=mediator-shutdown", exported);
        Assert.DoesNotContain("PRIVATE", exported);
    }
}
