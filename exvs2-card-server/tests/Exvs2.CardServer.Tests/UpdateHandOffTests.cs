using System.Diagnostics;
using Exvs2.CardServer.Local.Update;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-04] The running Client never swaps its own files (on Windows the folder holding a running exe can't be moved, which
/// failed the install with "access denied" part way). Install only plans; the update helper swaps after the Client closes,
/// starts it again and watches the start. A previous.new left by the old in-place install is tidied on start.
/// </summary>
public class UpdateHandOffTests
{
    private sealed class T : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "exvs2ho-" + Guid.NewGuid().ToString("n")[..10]);
        public string App => Path.Combine(Root, "app");
        public string Data => Path.Combine(App, "data");
        public readonly FakeFeed Feed = new();
        public T(string tag = "v0.1.0")
        {
            Directory.CreateDirectory(Data);
            foreach (var (n, t) in FakeRelease.Program(tag)) File.WriteAllText(Path.Combine(App, n), t);
            File.WriteAllText(Path.Combine(Data, "client.json"), "{\"keep\":1}");
            File.WriteAllText(Path.Combine(App, "cardserver.json"), "cfg");
        }
        public Updater Make(string v = "0.1.0") => new(App, Data, new Guard(), null, AppVersion.Parse(v), "linux-x64", Feed, new[] { FakeRelease.Key.Public });
        public string Client => File.ReadAllText(Path.Combine(App, "exvs2-client"));
        public void Untouched() { Assert.Equal("{\"keep\":1}", File.ReadAllText(Path.Combine(Data, "client.json"))); Assert.Equal("cfg", File.ReadAllText(Path.Combine(App, "cardserver.json"))); }
        public async Task<Updater> Ready(string v = "v0.1.1")
        {
            FakeRelease.Publish(Feed, FakeRelease.Add(Feed, v, false, "linux-x64"));
            var u = Make();
            await u.CheckAsync(Ask); await u.DownloadAsync();
            Assert.Equal(UpdateState.Ready, u.Status.State);
            return u;
        }
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    static readonly UpdateSettings Ask = new() { FeedUrl = FakeRelease.FeedUrl, Mode = UpdateMode.Ask, Channel = UpdateChannel.Stable };

    [Fact]
    public async Task Install_only_plans_and_a_second_press_or_check_changes_nothing()
    {
        using var t = new T();
        var u = await t.Ready();
        Assert.Null(u.Install());
        var plan = UpdateApply.ReadPlan(t.Data);
        Assert.NotNull(plan); Assert.Equal(UpdateApply.KindInstall, plan!.Kind); Assert.Equal("0.1.1", plan.Version); Assert.Equal("0.1.0", plan.From);
        Assert.Equal("client v0.1.0", t.Client);                                   // nothing moved while the Client runs
        Assert.False(Directory.Exists(Path.Combine(t.App, "previous.new")));
        Assert.Equal(UpdateState.Installing, u.Status.State);
        Assert.Equal(Updater.HandOffMessage, u.Status.Message);
        Assert.True(u.HandedOff);
        Assert.Equal(Updater.AlreadyUpdating, u.Install());
        Assert.Equal(Updater.AlreadyUpdating, u.Revert());
        var requests = t.Feed.Requests;
        Assert.Equal(UpdateState.Installing, (await u.CheckAsync(Ask)).State);
        Assert.Equal(UpdateState.Installing, (await u.DownloadAsync()).State);
        Assert.Equal(requests, t.Feed.Requests);
        t.Untouched();
    }

    [Fact]
    public async Task The_helper_step_swaps_with_a_journal_writes_the_start_check_and_runs_once()
    {
        using var t = new T();
        var u = await t.Ready();
        Assert.Null(u.Install());
        Assert.Null(UpdateApply.Apply(t.App, t.Data));
        Assert.Equal("client v0.1.1", t.Client);
        Assert.Equal("client v0.1.0", File.ReadAllText(Path.Combine(t.App, "previous", "exvs2-client")));
        Assert.Equal("0.1.0", File.ReadAllText(Path.Combine(t.App, "previous", "version.txt")));
        Assert.False(File.Exists(Path.Combine(t.App, "previous", UpdateRecovery.JournalFile)));
        Assert.False(Directory.Exists(Path.Combine(t.App, "previous.new")));
        Assert.Equal("0.1.1", UpdateRecovery.ReadStartCheck(t.Data)!.To);
        Assert.Null(UpdateApply.ReadPlan(t.Data));
        Assert.False(File.Exists(Path.Combine(t.Data, "updates", "ready.json")));
        Assert.NotNull(UpdateApply.Apply(t.App, t.Data));                          // the plan is gone: never twice
        Assert.Equal("client v0.1.1", t.Client);
        Assert.Contains("installed 0.1.1", File.ReadAllText(Path.Combine(t.Data, "updates", UpdateApply.LogFile)));
        t.Untouched();

        // go back the same way, from 0.1.1
        var u2 = t.Make("0.1.1");
        Assert.Null(u2.Revert());
        Assert.Equal("client v0.1.1", t.Client);
        Assert.Equal(UpdateApply.KindGoBack, UpdateApply.ReadPlan(t.Data)!.Kind);
        Assert.Null(UpdateApply.Apply(t.App, t.Data));
        Assert.Equal("client v0.1.0", t.Client);
        Assert.Equal("0.1.1", File.ReadAllText(Path.Combine(t.Data, "updates", "skip.txt")));
        var back = t.Make("0.1.0");
        Assert.Contains("Went back to version 0.1.0", back.Status.Message);
        Assert.DoesNotContain("roll", back.Status.Message, StringComparison.OrdinalIgnoreCase);
        t.Untouched();
    }

    [Fact]
    public async Task A_failed_helper_step_leaves_the_program_folder_as_it_was_and_says_why_in_one_line()
    {
        using var t = new T();
        var u = await t.Ready();
        Assert.Null(u.Install());
        UpdateRecovery.RetryCount = 1;
        try
        {
            File.Delete(Path.Combine(t.App, "exvs2-client.exe"));
            Directory.CreateDirectory(Path.Combine(t.App, "exvs2-client.exe"));       // a file can't replace a folder
            var err = UpdateApply.Apply(t.App, t.Data);
            Assert.NotNull(err);
            Assert.DoesNotContain("\n", err);
            Assert.Equal("client v0.1.0", t.Client);
            Assert.False(Directory.Exists(Path.Combine(t.App, "previous")));
            Assert.False(Directory.Exists(Path.Combine(t.App, "previous.new")));
            Assert.Null(UpdateRecovery.ReadStartCheck(t.Data));
            Assert.True(Directory.Exists(Path.Combine(t.Data, "updates", "0.1.1", "staged")));
        }
        finally { UpdateRecovery.RetryCount = 10; }
        t.Untouched();
    }

    [Fact]
    public async Task A_leftover_previous_new_from_the_old_in_place_install_is_tidied_on_start_and_doesnt_block_the_next_install()
    {
        // what the old build left on Windows: every new file in place, previous.new holding only the old running exe, no journal, no version.txt
        using var t = new T("v0.1.1");
        var fresh = Path.Combine(t.App, "previous.new");
        Directory.CreateDirectory(fresh);
        File.WriteAllText(Path.Combine(fresh, "exvs2-client.exe"), "client.exe v0.1.0");
        var u = t.Make("0.1.1");
        Assert.False(Directory.Exists(fresh));
        Assert.Equal("client.exe v0.1.0", File.ReadAllText(Path.Combine(t.App, UpdateRecovery.FailedDir, "exvs2-client.exe")));
        Assert.Equal("client.exe v0.1.1", File.ReadAllText(Path.Combine(t.App, "exvs2-client.exe")));   // the files in use are kept
        Assert.Equal("client v0.1.1", t.Client);
        t.Untouched();

        // the next install works
        FakeRelease.Publish(t.Feed, FakeRelease.Add(t.Feed, "v0.1.2", false, "linux-x64"));
        await u.CheckAsync(Ask); await u.DownloadAsync();
        Assert.Null(u.InstallAndApply());
        Assert.Equal("client v0.1.2", t.Client);
    }

    [Fact]
    public void A_leftover_puts_back_only_files_the_program_folder_is_missing()
    {
        using var t = new T("v0.1.1");
        File.Delete(Path.Combine(t.App, "README-CLIENT.md"));
        var fresh = Path.Combine(t.App, "previous.new");
        Directory.CreateDirectory(fresh);
        File.WriteAllText(Path.Combine(fresh, "README-CLIENT.md"), "readme v0.1.0");
        File.WriteAllText(Path.Combine(fresh, "exvs2-client"), "client v0.1.0");
        var note = UpdateRecovery.RepairInterruptedSwap(t.App, t.Data, null);
        Assert.NotNull(note);
        Assert.Contains("README-CLIENT.md", note);
        Assert.Equal("readme v0.1.0", File.ReadAllText(Path.Combine(t.App, "README-CLIENT.md")));
        Assert.Equal("client v0.1.1", t.Client);
        Assert.Equal("client v0.1.0", File.ReadAllText(Path.Combine(t.App, UpdateRecovery.FailedDir, "exvs2-client")));
        Assert.False(Directory.Exists(fresh));
    }

    [Fact]
    public void A_handoff_that_cant_start_the_helper_drops_the_plan_and_leaves_a_note()
    {
        using var t = new T();
        UpdateApply.WritePlan(t.Data, new UpdateApply.Plan(UpdateApply.KindInstall, "0.1.1", "0.1.0", DateTimeOffset.Now));
        var missing = Path.Combine(t.Root, "nowhere", "exvs2-client");
        Assert.False(UpdateRestart.HandOff(t.Data, new[] { "--config", "x.json" }, missing, Environment.ProcessId));
        Assert.Null(UpdateApply.ReadPlan(t.Data));
        Assert.Contains("couldn't be started", UpdateRecovery.TakeNote(t.Data));
        Assert.Equal("client v0.1.0", t.Client);
    }

    [Fact]
    public void The_helper_is_a_copy_outside_the_program_folder_and_old_copies_are_cleaned_up()
    {
        using var t = new T();
        File.WriteAllText(Path.Combine(t.App, "exvs2-card-server.runtimeconfig.json"), "{\"rc\":1}");
        var h = UpdateRestart.PrepareHelper(t.Data, Path.Combine(t.App, "exvs2-card-server"));
        Assert.StartsWith(Path.Combine(t.Data, "updates", UpdateApply.HelperPrefix), h);
        Assert.Equal("server v0.1.0", File.ReadAllText(h));
        Assert.Equal("{\"rc\":1}", File.ReadAllText(Path.Combine(Path.GetDirectoryName(h)!, "exvs2-card-server.runtimeconfig.json")));
        _ = t.Make();                                                              // a Client start removes finished helper copies
        Assert.Empty(Directory.GetDirectories(Path.Combine(t.Data, "updates"), UpdateApply.HelperPrefix + "*"));
    }

    [Fact]
    public void A_stale_plan_from_a_helper_that_never_ran_is_cleared_on_start()
    {
        using var t = new T();
        UpdateApply.WritePlan(t.Data, new UpdateApply.Plan(UpdateApply.KindInstall, "0.1.1", "0.1.0", DateTimeOffset.Now.AddMinutes(-10)));
        _ = t.Make();
        Assert.Null(UpdateApply.ReadPlan(t.Data));
        UpdateApply.WritePlan(t.Data, new UpdateApply.Plan(UpdateApply.KindInstall, "0.1.1", "0.1.0", DateTimeOffset.Now));
        _ = t.Make();
        Assert.NotNull(UpdateApply.ReadPlan(t.Data));                              // a fresh one belongs to a helper that is about to run
    }

    [Fact]
    public void A_file_held_for_a_moment_is_retried_instead_of_failing()
    {
        if (!OperatingSystem.IsWindows()) return;                                 // only Windows refuses to move an open file
        using var t = new T();
        var incoming = Path.Combine(t.Root, "incoming"); Directory.CreateDirectory(incoming);
        foreach (var (n, v) in FakeRelease.Program("v0.1.1")) File.WriteAllText(Path.Combine(incoming, n), v);
        var held = new FileStream(Path.Combine(t.App, "exvs2-client.exe"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Run(async () => { await Task.Delay(700); held.Dispose(); });
        Assert.Null(UpdateApply.Swap(t.App, t.Data, incoming, "0.1.0", keepIncoming: false));
#pragma warning disable xUnit1031 // a plain thread stands in for the other process
        release.Wait();
#pragma warning restore xUnit1031
        Assert.Equal("client.exe v0.1.1", File.ReadAllText(Path.Combine(t.App, "exvs2-client.exe")));
    }

    // ---- the helper end to end, with small scripts standing in for the Client (Linux and macOS) -------------------------------

    static void Script(string path, string body)
    {
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    static (T t, string staged) ScriptedRelease(string newBody)
    {
        var t = new T();
        // the "Client": records each start; the new one may confirm its start like the real Client does
        Script(Path.Combine(t.App, "exvs2-client"), "echo old >> \"$(dirname \"$0\")/data/starts.txt\"");
        var staged = Path.Combine(t.Data, "updates", "0.1.1", "staged"); Directory.CreateDirectory(staged);
        Script(Path.Combine(staged, "exvs2-client"), newBody);
        foreach (var n in new[] { "exvs2-card-server", "exvs2-card-server.runtimeconfig.json", "README-CLIENT.md" }) File.WriteAllText(Path.Combine(staged, n), "new " + n);
        var files = Directory.GetFiles(staged).ToDictionary(f => Path.GetFileName(f)!, f => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))).ToLowerInvariant());
        Directory.CreateDirectory(Path.Combine(t.Data, "updates"));
        File.WriteAllText(Path.Combine(t.Data, "updates", "ready.json"), System.Text.Json.JsonSerializer.Serialize(new { version = "0.1.1", files }));
        var sums = FakeRelease.Sums(("exvs2-client-linux-x64.tar.gz", new byte[] { 1 }));
        File.WriteAllBytes(Path.Combine(t.Data, "updates", "verified.sums"), System.Text.Encoding.UTF8.GetBytes(sums));
        File.WriteAllText(Path.Combine(t.Data, "updates", "verified.sig"), UpdateSignature.Sign(System.Text.Encoding.UTF8.GetBytes(sums), FakeRelease.Key.Private));
        File.WriteAllLines(Path.Combine(t.Data, "updates", "verified.keys"), new[] { FakeRelease.Key.Public });
        UpdateApply.WritePlan(t.Data, new UpdateApply.Plan(UpdateApply.KindInstall, "0.1.1", "0.1.0", DateTimeOffset.Now));
        return (t, staged);
    }

    [Fact]
    public void Helper_swaps_starts_the_new_version_with_the_same_arguments_and_sees_it_start()
    {
        if (OperatingSystem.IsWindows()) return;
        var (t, _) = ScriptedRelease("d=\"$(dirname \"$0\")/data\"; echo \"new $*\" >> \"$d/starts.txt\"; rm -f \"$d/updates/start-check.json\"");
        using var _t = t;
        var old = UpdateRestart.StartTimeout; UpdateRestart.StartTimeout = TimeSpan.FromSeconds(20);
        try
        {
            using var gone = Process.Start(new ProcessStartInfo("/bin/sh", "-c true"))!; gone.WaitForExit();
            Assert.Equal(0, UpdateRestart.RunHelper(t.Data, Path.Combine(t.App, "exvs2-client"), gone.Id, new List<string> { "--config", "my.json", "--no-browser" }));
        }
        finally { UpdateRestart.StartTimeout = old; }
        Assert.Contains("rm -f", t.Client);                                          // the new program is in place
        Assert.True(File.Exists(Path.Combine(t.App, "previous", "exvs2-client")));
        Assert.Null(UpdateRecovery.ReadStartCheck(t.Data));                          // it confirmed
        var starts = File.ReadAllText(Path.Combine(t.Data, "starts.txt"));
        Assert.StartsWith("new --config my.json --no-browser --wait-pid", starts);
        Assert.DoesNotContain("old", starts);
        Assert.Null(UpdateApply.ReadPlan(t.Data));
        t.Untouched();
    }

    [Fact]
    public void Helper_puts_the_earlier_version_back_when_the_new_one_closes_before_it_starts()
    {
        if (OperatingSystem.IsWindows()) return;
        var (t, _) = ScriptedRelease("exit 3");
        using var _t = t;
        var old = UpdateRestart.StartTimeout; UpdateRestart.StartTimeout = TimeSpan.FromSeconds(20);
        try { Assert.Equal(0, UpdateRestart.RunHelper(t.Data, Path.Combine(t.App, "exvs2-client"), 0, new List<string> { "--config", "my.json" })); }
        finally { UpdateRestart.StartTimeout = old; }
        for (var i = 0; i < 50 && !File.Exists(Path.Combine(t.Data, "starts.txt")); i++) Thread.Sleep(100);
        Assert.DoesNotContain("exit 3", t.Client);                                   // the earlier program is back
        Assert.Contains("exit 3", File.ReadAllText(Path.Combine(t.App, UpdateRecovery.FailedDir, "exvs2-client")));
        Assert.StartsWith("old", File.ReadAllText(Path.Combine(t.Data, "starts.txt")));   // and was started again
        Assert.Equal("0.1.1", File.ReadAllText(Path.Combine(t.Data, "updates", "skip.txt")));
        var note = UpdateRecovery.TakeNote(t.Data);
        Assert.Contains("Version 0.1.1 didn't start, so version 0.1.0 was put back.", note);
        Assert.DoesNotContain("roll", note!, StringComparison.OrdinalIgnoreCase);
        t.Untouched();
    }

    [Fact]
    public void Helper_changes_nothing_when_the_Client_doesnt_close()
    {
        using var t = new T();
        UpdateApply.WritePlan(t.Data, new UpdateApply.Plan(UpdateApply.KindInstall, "0.1.1", "0.1.0", DateTimeOffset.Now));
        var old = UpdateRestart.CloseTimeout; UpdateRestart.CloseTimeout = TimeSpan.FromMilliseconds(200);
        try { Assert.Equal(5, UpdateRestart.RunHelper(t.Data, Path.Combine(t.App, "exvs2-client"), Environment.ProcessId, new List<string>())); }
        finally { UpdateRestart.CloseTimeout = old; }
        Assert.Equal("client v0.1.0", t.Client);
        Assert.Null(UpdateApply.ReadPlan(t.Data));
        Assert.Contains("didn't close in time", UpdateRecovery.TakeNote(t.Data));
    }
}
