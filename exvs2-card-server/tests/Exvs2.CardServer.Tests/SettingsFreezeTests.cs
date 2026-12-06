using System.Diagnostics;
using System.Net;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Web;
using static Exvs2.CardServer.Tests.ClientAutoNetworkTests;
namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-05] Windows players: the Client froze for seconds at a time, and the Settings page hung, because pages and Play waited
/// on programs the Client starts (netsh, PowerShell) on a slow PC. Pages never wait on a program, and the network check starts none
/// it doesn't need.
/// </summary>
public class SettingsFreezeTests
{
    static string Src(params string[] rel)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer"))) d = d.Parent;
        return File.ReadAllText(Path.Combine(new[] { d!.FullName, "src" }.Concat(rel).ToArray()));
    }

    static void Windows(TestClient c, Pc pc, out string game)
    {
        var an = c.Rt.AutoNetwork;
        an.Windows = true; an.Linux = false;
        an.Adapters = () => new[] { Nic("192.168.1.245", 0, "Ethernet") };
        an.Gateways = () => new Dictionary<string, IPAddress> { ["Ethernet"] = Ip("192.168.1.254") };
        an.Run = pc.Run;
        an.WindowsFirewallProbe = () => WindowsFirewallHint.None;
        game = Folder(c, "V29", "192.168.1.245", "192.168.1.245");
        c.Rt.Games.Add(game, "V29");
        Lan(c, savedLanIp: "192.168.1.245");
    }

    [Fact]
    public async Task On_windows_the_network_check_never_starts_netsh_and_never_reads_adapters_when_nothing_must_be_added()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc();
        Windows(c, pc, out _);
        var reads = 0;
        c.Rt.AutoNetwork.ReadNics = () => { reads++; return new List<NicInfo>(); };
        var snap = await c.Rt.AutoNetwork.TakeAsync();
        Assert.NotNull(snap);
        await c.Rt.AutoNetwork.RunAsync(user: false);
        await c.Rt.AutoNetwork.RunAsync(user: false, force: true);
        Assert.DoesNotContain(pc.Calls, x => x.Contains("netsh"));
        Assert.Empty(pc.Calls);          // nothing at all was started
        Assert.Equal(0, reads);          // the PowerShell adapter read is only for planning new addresses
    }

    [Fact]
    public async Task One_network_check_asks_the_network_manager_once_not_once_per_step()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); Plug(c, pc);
        c.Rt.Games.Add(Folder(c, "V29", "192.168.1.69", "192.168.1.245"), "V29");
        Lan(c);
        await c.Rt.AutoNetwork.RunAsync(user: false);
        Assert.Equal(1, pc.Calls.Count(x => x.StartsWith("nmcli") && x.Contains("--active")));
    }

    [Fact]
    public async Task The_pages_answer_at_once_while_every_program_the_client_starts_is_stuck()
    {
        await using var c = await TestClient.Start();
        var hang = new TaskCompletionSource<ProcResult>();
        var started = 0;
        var an = c.Rt.AutoNetwork;
        an.Linux = true; an.Windows = false;
        an.Run = (_, _, _, ct) => { Interlocked.Increment(ref started); return hang.Task.WaitAsync(ct); };
        an.ForeignLmProbe = () => null;
        var game = Folder(c, "V29", "127.0.0.1", "127.0.0.1");
        c.Rt.Games.Add(game, "V29");
        Lan(c);
        foreach (var u in new[] { "api/status", "api/op/settings", "api/op/games", "api/op/cabs", "api/op/lan-hint", "api/op/netip", "api/op/hook-options" })
        {
            var sw = Stopwatch.StartNew();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var r = await c.Http.GetAsync(u, cts.Token);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"{u} took {sw.ElapsedMilliseconds} ms");
            Assert.True((int)r.StatusCode < 500, $"{u}: {(int)r.StatusCode}");
        }
        hang.TrySetResult(new ProcResult(1, "", ""));
    }

    [Fact]
    public async Task Play_goes_on_when_another_network_check_is_still_running()
    {
        await using var c = await TestClient.Start();
        var hang = new TaskCompletionSource<ProcResult>();
        var an = c.Rt.AutoNetwork;
        an.Linux = true; an.Windows = false;
        an.Run = (_, _, _, ct) => hang.Task.WaitAsync(ct);   // the watcher's check is stuck on a program
        an.ForeignLmProbe = () => null;
        c.Rt.Games.Add(Folder(c, "V29", "127.0.0.1", "127.0.0.1"), "V29");
        Lan(c);
        c.Rt.Parity.NetworkCheckWait = TimeSpan.FromMilliseconds(300);
        var stuck = an.RunAsync(user: false);
        await Task.Delay(200);
        Assert.False(stuck.IsCompleted);
        var sw = Stopwatch.StartNew();
        await c.Rt.Parity.HealNetworkAsync(default);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"Play waited {sw.ElapsedMilliseconds} ms");
        var skipped = await an.RunAsync(user: false, maxWait: TimeSpan.FromMilliseconds(50));
        Assert.Equal(AutoNetworkResult.Skipped, skipped.State);
        hang.TrySetResult(new ProcResult(1, "", ""));
        await stuck;
    }

    [Fact]
    public async Task Kick_runs_one_check_at_a_time_and_remembers_one_more()
    {
        await using var c = await TestClient.Start();
        var gate = new TaskCompletionSource<ProcResult>();
        var started = 0;
        var an = c.Rt.AutoNetwork;
        an.Linux = true; an.Windows = false;
        an.Run = (_, _, _, ct) => { Interlocked.Increment(ref started); return gate.Task.WaitAsync(ct); };
        an.ForeignLmProbe = () => null;
        an.Debounce = TimeSpan.Zero; an.PollEvery = TimeSpan.FromHours(1);
        an.Start();
        for (var i = 0; i < 20; i++) an.Kick();   // twenty network events at once
        await Task.Delay(300);
        Assert.Equal(1, started);                  // one check is running, not twenty waiting on the same program
        gate.TrySetResult(new ProcResult(1, "", ""));
    }

    sealed class CountingPs : IPowerShell
    {
        public int Runs;
        public PsResult Run(string script, TimeSpan timeout) { Interlocked.Increment(ref Runs); return new(0, "[]"); }
        public PsResult RunElevated(string scriptFile, string resultFile, TimeSpan timeout) => new(0, "");
    }

    [Fact]
    public void The_adapter_list_from_powershell_is_reused_until_a_fresh_read_is_asked_for()
    {
        var ps = new CountingPs();
        var ips = new MultiCabIps(Path.GetTempPath(), ps);
        ips.ReadAdaptersCached(TimeSpan.Zero);               // fresh
        var after = ps.Runs;
        ips.ReadAdaptersCached(TimeSpan.FromMinutes(1));
        ips.ReadAdaptersCached(TimeSpan.FromMinutes(1));
        Assert.Equal(after, ps.Runs);                        // no more PowerShell runs
        ips.ReadAdaptersCached(TimeSpan.Zero);               // the Refresh button
        Assert.Equal(after + 1, ps.Runs);
        MultiCabIps.ForgetCachedAdapters();
        ips.ReadAdaptersCached(TimeSpan.FromMinutes(1));
        Assert.Equal(after + 2, ps.Runs);
    }

    [Fact]
    public void The_lan_adapter_list_is_reused_for_a_moment_and_forgotten_on_request()
    {
        var a = LmLanPick.EnumerateCached();
        Assert.Same(a, LmLanPick.EnumerateCached());
        LmLanPick.InvalidateCache();
        Assert.NotSame(a, LmLanPick.EnumerateCached());
    }

    [Fact]
    public void The_dev_menu_dll_is_read_again_only_when_the_file_changed()
    {
        var dir = Directory.CreateTempSubdirectory("dllmemo").FullName;
        try
        {
            var p = Path.Combine(dir, DevMenuSupport.DllName);
            File.WriteAllBytes(p, new byte[64]);
            Assert.False(DevMenuSupport.DllKnowsKey(dir));
            Assert.False(DevMenuSupport.DllKnowsKey(dir));
            // same size, newer time: must be looked at again
            var bytes = new byte[64]; System.Text.Encoding.ASCII.GetBytes(DevMenuSupport.Key).CopyTo(bytes, 0);
            File.WriteAllBytes(p, bytes); File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddMinutes(5));
            Assert.True(DevMenuSupport.DllKnowsKey(dir));
            File.Delete(p);
            Assert.Null(DevMenuSupport.DllKnowsKey(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task The_windows_process_list_and_the_card_file_are_not_read_again_for_every_field()
    {
        // Source-level guard for the Windows-only list reuse (the box can't run Windows processes).
        var src = Src("Exvs2.CardServer.Local", "GameFiles", "CabRunning.cs");
        Assert.Contains("WindowsProcessNames()", src);
        Assert.Contains("ProcessListFor", src);
        Assert.Contains("CabRunningCheck.ForgetProcessList();", Src("Exvs2.CardServer.Local", "Parity", "CabLauncher.cs").Replace("GameFiles.", ""));
        var gf = Src("Exvs2.CardServer.Local", "GameFiles", "GameFolderService.cs");
        Assert.Contains("var cc = CabCards.Get(e.Id);", gf);
        Assert.DoesNotContain("CabCards.Get(e.Id)?.Masked", gf);
        await Task.CompletedTask;
    }

    [Fact]
    public void The_page_scripts_never_stack_polls_behind_a_slow_answer()
    {
        var js = Src("Exvs2.CardServer", "Web", "wwwroot", "app.js");
        var head = js[..Math.Min(js.Length, 1400)];
        Assert.Contains("window.setInterval = (fn, ms, ...args)", head);
        Assert.Contains("if (waiting) return;", head);
        Assert.Contains("setTimeout(done, 20000)", head);
    }

    [Fact]
    public void Windows_has_no_netsh_call_in_the_network_check()
    {
        var src = Src("Exvs2.CardServer", "Web", "ClientAutoNetwork.cs");
        Assert.DoesNotContain("\"netsh\"", src);
    }
}
