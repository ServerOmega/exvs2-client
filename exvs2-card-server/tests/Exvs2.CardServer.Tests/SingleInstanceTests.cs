using System.Diagnostics;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Item 25 (2026-11-19): single instance from an OS-held lock, not from the lock file existing.</summary>
public class SingleInstanceTests
{
    private static string Dir() { var d = Path.Combine(Path.GetTempPath(), "exvs2-single-" + Guid.NewGuid().ToString("n")[..10]); Directory.CreateDirectory(d); return d; }

    private static int DeadPid()
    {
        using var p = Process.Start(new ProcessStartInfo("dotnet", "--version") { RedirectStandardOutput = true, UseShellExecute = false })!;
        p.WaitForExit();
        return p.Id;
    }

    [Fact]
    public void Leftover_lock_file_from_an_exited_client_is_stale_and_does_not_block()
    {
        var d = Dir();
        // what the PC had: client.lock from an earlier run (old timestamp) and its info naming a process that's gone
        File.WriteAllText(Path.Combine(d, SingleInstance.LockFile), "");
        File.SetLastWriteTime(Path.Combine(d, SingleInstance.LockFile), DateTime.Now.AddHours(-1));
        File.WriteAllText(Path.Combine(d, SingleInstance.InfoFile), $"{DeadPid()}\n{DateTime.UtcNow.AddHours(-1):O}\nrunning\n");
        var sw = Stopwatch.StartNew();
        using var me = SingleInstance.TryAcquire(d, out var outcome);
        Assert.NotNull(me);
        Assert.Equal(SingleInstance.Outcome.Acquired, outcome);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
        Assert.Equal(Environment.ProcessId, SingleInstance.ReadInfo(d)!.Value.Pid);
    }

    [Fact]
    public void Running_copy_blocks_at_once_and_is_asked_to_show_its_window()
    {
        var d = Dir();
        using var first = SingleInstance.TryAcquire(d, out _)!;
        var shown = new ManualResetEventSlim();
        first.ShowRequested += shown.Set;
        first.ListenForShow();

        var sw = Stopwatch.StartNew();
        Assert.Null(SingleInstance.TryAcquire(d, out var outcome));
        Assert.Equal(SingleInstance.Outcome.AlreadyRunning, outcome);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), "a running copy is reported right away");

        Assert.True(SingleInstance.RequestShow(d, TimeSpan.FromSeconds(5)));
        Assert.True(shown.Wait(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Relaunch_while_the_old_copy_is_closing_waits_for_it_then_starts()
    {
        var d = Dir();
        var first = SingleInstance.TryAcquire(d, out _)!;
        first.MarkClosing();
        var release = Task.Run(async () => { await Task.Delay(700); first.Release(); });
        var second = SingleInstance.TryAcquire(d, out var outcome, waitForClosing: TimeSpan.FromSeconds(10), retryEvery: TimeSpan.FromMilliseconds(50));
        using (second)
        {
            Assert.NotNull(second);
            Assert.Equal(SingleInstance.Outcome.Acquired, outcome);
        }
        await release;
        // after Release the next start is immediate, and no show request is pending
        using var third = SingleInstance.TryAcquire(d, out _, waitForClosing: TimeSpan.Zero);
        Assert.NotNull(third);
        Assert.False(SingleInstance.RequestShow(d, TimeSpan.FromMilliseconds(300)));
    }
}
