using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-28] Stop force-quits the cab's whole tree by default. With ForceQuit off: graceful close, then force
/// stop after a short wait; a second press forces at once. Windows: process tree. Linux: the cab's descendants plus its
/// own Wine prefix's processes, never another cab's or the LM's.</summary>
public class CabForceStopTests
{
    [DllImport("libc", EntryPoint = "kill")] private static extern int SysKill(int pid, int sig);

    private sealed class Procs : ICabProcessControl
    {
        public readonly Dictionary<string, List<int>> ByExe = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<int> Exited = new();
        public readonly List<int> Asked = new();
        public readonly List<CabKillTarget> Trees = new();
        public bool CloseWorks, KillWorks = true;
        public IReadOnlyList<int> Find(string exePath) => ByExe.TryGetValue(Path.GetFullPath(exePath), out var l) ? l.Where(p => !Exited.Contains(p)).ToList() : new List<int>();
        public bool AskToClose(int pid) { Asked.Add(pid); if (CloseWorks) Exited.Add(pid); return true; }
        public bool HasExited(int pid) => Exited.Contains(pid);
        public void Kill(int pid) { Exited.Add(pid); }
        public IReadOnlyList<int> KillTree(CabKillTarget t) { Trees.Add(t); if (KillWorks) Exited.Add(t.Pid); return new[] { t.Pid, t.Pid + 1 }; }
    }

