using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

/// <summary>A cab Windows closed because it stopped responding is logged as "stopped responding", not "crashed", with the last hook lines.</summary>
public class CabHangLabelTests
{
    private static readonly TimeZoneInfo Pt = EventSchedule.Zone("America/Los_Angeles");
    private static readonly DateTime At = new(2026, 12, 6, 5, 48, 13, DateTimeKind.Utc);   // 9:48 PM PT

    private sealed class Probe : IProcessProbe
    {
        public List<WatchedProc> Procs { get; } = new();
        public Dictionary<int, int?> Codes { get; } = new();
        public Dictionary<int, uint?> Crash { get; } = new();
        public IEnumerable<WatchedProc> Running(string exeName) => Procs.Where(p => Path.GetFileName(p.Path.Replace('\\', '/')).Equals(exeName, StringComparison.OrdinalIgnoreCase)).ToList();
        public void Track(int pid) { }
        public int? ExitCode(int pid) => Codes.GetValueOrDefault(pid);
        public Task<uint?> CrashCodeAsync(int pid, string exePath, DateTime exitedUtc, CancellationToken ct) => Task.FromResult(Crash.GetValueOrDefault(pid));
    }

    private static async Task<(LogFeed Feed, string Folder)> RunExit(Action<Probe> after, string root)
    {
        var folder = Path.Combine(root, "EXVS2IB_V29"); Directory.CreateDirectory(folder);
        var folders = new List<GameFolderEntry> { new() { Name = "EXVS2IB_V29", Path = folder } };
        var feed = new LogFeed(); var probe = new Probe();
        var w = new CabWatch(() => folders, feed, probe, () => At, Pt);
        probe.Procs.Add(new(5, Path.Combine(folder, "vsac29_Release.exe")));
        await w.TickAsync();
        probe.Procs.Clear(); after(probe);
        await w.TickAsync();
        return (feed, folder);
    }

