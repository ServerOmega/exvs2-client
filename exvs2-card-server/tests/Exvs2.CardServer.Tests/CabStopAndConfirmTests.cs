using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-20] Cab stops are per cab and concurrent (Stop all closes every cab at once, graceful then forced), disruptive
/// actions need a confirm while cabs run, and the Hub host box refuses a pasted relay token. Fake processes only.
/// </summary>
public sealed class CabStopAndConfirmTests
{
    /// <summary>Thread-safe fake: a pid exits when <see cref="ExitWhen"/> says so after it was asked (or when killed).</summary>
    private sealed class SlowProcs : ICabProcessControl
    {
        private readonly object _l = new();
        public readonly Dictionary<string, List<int>> ByExe = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<int> Asked = new(), Killed = new();
        private readonly HashSet<int> _exited = new();
        public Func<int, IReadOnlyCollection<int>, bool> ExitWhen = (_, _) => true;   // (pid, asked so far) → exits now?
        public IReadOnlyList<int> Find(string exePath) { lock (_l) return ByExe.TryGetValue(Path.GetFullPath(exePath), out var l) ? l.Where(p => !_exited.Contains(p)).ToList() : new List<int>(); }
        public bool AskToClose(int pid) { lock (_l) Asked.Add(pid); return true; }
        public bool HasExited(int pid)
        {
            lock (_l)
            {
                if (_exited.Contains(pid)) return true;
                if (Asked.Contains(pid) && ExitWhen(pid, Asked.ToList())) { _exited.Add(pid); return true; }
                return false;
            }
        }
        public void Kill(int pid) { lock (_l) { Killed.Add(pid); _exited.Add(pid); } }
    }

