using Exvs2LmStandin.Replays;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>Watch places one replay first in replay_list.json without corrupting an existing list.</summary>
public class ReplayPlaceForWatchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "standin-watch-place-" + Guid.NewGuid().ToString("N"));
    private string Game => Path.Combine(_dir, "game");
    private string Store => Path.Combine(Game, "29", "replay_store");
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private ReplayStoreWriter Writer() => new(Game) { BackupDir = Path.Combine(_dir, "backups") };

    [Fact]
    public void PlaceForWatch_puts_the_replay_first_and_keeps_older_entries()
    {
        var w = Writer();
        Assert.True(w.Save(Svd1.Body(CabReplay.Json(1795546000, "OLD"))).Saved);
        var older = ReplayStoreWriter.ListedFiles(Game)[0];
        var body = Svd1.Body(CabReplay.Json(1795546311, "WATCH"));
        var file = Svd1.Wrap(body);
        var r = w.PlaceForWatch(file, "20261124_185151_00000000.bin");
        Assert.True(r.Ok, r.Message);
        Assert.True(r.ListUpdated);
        Assert.Equal("20261124_185151_00000000.bin", r.File);
        Assert.Equal(new[] { r.File!, older }, ReplayStoreWriter.ListedFiles(Game));
        Assert.Equal(file, File.ReadAllBytes(Path.Combine(Store, r.File!)));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "backups"), "replay_list-*.json"));
    }

    [Fact]
    public void PlaceForWatch_reuses_the_same_bytes_and_moves_that_entry_first()
    {
        var w = Writer();
        var first = w.Save(Svd1.Body(CabReplay.Json(1795546000, "A")));
        var second = w.Save(Svd1.Body(CabReplay.Json(1795546311, "B")));
        Assert.Equal(second.File, ReplayStoreWriter.ListedFiles(Game)[0]);
        var again = w.PlaceForWatch(File.ReadAllBytes(Path.Combine(Store, first.File!)), first.File);
        Assert.True(again.Ok, again.Message);
        Assert.False(again.WroteFile);
        Assert.Equal(first.File, ReplayStoreWriter.ListedFiles(Game)[0]);
        Assert.Equal(2, Directory.GetFiles(Store, "*.bin").Length);
    }

    [Fact]
    public void PlaceForWatch_leaves_a_bad_list_alone_and_writes_nothing()
    {
        Directory.CreateDirectory(Store);
        var junk = "not an svd1 list"u8.ToArray();
        File.WriteAllBytes(Path.Combine(Store, "replay_list.json"), junk);
        var r = Writer().PlaceForWatch(Svd1.Wrap(Svd1.Body(CabReplay.Json())));
        Assert.False(r.Ok);
        Assert.Contains("Nothing was changed", r.Message);
        Assert.Equal(junk, File.ReadAllBytes(Path.Combine(Store, "replay_list.json")));
        Assert.Empty(Directory.GetFiles(Store, "*.bin"));
    }

    [Fact]
    public void PlaceForWatch_refuses_a_file_that_fails_the_game_checks()
    {
        var bad = Svd1.Wrap(Svd1.Body(CabReplay.Json()));
        bad[20] ^= 0xff;
        var r = Writer().PlaceForWatch(bad);
        Assert.False(r.Ok);
        Assert.False(Directory.Exists(Store) && Directory.GetFiles(Store).Length > 0);
    }
}