    [Fact]
    public async Task Exit_code_0xCFFFFFFF_says_stopped_responding()
    {
        var root = Directory.CreateTempSubdirectory("exvs2hang-").FullName;
        try
        {
            var (feed, _) = await RunExit(p => p.Codes[5] = unchecked((int)0xCFFFFFFF), root);
            var l = Assert.Single(feed.Since(0));
            Assert.Equal("error", l.Level);
            Assert.Equal("Cab 1 (EXVS2IB_V29) stopped responding and Windows closed it at 9:48 PM.", l.Text);
            Assert.DoesNotContain("crash", l.Text, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Application_hang_record_says_stopped_responding_even_with_an_unknown_exit_code()
    {
        var root = Directory.CreateTempSubdirectory("exvs2hang-").FullName;
        try
        {
            var (feed, _) = await RunExit(p => p.Crash[5] = CabWatch.HangExitCode, root);
            Assert.Equal("Cab 1 (EXVS2IB_V29) stopped responding and Windows closed it at 9:48 PM.", Assert.Single(feed.Since(0)).Text);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task A_real_crash_still_says_crashed()
    {
        var root = Directory.CreateTempSubdirectory("exvs2hang-").FullName;
        try
        {
            var (feed, _) = await RunExit(p => p.Codes[5] = unchecked((int)0xC0000005), root);
            Assert.Equal("Cab 1 (EXVS2IB_V29) crashed at 9:48 PM, exit code 0xC0000005.", Assert.Single(feed.Since(0)).Text);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Application_hang_record_is_matched_by_process_and_path_and_never_by_another_process()
    {
        var text = "Event[0]:\n  Log Name: Application\n  Source: Application Hang\n  Event ID: 1002\n  Description:\n" +
                   "The program vsac29_Release.exe version 1.0.0.0 stopped interacting with Windows and was closed. To see if more information about the problem is available, check the problem history in the Security and Maintenance control panel.\n" +
                   " Process ID: 1f40\n Start Time: 01dc0000aaaabbbb\n Termination Time: 4294967295\n Application Path: C:\\Games\\EXVS2IB_V29_P2\\vsac29_Release.exe\n Report Id: abc\n" +
                   "Event[1]:\n  Source: Application Error\n  Event ID: 1000\nException code: 0xc0000409\nFaulting process id: 0x10\nFaulting application path: C:\\Games\\EXVS2IB_V29\\vsac29_Release.exe\n";
        Assert.Equal(CabWatch.HangExitCode, AppErrorParser.Find(text, 0x1f40, @"C:\Games\EXVS2IB_V29_P2\vsac29_Release.exe"));
        Assert.Null(AppErrorParser.Find(text, 0x1f41, @"C:\Games\EXVS2IB_V29_P2\vsac29_Release.exe"));
        Assert.Null(AppErrorParser.Find(text, 0x1f40, @"C:\Games\EXVS2IB_V29\vsac29_Release.exe"));          // same pid, other cab folder
        Assert.Equal(0xC0000409u, AppErrorParser.Find(text, 0x10, @"C:\Games\EXVS2IB_V29\vsac29_Release.exe")); // the crash record still works
    }

    [Fact]
    public async Task A_cab_that_leaves_with_a_non_zero_code_logs_the_last_hook_lines_and_the_phase()
    {
        var root = Directory.CreateTempSubdirectory("exvs2hang-").FullName;
        try
        {
            var folder = Path.Combine(root, "EXVS2IB_V29"); Directory.CreateDirectory(folder);
            var lines = new List<string> { "2026-12-05 21:56:19 xinput-hook 1.3.2 pid 20528", "  old run line" };
            lines.Add("2026-12-06 03:01:58 xinput-hook 1.3.2 pid 19016");
            for (var i = 1; i <= 8; i++) lines.Add($"2026-12-06 03:02:{i:00}.000 line {i}");
            File.WriteAllText(Path.Combine(folder, "xinput-hook.log"), string.Join("\r\n", lines) + "\r\n");
            File.WriteAllText(Path.Combine(folder, "xinput-hook-live.json"), "{\"v\":1,\"pid\":19016,\"phase\":4,\"delay\":4}");
            var (feed, _) = await RunExit(p => p.Codes[5] = unchecked((int)0xCFFFFFFF), root);
            var all = feed.Since(0);
            Assert.Equal(3, all.Count);
            Assert.Equal("info", all[1].Level);
            Assert.Equal("Cab 1 (EXVS2IB_V29): last hook log lines: 2026-12-06 03:02:04.000 line 4 | 2026-12-06 03:02:05.000 line 5 | 2026-12-06 03:02:06.000 line 6 | 2026-12-06 03:02:07.000 line 7 | 2026-12-06 03:02:08.000 line 8", all[1].Text);
            Assert.DoesNotContain("old run line", all[1].Text);
            Assert.Equal("Cab 1 (EXVS2IB_V29): game phase when it stopped: 4 (in battle)", all[2].Text);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task A_clean_exit_adds_no_hook_lines_and_a_cab_without_a_hook_log_adds_none()
    {
        var root = Directory.CreateTempSubdirectory("exvs2hang-").FullName;
        try
        {
            var folder = Path.Combine(root, "EXVS2IB_V29"); Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "xinput-hook.log"), "2026-12-06 03:01:58 xinput-hook 1.3.2 pid 1\r\nline\r\n");
            var (feed, _) = await RunExit(p => p.Codes[5] = 0, root);
            Assert.Single(feed.Since(0));
        }
        finally { Directory.Delete(root, true); }
        var root2 = Directory.CreateTempSubdirectory("exvs2hang-").FullName;
        try
        {
            var (feed, _) = await RunExit(p => p.Codes[5] = 1, root2);
            Assert.Single(feed.Since(0));   // "exited unexpectedly" only: no hook files here
        }
        finally { Directory.Delete(root2, true); }
    }

    [Theory]
    [InlineData(0, "0 (menus or searching)")]
    [InlineData(3, "3 (versus screen)")]
    [InlineData(4, "4 (in battle)")]
    [InlineData(6, "6 (result screen)")]
    [InlineData(9, "9")]
    public void Phase_names(int phase, string text) => Assert.Equal(text, HookExitContext.PhaseName(phase));
}