    private static string Game(TestClient c, string dir)
    {
        var game = Path.Combine(c.Dir, dir);
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, ExactExeRunningCheck.CabExe), new byte[64]);
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\nServer=127.0.0.1:28080\n");
        return game;
    }

    private static (SlowProcs Procs, List<string> Ids) Cabs(TestClient c, int n)
    {
        var procs = new SlowProcs(); var ids = new List<string>();
        for (int i = 0; i < n; i++)
        {
            var e = c.Rt.Games.Add(Game(c, "Cab" + i), "Cab" + i);
            procs.ByExe[Path.GetFullPath(CabLauncher.ExeIn(e.Path))] = new() { 7000 + i };
            ids.Add(e.Id);
        }
        c.Rt.SeatChange.Processes = procs;
        c.Rt.SeatChange.ForceQuit = false;   // these cases test ask-then-force; default Stop is force-quit
        c.Rt.SeatChange.Delay = (t, ct) => Task.Delay(TimeSpan.FromMilliseconds(10), ct);
        c.Rt.SeatChange.KillWait = TimeSpan.FromMilliseconds(500);
        return (procs, ids);
    }

    [Fact]
    public async Task Stopping_one_cab_does_not_block_stopping_another()
    {
        await using var c = await TestClient.Start();
        var (procs, ids) = Cabs(c, 2);
        var releaseA = false;
        procs.ExitWhen = (pid, _) => pid != 7000 || Volatile.Read(ref releaseA);
        c.Rt.SeatChange.StopCloseWait = TimeSpan.FromSeconds(10);

        var a = c.PostRaw("api/op/cabs/stop", new { name = ids[0] });           // A hangs while closing
        for (int i = 0; i < 200 && !procs.Asked.Contains(7000); i++) await Task.Delay(10);
        Assert.Equal("closing", c.Rt.SeatChange.StopStatus("Cab0")!.Phase);
        var cabs = await c.Get("api/op/cabs");
        Assert.Equal("closing", cabs["stops"]![ids[0]]!["phase"]!.GetValue<string>());

        var b = await c.Post("api/op/cabs/stop", new { name = ids[1] });        // B is not refused or queued behind A
        Assert.True(b["ok"]!.GetValue<bool>());
        Assert.False(a.IsCompleted);
        Assert.Contains("being stopped", c.Rt.Busy() ?? "");                    // an import waits for the stop
        // [2026-11-28] the same cab twice: the second press force-stops it at once (it used to be refused)
        var again = await c.PostRaw("api/op/cabs/stop", new { name = ids[0] });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Contains("Force-stopping", await again.Content.ReadAsStringAsync());

        var ra = await a;
        Assert.True(ra.IsSuccessStatusCode);
        Assert.Equal(new[] { 7000 }, procs.Killed);                             // only that cab, and only because of the second press
        Assert.Equal("stopped", c.Rt.SeatChange.StopStatus("Cab0")!.Phase);
        Assert.False(c.Rt.SeatChange.AnyStopping);
    }

    [Fact]
    public async Task Stop_all_closes_every_cab_at_the_same_time()
    {
        await using var c = await TestClient.Start();
        var (procs, _) = Cabs(c, 4);
        // a cab only closes once ALL four were asked: one-by-one stopping would never get there and would have to kill
        procs.ExitWhen = (_, asked) => asked.Count >= 4;
        c.Rt.SeatChange.StopCloseWait = TimeSpan.FromSeconds(3);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await c.Post("api/op/cabs/stop-all", new { });
        Assert.Equal(4, r["results"]!.AsArray().Count);
        Assert.All(r["results"]!.AsArray(), x => Assert.True(x!["ok"]!.GetValue<bool>()));
        Assert.Empty(procs.Killed);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), sw.Elapsed.ToString());
    }

    [Fact]
    public async Task A_cab_that_ignores_close_is_ended_after_the_short_wait_and_others_still_close()
    {
        await using var c = await TestClient.Start();
        var (procs, _) = Cabs(c, 3);
        procs.ExitWhen = (pid, _) => pid != 7001;                             // Cab1 never closes by itself
        c.Rt.SeatChange.StopCloseWait = TimeSpan.FromMilliseconds(200);
        var r = await c.Rt.Parity.StopAllAsync("test");
        Assert.All(r, x => Assert.True(x.Result.Ok, x.Result.Message));
        Assert.Equal(new[] { 7001 }, procs.Killed);
        Assert.Contains(r.Single(x => x.Name == "Cab1").Result.Steps, s => s.Contains("everything it started"));
        Assert.Equal(5, new SeatRestart(c.Rt).StopCloseWait.TotalSeconds);
    }

    [Fact]
    public async Task No_stop_during_a_card_import_and_no_seat_change_while_that_cab_stops()
    {
        await using var c = await TestClient.Start();
        var (procs, ids) = Cabs(c, 1);
        c.Rt.Importing = true;
        var r = await c.PostRaw("api/op/cabs/stop", new { name = ids[0] });
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("cards are being imported", await r.Content.ReadAsStringAsync());
        Assert.Empty(procs.Asked);
        c.Rt.Importing = false;
    }

    [Fact]
    public async Task Restart_and_port_change_need_a_confirm_while_a_cab_runs()
    {
        await using var c = await TestClient.Start();
        var folder = ParityFixtures.GameFolder(Path.Combine(c.Dir, "Games"), "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = folder, name = "V29" });
        var exe = Path.Combine(folder, ExactExeRunningCheck.CabExe);
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => new string?[] { exe }));

        var chk = await c.Get("api/op/cardserver/restart-check");
        Assert.Equal(RestartRisk.OpenCabsWarning(1), chk["cabSession"]!.GetValue<string>());
        var r = await c.PostRaw("api/op/cardserver/restart", new { });
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        var body = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        Assert.Equal("confirm", body["error"]!.GetValue<string>());
        Assert.Contains(RestartRisk.CabSessionNote, body["message"]!.GetValue<string>());
        var port = await c.PostRaw("api/op/settings/port", new { port = 28199, folders = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.Conflict, port.StatusCode);
        var portBody = JsonNode.Parse(await port.Content.ReadAsStringAsync())!;
        Assert.Contains(RestartRisk.CabSessionNote, portBody["message"]!.GetValue<string>());
        Assert.True(c.Rt.Started);

        // nothing running: no confirm needed (the restart itself is covered elsewhere)
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => Array.Empty<string?>()));
        Assert.Null(c.Rt.RestartCheck().ConfirmText("x"));
    }

    [Theory]
    [InlineData("hub.example.com", null)]
    [InlineData("203.0.113.7", null)]
    [InlineData("::1", null)]
    [InlineData("[2001:db8::1]", null)]
    [InlineData("localhost", null)]
    [InlineData("Fake0relay0token0for0tests0only0AAAAAAAAAAA", "relay token")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123", "relay token")]
    [InlineData("http://hub.example.com", "without http://")]
    [InlineData("hub.example.com:48100", "Hub port")]
    [InlineData("10.0.0", "Hub host must be")]
    [InlineData("hub_server", "Hub host must be")]
    [InlineData("my hub.com", "Hub host must be")]
    public void HubHost_is_an_address_not_a_token(string host, string? problem)
    {
        var p = LmSettings.HubHostProblem(host);
        if (problem is null) Assert.Null(p); else { Assert.NotNull(p); Assert.Contains(problem, p); Assert.DoesNotContain(host, p); }
    }

    [Fact]
    public async Task Settings_refuse_the_relay_token_as_hub_host_and_logs_never_show_host_or_token()
    {
        await using var c = await TestClient.Start();
        const string tok = "SIMtokenAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA0";
        var r = await c.PostRaw("api/op/settings", new { lm = new { mode = "relay", hubHost = tok, hubPort = 48100, detectMs = 0 }, relayToken = tok });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var text = await r.Content.ReadAsStringAsync();
        Assert.Contains("relay token in it", text);
        Assert.DoesNotContain(tok, text);
        // even in Local mode a host equal to the saved token is refused (it would sit in client.json)
        var r2 = await c.PostRaw("api/op/settings", new { lm = new { mode = "local", hubHost = tok, detectMs = 0 }, relayToken = tok });
        Assert.Equal(HttpStatusCode.BadRequest, r2.StatusCode);
        var bad = await c.PostRaw("api/op/settings", new { lm = new { mode = "relay", hubHost = "not a host", detectMs = 0 }, relayToken = tok });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        Assert.Equal("relaying to (hub) (port 1); (token hidden) (address hidden)", LmModule.ScrubText($"relaying to hub.example.com (port 1); {tok} 192.0.2.5", "hub.example.com", tok));
        var hubs = await c.Post("api/op/lm/hub-lms", new { host = tok, port = 48100, token = tok });
        Assert.False(hubs["ok"]!.GetValue<bool>());
        Assert.Contains("relay token", hubs["message"]!.GetValue<string>());
    }

    [Fact]
    public void Pages_have_stop_all_per_cab_status_and_confirm_retries()
    {
        string A(string n) => System.Text.Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
        Assert.Contains("id=\"stopall\"", A("cabs.html"));
        Assert.Contains("Stop all cabs", A("cabs.html"));
        var parity = A("parity.js");
        Assert.Contains("$(\"#stopall\")", parity);
        Assert.Contains("data.stops", parity);
        Assert.Contains("Closing…", parity);
        Assert.Contains("apiConfirm(\"/api/op/lm/switch\"", parity);
        var app = A("app.js");
        Assert.Contains("async function apiConfirm", app);
        Assert.Contains("apiConfirm(\"/api/op/lm/stop\")", app);
        Assert.Contains("apiConfirm(\"/api/op/settings/port\"", app);
        Assert.Contains("api(\"/api/op/cardserver/restart\", { confirm: true })", app);
        Assert.Contains("reconnect on their next request", A("index.html"));
        Assert.Contains("a cab mid-match may drop", A("index.html"));
        Assert.DoesNotContain("relay and cabs are not touched", A("index.html"));
    }
}
