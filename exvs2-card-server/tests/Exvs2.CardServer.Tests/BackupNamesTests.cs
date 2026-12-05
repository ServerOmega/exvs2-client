using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Web;
namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-22] Two backups of the same file within one millisecond used to collide on the
/// ".bak-web-yyyyMMdd-HHmmss-fff" name (File.Copy threw; UseGamePad_CanBeTurnedOffAndOn was flaky).</summary>
public class BackupNamesTests
{
    private sealed class FakeRunning : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    [Fact]
    public void Unique_keeps_a_free_name_and_suffixes_a_taken_one_in_sort_order()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2bak-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        try
        {
            var b = Path.Combine(dir, "config.ini.bak-web-20261122-024500-123");
            Assert.Equal(b, BackupNames.Unique(b));
            File.WriteAllText(b, "1");
            Assert.Equal(b + "-2", BackupNames.Unique(b));
            File.WriteAllText(b + "-2", "2");
            Assert.Equal(b + "-3", BackupNames.Unique(b));
            var later = Path.Combine(dir, "config.ini.bak-web-20261122-024500-124");
            var sorted = new[] { later, b + "-2", b }.Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { b, b + "-2", later }, sorted);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Two_saves_in_the_same_millisecond_both_succeed_with_separate_backups()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2bak-" + Guid.NewGuid().ToString("n")[..10]);
        var game = Path.Combine(root, "EXVS2IB");
        Directory.CreateDirectory(Path.Combine(game, "29"));
        try
        {
            File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), Array.Empty<byte>());
            File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\r\nserial=AbC9\r\nIpAddress=192.168.0.10\r\nServer=127.0.0.1:28080\r\n[display]\r\nResolution=720p\r\n");
            File.WriteAllText(Path.Combine(game, "lmnfig.ini"), "[config]\r\nIpAddress=192.168.0.10\r\nServer=127.0.0.1:28080\r\n");
            var fixedNow = new DateTime(2026, 11, 22, 2, 45, 0, 123);
            var svc = new GameFolderService(Path.Combine(root, "data"), new FakeRunning(), new LogFeed(), () => fixedNow);
            var name = svc.Add(game, "Cab 1").Name;
            Assert.True(svc.Apply(svc.Preview(name, new GameFolderEdit { Resolution = "1080p" }).Id).Ok);
            Assert.True(svc.Apply(svc.Preview(name, new GameFolderEdit { Resolution = "720p" }).Id).Ok);
            var baks = Directory.GetFiles(game, "config.ini" + GameFolderService.BackupTag + "*").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "config.ini.bak-web-20261122-024500-123", "config.ini.bak-web-20261122-024500-123-2" }, baks);
            Assert.Contains("Resolution=1080p", File.ReadAllText(Path.Combine(game, baks[1]!)));
            Assert.Contains("Resolution=720p", File.ReadAllText(Path.Combine(game, "config.ini")));
            // Undo restores the newest backup even when the names share a timestamp.
            Assert.True(svc.Undo(name).Ok);
            Assert.Contains("Resolution=1080p", File.ReadAllText(Path.Combine(game, "config.ini")));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
