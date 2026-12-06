using System.Text.Json;
using Exvs2.CardServer.Local.Update;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-04] Start check after an install (put the earlier version back when the new one doesn't start) and repair of a swap stopped part way.</summary>
public class UpdateRecoveryTests
{
    private sealed class App : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "exvs2rec-" + Guid.NewGuid().ToString("n")[..10]);
        public string Dir => Path.Combine(Root, "app");
        public string Data => Path.Combine(Dir, "data");
        public string Fresh => Path.Combine(Dir, "previous.new");
        public string Prev => Path.Combine(Dir, "previous");
        public App() { Directory.CreateDirectory(Data); File.WriteAllText(Path.Combine(Data, "client.json"), "{\"keep\":1}"); File.WriteAllText(Path.Combine(Dir, "cardserver.json"), "cfg"); }
        public void Put(string dir, string name, string text) { Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, name), text); }
        public string Read(string name) => File.ReadAllText(Path.Combine(Dir, name));
        public void Untouched() { Assert.Equal("{\"keep\":1}", File.ReadAllText(Path.Combine(Data, "client.json"))); Assert.Equal("cfg", Read("cardserver.json")); }
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    static readonly string[] Names = { "README-CLIENT.md", "exvs2-card-server.runtimeconfig.json", "exvs2-client.exe" };

    [Fact]
    public async Task Install_writes_a_start_check_and_a_failed_start_puts_the_earlier_version_back()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2rec-" + Guid.NewGuid().ToString("n")[..10]);
        var app = Path.Combine(root, "app"); var data = Path.Combine(app, "data");
        Directory.CreateDirectory(data);
        try
        {
            foreach (var (n, t) in FakeRelease.Program("v0.1.0")) File.WriteAllText(Path.Combine(app, n), t);
            File.WriteAllText(Path.Combine(data, "client.json"), "{}");
            var feed = new FakeFeed();
            FakeRelease.Publish(feed, FakeRelease.Add(feed, "v0.1.1", false, "linux-x64"));
            var ask = new UpdateSettings { FeedUrl = FakeRelease.FeedUrl, Mode = UpdateMode.Ask, Channel = UpdateChannel.Stable };
            var u = new Updater(app, data, new Guard(), null, AppVersion.Parse("0.1.0"), "linux-x64", feed, new[] { FakeRelease.Key.Public });
            await u.CheckAsync(ask); await u.DownloadAsync();
            Assert.Null(u.InstallAndApply());
            Assert.Equal("client v0.1.1", File.ReadAllText(Path.Combine(app, "exvs2-client")));
            Assert.False(File.Exists(Path.Combine(app, "previous", UpdateRecovery.JournalFile)));
            var check = UpdateRecovery.ReadStartCheck(data);
            Assert.NotNull(check); Assert.Equal("0.1.1", check!.To); Assert.Equal("0.1.0", check.From);

            // the new process ends without confirming its start
            Assert.Equal(UpdateRecovery.WatchOutcome.NotStarted, UpdateRecovery.WaitForStart(data, () => true, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(10)));
            Assert.Null(UpdateRecovery.RestoreAfterFailedStart(app, data));
            Assert.Equal("client v0.1.0", File.ReadAllText(Path.Combine(app, "exvs2-client")));
            Assert.Equal("client v0.1.1", File.ReadAllText(Path.Combine(app, UpdateRecovery.FailedDir, "exvs2-client")));
            Assert.False(Directory.Exists(Path.Combine(app, "previous")));
            Assert.Null(UpdateRecovery.ReadStartCheck(data));
            Assert.Equal("{}", File.ReadAllText(Path.Combine(data, "client.json")));

            // the earlier version starts again: it shows what happened once, and doesn't offer the version that failed
            var again = new Updater(app, data, new Guard(), null, AppVersion.Parse("0.1.0"), "linux-x64", feed, new[] { FakeRelease.Key.Public });
            Assert.Contains("didn't start", again.Status.Message);
            Assert.Contains("0.1.1", again.Status.Message);
            Assert.DoesNotContain("roll" + "back", again.Status.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Null(UpdateRecovery.TakeNote(data));
            Assert.Equal(UpdateState.UpToDate, (await again.CheckAsync(ask)).State);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void WaitForStart_reports_started_still_starting_and_no_check()
    {
        using var a = new App();
        Assert.Equal(UpdateRecovery.WatchOutcome.NoCheck, UpdateRecovery.WaitForStart(a.Data, () => false, TimeSpan.FromSeconds(1)));
        UpdateRecovery.WriteStartCheck(a.Data, "0.2.0", "0.1.0");
        Assert.Equal(UpdateRecovery.WatchOutcome.StillStarting, UpdateRecovery.WaitForStart(a.Data, () => false, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(10)));
        using var polled = new ManualResetEventSlim();
        var t = Task.Run(() => UpdateRecovery.WaitForStart(a.Data, () => { polled.Set(); return false; }, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(10)));
        Assert.True(polled.Wait(5000));   // the watcher is running before the start is confirmed
        Assert.Equal("0.2.0", UpdateRecovery.ConfirmStarted(a.Data));
#pragma warning disable xUnit1031 // the watcher runs on its own thread
        Assert.Equal(UpdateRecovery.WatchOutcome.Started, t.Result);
#pragma warning restore xUnit1031
        // confirmed and then closed normally still counts as started
        UpdateRecovery.WriteStartCheck(a.Data, "0.2.0", "0.1.0");
        UpdateRecovery.ConfirmStarted(a.Data);
        Assert.Equal(UpdateRecovery.WatchOutcome.NoCheck, UpdateRecovery.WaitForStart(a.Data, () => true, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Restore_without_an_earlier_version_changes_nothing()
    {
        using var a = new App();
        a.Put(a.Dir, "exvs2-client.exe", "new");
        UpdateRecovery.WriteStartCheck(a.Data, "0.2.0", "0.1.0");
        Assert.NotNull(UpdateRecovery.RestoreAfterFailedStart(a.Dir, a.Data));
        Assert.Equal("new", a.Read("exvs2-client.exe"));
    }

    static void Journal(App a, Dictionary<string, string> newer) =>
        UpdateRecovery.WriteJournal(a.Fresh, new UpdateRecovery.Journal("0.1.0", Names, newer.ToDictionary(kv => kv.Key, kv => Sha(kv.Value))));

    static string Sha(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [Fact]
    public void A_swap_stopped_part_way_is_undone_on_the_next_start()
    {
        using var a = new App();
        var newer = Names.ToDictionary(n => n, n => "new " + n);
        Directory.CreateDirectory(a.Fresh);
        Journal(a, newer);
        // stopped after README was swapped and while the runtime config was out: the exe is still the old one
        a.Put(a.Fresh, "README-CLIENT.md", "old README-CLIENT.md");
        a.Put(a.Dir, "README-CLIENT.md", newer["README-CLIENT.md"]);
        a.Put(a.Fresh, "exvs2-card-server.runtimeconfig.json", "old cfg");
        a.Put(a.Dir, "exvs2-client.exe", "old exe");
        a.Put(a.Prev, "exvs2-client.exe", "older exe"); a.Put(a.Prev, "version.txt", "0.0.9");
        File.WriteAllText(Path.Combine(a.Data, "updates.ready"), "x");

        var note = UpdateRecovery.RepairInterruptedSwap(a.Dir, a.Data);
        Assert.NotNull(note);
        Assert.Contains("put back", note);
        Assert.Equal("old README-CLIENT.md", a.Read("README-CLIENT.md"));
        Assert.Equal("old cfg", a.Read("exvs2-card-server.runtimeconfig.json"));
        Assert.Equal("old exe", a.Read("exvs2-client.exe"));
        Assert.False(Directory.Exists(a.Fresh));
        Assert.Equal("0.0.9", File.ReadAllText(Path.Combine(a.Prev, "version.txt")));   // the earlier "previous" is kept
        a.Untouched();
        Assert.Null(UpdateRecovery.RepairInterruptedSwap(a.Dir, a.Data));
    }

    [Fact]
    public void A_swap_stopped_after_every_new_file_was_in_is_finished()
    {
        using var a = new App();
        var newer = Names.ToDictionary(n => n, n => "new " + n);
        Directory.CreateDirectory(a.Fresh);
        Journal(a, newer);
        foreach (var n in Names) { a.Put(a.Fresh, n, "old " + n); a.Put(a.Dir, n, newer[n]); }
        a.Put(a.Prev, "exvs2-client.exe", "older exe"); a.Put(a.Prev, "version.txt", "0.0.9");

        var note = UpdateRecovery.RepairInterruptedSwap(a.Dir, a.Data);
        Assert.Contains("finished", note);
        foreach (var n in Names) Assert.Equal("new " + n, a.Read(n));
        Assert.Equal("0.1.0", File.ReadAllText(Path.Combine(a.Prev, "version.txt")));
        Assert.Equal("old exvs2-client.exe", File.ReadAllText(Path.Combine(a.Prev, "exvs2-client.exe")));
        Assert.False(File.Exists(Path.Combine(a.Prev, UpdateRecovery.JournalFile)));
        Assert.False(Directory.Exists(a.Fresh));
        a.Untouched();
    }

    [Fact]
    public void Repair_never_replaces_the_running_program()
    {
        using var a = new App();
        Directory.CreateDirectory(a.Fresh);
        Journal(a, Names.ToDictionary(n => n, n => "new " + n));
        a.Put(a.Fresh, "exvs2-client.exe", "old exe");
        a.Put(a.Dir, "exvs2-client.exe", "new exe");
        a.Put(a.Fresh, "README-CLIENT.md", "old readme");
        var note = UpdateRecovery.RepairInterruptedSwap(a.Dir, a.Data, Path.Combine(a.Dir, "exvs2-client.exe"));
        Assert.Contains("exvs2-client.exe", note);
        Assert.Equal("new exe", a.Read("exvs2-client.exe"));
        Assert.Equal("old readme", a.Read("README-CLIENT.md"));
    }

    [Fact]
    public void A_swap_without_a_journal_from_an_older_build_is_still_handled()
    {
        using var a = new App();
        a.Put(a.Fresh, "exvs2-client.exe", "old exe");     // moved out, nothing in yet
        Assert.NotNull(UpdateRecovery.RepairInterruptedSwap(a.Dir, a.Data));
        Assert.Equal("old exe", a.Read("exvs2-client.exe"));
        Assert.False(Directory.Exists(a.Fresh));
    }

    [Fact]
    public void Watched_relaunch_does_not_wait_for_the_watcher()
    {
        Environment.SetEnvironmentVariable(UpdateRecovery.WatcherEnv, Environment.ProcessId.ToString());
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var rest = Exvs2.CardServer.Web.UpdateRestart.WaitForOld(new[] { "--config", "x.json", "--wait-pid", Environment.ProcessId.ToString() });
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "--config", "x.json" }, rest);
        Assert.Null(Environment.GetEnvironmentVariable(UpdateRecovery.WatcherEnv));
    }
}
