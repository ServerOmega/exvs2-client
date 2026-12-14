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
                "2026-12-12 18:46:01.000 FastRoomFail diag: mediator shutdown (0x8299e0) ran on a node of class old, state 0x1\n" +
                "2026-12-12 18:46:28.606 FastRoomFail diag: mediator shutdown (0x8299e0) ran on a node of class PRIVATE-CARD-IP, state 0x82e610 (mediator running), closing 0, leave 0, live 1; thread 15068\n" +
                "2026-12-12 18:46:28.606 FastRoomFail diag: mediator shutdown (0x8299e0): called from 0x86a961[86a8d0+91]; likely callers up the stack (may include stale ones): <- 0x6e39a8[6e3980+28]\n" +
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
            File.WriteAllText(path, "2026-12-13 02:46:28.606 FastRoomFail diag: mediator close (0x82d330) ran on a node of class pra");
            Assert.Equal(0, ContinueHookLog.Read(path, 0, TimeZoneInfo.Utc, at).Offset);
            File.AppendAllText(path, "ctice mediator 0x16c2b78, state 0x30f70, closing 0, leave 1, live 0; thread 15068\n");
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
            var afterReset = ContinueHookLog.Read(path, result.Offset, TimeZoneInfo.Utc, at);
            Assert.True(afterReset.Reset);
            // The new file is read from its first byte, so its first line is a real line and must not be skipped.
            Assert.Equal("entry-redo", Assert.Single(afterReset.Observations).Transition);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Real_hook_line_shapes_count_each_event_once()
    {
        // Line shapes copied from real cab hook logs (addresses and timings are not private). The hook writes two lines
        // for a mediator shutdown/close and up to three for the commit, and the lines can be 1 ms apart.
        var path = Path.GetTempFileName();
        try
        {
            var at = DateTimeOffset.Parse("2026-12-11T20:25:00Z");
            File.WriteAllText(path,
                "2026-12-11 20:25:31.097 FastRoomFail: the game committed to the battle (7.0s after step 4 started); the rule is off until the next step: step 7.1s, rule armed\n" +
                "2026-12-11 20:25:31.097 FastRoomFail diag: the game committed to the battle (7.0s after the connection step started); the room's error checks are not registered yet\n" +
                "2026-12-11 20:25:40.320 FastRoomFail diag: mediator shutdown (0x8299e0) ran on a node of class practice mediator 0x16c2b78, state 0x82e610 (mediator running), closing 0, leave 0, live 1; thread 15068\n" +
                "2026-12-11 20:25:40.321 FastRoomFail diag: mediator shutdown (0x8299e0): called from 0x86a961[86a8d0+91]; likely callers up the stack (may include stale ones): <- 0x6e39a8[6e3980+28]\n" +
                "2026-12-11 20:26:10.169 FastRoomFail diag: mediator close (0x82d330) ran on a node of class practice mediator 0x16c2b78, state 0x30f70, closing 0, leave 1, live 0; thread 15068\n" +
                "2026-12-11 20:26:10.170 FastRoomFail diag: mediator close (0x82d330): called from 0x794564[794530+34]*; likely callers up the stack (may include stale ones): <- 0x74cf88[74ce70+118]\n" +
                "2026-12-11 20:26:49.075 FastRoomFail: the game is waiting for the practice to end before the battle (2.4s after step 3 started; logged only, the rule does not act here)\n");
            File.AppendAllText(path,
                "2026-12-11 20:26:50.075 FastRoomFail: the game committed to the battle: the practice wait rule stays off for this room until the next connection step\n" +
                "2026-12-11 20:26:50.076 FastRoomFail: the game committed to the battle (2.4s after step 3 started); the rule is off until the next step: step 2.5s, rule armed\n");
            var result = ContinueHookLog.Read(path, 0, TimeZoneInfo.Utc, at);
            Assert.Equal(new[] { "entry-commit", "mediator-shutdown", "mediator-close", "entry-commit" }, result.Observations.Select(x => x.Transition));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Same_label_repeats_within_a_couple_of_milliseconds_collapse()
    {
        var path = Path.GetTempFileName();
        try
        {
            var at = DateTimeOffset.Parse("2026-12-11T20:25:00Z");
            File.WriteAllText(path,
                "2026-12-11 20:25:31.097 FastRoomFail: the game is redoing the entry: back to searching\n" +
                "2026-12-11 20:25:31.098 FastRoomFail: the game is redoing the entry: back to searching\n" +
                "2026-12-11 20:25:31.900 FastRoomFail: the game is redoing the entry: back to searching\n");
            Assert.Equal(2, ContinueHookLog.Read(path, 0, TimeZoneInfo.Utc, at).Observations.Count);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("ClientCard: secret")]
    [InlineData("FastRoomFail diag: node tree entry leave raw")]
    [InlineData("Continue button pressed")]
    [InlineData("2026-12-11 20:25:40.321 FastRoomFail diag: mediator shutdown (0x8299e0): called from 0x86a961[86a8d0+91]; likely callers up the stack")]
    [InlineData("2026-12-11 20:26:10.170 FastRoomFail diag: mediator close (0x82d330): called from 0x794564[794530+34]*; likely callers")]
    [InlineData("2026-12-11 20:25:31.097 FastRoomFail diag: the game committed to the battle (7.0s after the connection step started)")]
    [InlineData("2026-12-11 20:26:50.075 FastRoomFail: the game committed to the battle: the practice wait rule stays off for this room")]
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
        const string original = "[hook]\r\nLog=1\r\nLivePingOrdinal=0\r\nTrace=0\r\n";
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
            " FastRoomFail diag: mediator shutdown (0x8299e0) ran on a node of class PRIVATE-PAYLOAD 203.0.113.1, state 0x82e610; thread 15068\n" +
            DateTime.Now.AddSeconds(1).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) +
            " FastRoomFail diag: mediator shutdown (0x8299e0): called from 0x86a961[86a8d0+91]; PRIVATE-PAYLOAD\n");
        client.Rt.Parity.ContinueDiagnostics.Poll();
        client.Rt.Parity.ContinueDiagnostics.Poll();
        var lines = client.Rt.Log.Since(0).Where(x => x.Source == "continue-diagnostic").Select(x => x.Text).ToArray();
        // LivePingOrdinal=0 only means "identify peers by serial" (the default), not that the network hooks are off.
        Assert.Contains(lines, x => x.Contains("availability=requires-hook-startup-byte-plan-and-network-attachment"));
        Assert.DoesNotContain(lines, x => x.Contains("network-hooks-not-enabled"));
        Assert.Single(lines, x => x.Contains("transition=mediator-shutdown"));
        Assert.DoesNotContain("PRIVATE", string.Join("\n", lines));
        Assert.DoesNotContain("203.0.113.1", string.Join("\n", lines));
        Assert.Equal(original, File.ReadAllText(ini));
        // A log reset warns once per watch, and the first line of the new file is still read.
        File.WriteAllText(log, "");
        client.Rt.Parity.ContinueDiagnostics.Poll();
        File.AppendAllText(log, DateTime.Now.AddSeconds(1).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) +
            " FastRoomFail diag: mediator close (0x82d330) ran on a node of class practice mediator 0x16c2b78, state 0x30f70\n");
        client.Rt.Parity.ContinueDiagnostics.Poll();
        File.WriteAllText(log, "");
        client.Rt.Parity.ContinueDiagnostics.Poll();
        File.WriteAllText(log, DateTime.Now.AddSeconds(1).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) +
            " FastRoomFail: the game is redoing the entry: back to searching\n");
        client.Rt.Parity.ContinueDiagnostics.Poll();
        lines = client.Rt.Log.Since(0).Where(x => x.Source == "continue-diagnostic").Select(x => x.Text).ToArray();
        Assert.Single(lines, x => x.Contains("coverage=log-reset"));
        Assert.Single(lines, x => x.Contains("transition=mediator-close"));
        Assert.Single(lines, x => x.Contains("transition=entry-redo"));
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