    private static string Game(TestClient c, string dir)
    {
        var game = Path.Combine(c.Dir, dir);
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, ExactExeRunningCheck.CabExe), new byte[64]);
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\nServer=127.0.0.1:28080\n");
        return game;
    }

    [Fact]
    public async Task Stop_force_quits_the_process_tree_at_once_by_default()
    {
        await using var c = await TestClient.Start();
        var a = Game(c, "CabA"); var b = Game(c, "CabB");
        var ea = c.Rt.Games.Add(a, "A"); var eb = c.Rt.Games.Add(b, "B");
        var p = new Procs { CloseWorks = false };
        p.ByExe[Path.GetFullPath(CabLauncher.ExeIn(a))] = new() { 4101 };
        p.ByExe[Path.GetFullPath(CabLauncher.ExeIn(b))] = new() { 4202 };
        c.Rt.SeatChange.Processes = p;
        c.Rt.SeatChange.KillWait = TimeSpan.FromMilliseconds(50);
        c.Rt.SeatChange.Delay = (_, _) => Task.CompletedTask;
        var r = await c.Rt.SeatChange.StopAsync(ea.Id, "test");
        Assert.True(r.Ok);
        Assert.Empty(p.Asked);
        var t = Assert.Single(p.Trees);
        Assert.Equal(4101, t.Pid);
        Assert.DoesNotContain(4202, p.Trees.Select(x => x.Pid));
        Assert.Contains(r.Steps, s => s.StartsWith("Force stop: ending the cab and everything it started"));
        Assert.Equal("stopped", c.Rt.SeatChange.StopStatus(ea.Name)!.Phase);
        _ = eb;
    }

    [Fact]
    public async Task A_cab_that_does_not_close_is_force_stopped_as_a_tree_and_a_cab_that_closes_is_not()
    {
        await using var c = await TestClient.Start();
        var a = Game(c, "CabA"); var b = Game(c, "CabB");
        var ea = c.Rt.Games.Add(a, "A"); var eb = c.Rt.Games.Add(b, "B");
        var p = new Procs { CloseWorks = false };
        p.ByExe[Path.GetFullPath(CabLauncher.ExeIn(a))] = new() { 4101 };
        p.ByExe[Path.GetFullPath(CabLauncher.ExeIn(b))] = new() { 4202 };
        c.Rt.SeatChange.Processes = p;
        c.Rt.SeatChange.ForceQuit = false;
        c.Rt.SeatChange.StopCloseWait = TimeSpan.FromMilliseconds(50); c.Rt.SeatChange.KillWait = TimeSpan.FromMilliseconds(50);
        c.Rt.SeatChange.Delay = (_, _) => Task.CompletedTask;
        var r = await c.Rt.SeatChange.StopAsync(ea.Id, "test");
        Assert.True(r.Ok);
        Assert.Equal(new[] { 4101 }, p.Asked);                       // asked first
        var t = Assert.Single(p.Trees);                              // then force-stopped as a tree
        Assert.Equal(4101, t.Pid);
        Assert.DoesNotContain(4202, p.Asked.Concat(p.Trees.Select(x => x.Pid)));
        Assert.Contains(r.Steps, s => s.Contains("everything it started"));
        Assert.Contains(r.Steps, s => s == "Ended 2 process(es) of this cab.");
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(Path.Combine(a, ".exvs2-prefix"), t.WinePrefix);   // this cab's own prefix only
            Assert.False(t.PrefixShared);
        }

        // a cab that closes by itself is never force-stopped
        p.CloseWorks = true;
        var r2 = await c.Rt.SeatChange.StopAsync(eb.Id, "test");
        Assert.True(r2.Ok);
        Assert.Single(p.Trees);
    }

    [Fact]
    public async Task A_second_press_while_it_is_closing_force_stops_at_once_and_a_third_is_refused()
    {
        await using var c = await TestClient.Start();
        var a = Game(c, "CabA");
        var ea = c.Rt.Games.Add(a, "A");
        var p = new Procs { CloseWorks = false, KillWorks = false };
        p.ByExe[Path.GetFullPath(CabLauncher.ExeIn(a))] = new() { 4101 };
        c.Rt.SeatChange.Processes = p;
        c.Rt.SeatChange.ForceQuit = false;
        c.Rt.SeatChange.StopCloseWait = TimeSpan.FromSeconds(60);      // the timeout would take a minute
        c.Rt.SeatChange.KillWait = TimeSpan.FromSeconds(3);
        var sw = Stopwatch.StartNew();
        var first = Task.Run(() => c.Rt.SeatChange.StopAsync(ea.Id, "test"));
        while (c.Rt.SeatChange.StopStatus(ea.Name) is not { Phase: "closing" }) await Task.Delay(20);
        var second = await c.Rt.SeatChange.StopAsync(ea.Id, "test again");
        Assert.True(second.Ok);
        Assert.Contains("Force-stopping", second.Message);
        while (c.Rt.SeatChange.StopStatus(ea.Name) is not { Phase: "force-closing" } && !first.IsCompleted) await Task.Delay(20);
        // while it is being ended (the kill hasn't worked yet), another press is refused
        var third = await c.Rt.SeatChange.StopAsync(ea.Id, "test third");
        Assert.False(third.Ok);
        Assert.Contains("already being force-stopped", third.Message);
        var r = await first;
        Assert.False(r.Ok);                                              // it never went away in this fake
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), "the second press must not wait out the 60 s close timeout");
        Assert.Single(p.Trees);
        Assert.Contains(r.Steps, s => s.StartsWith("Force stop: ending the cab and everything it started"));
    }

    [Fact]
    public async Task A_prefix_shared_with_another_running_cab_is_marked_shared_so_only_that_cabs_own_tree_goes()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var c = await TestClient.Start();
        var a = Game(c, "CabA"); var b = Game(c, "CabB");
        var ea = c.Rt.Games.Add(a, "A"); var eb = c.Rt.Games.Add(b, "B");
        var shared = Path.Combine(c.Dir, "sharedprefix");
        foreach (var n in new[] { "A", "B" }) c.Rt.Parity.Cabs.SaveProfile(new CabLaunchProfile { Name = n, Linux = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = "/nonexistent/proton", PrefixPath = shared } });
        var p = new Procs();
        p.ByExe[Path.GetFullPath(CabLauncher.ExeIn(a))] = new() { 1 };
        p.ByExe[Path.GetFullPath(CabLauncher.ExeIn(b))] = new() { 2 };
        c.Rt.SeatChange.Processes = p;
        var t = c.Rt.SeatChange.KillTargetFor(ea, 1);
        Assert.True(t.PrefixShared);
        Assert.Equal(Path.Combine(shared, "pfx"), t.WinePrefix);        // Proton keeps its Wine prefix in pfx
        p.Exited.Add(2);                                                 // the other cab closed: nothing is shared any more
        Assert.False(c.Rt.SeatChange.KillTargetFor(ea, 1).PrefixShared);
        _ = eb;
    }

    [Fact]
    public void Prefix_and_wineserver_come_from_the_cabs_own_runner_settings()
    {
        Assert.Equal("/g/.exvs2-prefix/pfx", CabKill.WinePrefix("/g", new LinuxRunner { Kind = RunnerKind.Proton }, windows: false));
        Assert.Equal("/g/.exvs2-prefix", CabKill.WinePrefix("/g", new LinuxRunner { Kind = RunnerKind.Wine }, windows: false));
        Assert.Equal("/own", CabKill.WinePrefix("/g", new LinuxRunner { Kind = RunnerKind.Umu, PrefixPath = "/own" }, windows: false));
        Assert.Null(CabKill.WinePrefix("/g", null, windows: true));
        var root = Path.Combine(Path.GetTempPath(), "exvs2-ws-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "files", "bin"));
        File.WriteAllText(Path.Combine(root, "files", "bin", "wineserver"), "");
        try
        {
            Assert.Equal(Path.Combine(root, "files", "bin", "wineserver"), CabKill.WineServer(new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = root }));
            Assert.Null(CabKill.WineServer(new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = "/nope" }));
            Assert.Null(CabKill.WineServer(null));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static Process Sleeper(string prefix, string? script = null)
    {
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(script ?? "exec sleep 120");
        psi.Environment["WINEPREFIX"] = prefix;
        return Process.Start(psi)!;
    }

    private static bool Alive(Process p) { try { p.Refresh(); return !p.HasExited && SysKill(p.Id, 0) == 0; } catch (InvalidOperationException) { return false; } }

    [Fact]
    public async Task Linux_force_kill_ends_this_cabs_tree_and_prefix_and_nothing_else()
    {
        if (!OperatingSystem.IsLinux()) return;
        var mine = "/tmp/exvs2-test-prefix-" + Guid.NewGuid().ToString("n")[..8] + "/pfx";
        var other = "/tmp/exvs2-test-prefix-" + Guid.NewGuid().ToString("n")[..8] + "/pfx";
        var procs = new List<Process>();
        try
        {
            var cab = Sleeper(mine, "sleep 120 & wait");          // the cab and a child it started
            var wineserver = Sleeper(mine);                          // same prefix, not a child (like wineserver / steam.exe)
            var otherCab = Sleeper(other);                           // another cab's prefix
            var unrelated = Sleeper("/tmp/not-a-prefix");
            procs.AddRange(new[] { cab, wineserver, otherCab, unrelated });
            await Task.Delay(400);
            var child = CabKill.DescendantsAndSelf(cab.Id).Single(x => x != cab.Id);
            var ended = CabKill.KillLinux(new CabKillTarget(cab.Id, mine), SysKill);
            Assert.Contains(cab.Id, ended); Assert.Contains(child, ended); Assert.Contains(wineserver.Id, ended);
            await Task.Delay(300);
            Assert.False(Alive(cab)); Assert.False(Alive(wineserver));
            Assert.True(SysKill(child, 0) != 0 || !File.Exists($"/proc/{child}/stat") || File.ReadAllText($"/proc/{child}/stat").Contains(") Z "), "the cab's child is gone");
            Assert.True(Alive(otherCab), "another cab's prefix is untouched");
            Assert.True(Alive(unrelated), "an unrelated process is untouched");
            Assert.DoesNotContain(Environment.ProcessId, ended);

            // a prefix shared with another running cab: only that cab's own tree, the rest of the prefix stays
            var cab2 = Sleeper(other, "sleep 120 & wait"); procs.Add(cab2);
            await Task.Delay(300);
            var ended2 = CabKill.KillLinux(new CabKillTarget(cab2.Id, other, null, PrefixShared: true), SysKill);
            Assert.Contains(cab2.Id, ended2); Assert.DoesNotContain(otherCab.Id, ended2);
            await Task.Delay(200);
            Assert.True(Alive(otherCab));
        }
        finally { foreach (var p in procs) { try { if (!p.HasExited) p.Kill(true); } catch { } } }
    }

    [Fact]
    public void Prefix_scan_matches_wineprefix_and_proton_compat_data_but_not_a_longer_path()
    {
        if (!OperatingSystem.IsLinux()) return;
        var fake = Path.Combine(Path.GetTempPath(), "exvs2-proc-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            void Proc(int pid, string env) { Directory.CreateDirectory(Path.Combine(fake, pid.ToString())); File.WriteAllText(Path.Combine(fake, pid.ToString(), "environ"), env); }
            Proc(11, "A=1\0WINEPREFIX=/c/g/.exvs2-prefix/pfx/\0");
            Proc(12, "STEAM_COMPAT_DATA_PATH=/c/g/.exvs2-prefix\0");
            Proc(13, "WINEPREFIX=/c/g/.exvs2-prefix2/pfx\0");
            Proc(14, "WINEPREFIX=/c/g/.exvs2-prefix/pfx/sub\0");
            Assert.Equal(new[] { 11, 12 }, CabKill.InPrefix("/c/g/.exvs2-prefix/pfx", fake).OrderBy(x => x));
        }
        finally { try { Directory.Delete(fake, true); } catch { } }
    }

    [Fact]
    public async Task Windows_force_stop_ends_the_process_tree()
    {
        if (!OperatingSystem.IsWindows()) return;
        var psi = new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 > nul") { UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        await Task.Delay(500);
        new CabProcessControl().KillTree(new CabKillTarget(p.Id));
        Assert.True(p.WaitForExit(5000));
    }

    [Fact]
    public void Home_cab_buttons_turn_into_Force_stop_and_the_new_messages_are_in_all_five_tables()
    {
        // [2026-12-01] the Client window is gone; Home's per-cab button turns into Force stop while the cab is closing
        var win = File.ReadAllText(Path.Combine(Repo(), "src/Exvs2.CardServer/Web/wwwroot/home.js"));
        Assert.Contains("\"Force stop\"", win);
        Assert.Contains("r.toggle.dataset.mode = forcing ? \"force\"", win);
        Assert.Contains("if (mode === \"force\")", win);
        Assert.Contains("This force-quits the game and everything it started", win);
        var wanted = new[]
        {
            "It didn't close in {0} s; ending the cab and everything it started (pid {1}).",
            "Stop pressed again from {0}: force-stopping now.",
            "Force-stopping {0} now.",
            "{0} is already being force-stopped.",
            "Force stop: ending it now…",
            "Force stop: ending the cab and everything it started (pid {0}).",
            "Ended {0} process(es) of this cab.",
        };
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset("i18n.en.json")!))!;
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
            foreach (var w in wanted) Assert.False(string.IsNullOrWhiteSpace(t[en.First(x => x.Value == w).Key]), loc + ": " + w);
        }
        var src = File.ReadAllText(Path.Combine(Repo(), "src/Exvs2.CardServer/Web/SeatRestart.cs"));
        foreach (var w in new[] { "Stop pressed again from {from}: force-stopping now.", "Force-stopping {shown} now.", "{shown} is already being force-stopped." })
            Assert.Contains(w, src);
    }

    private static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent!;
        return d!.FullName;
    }
}
