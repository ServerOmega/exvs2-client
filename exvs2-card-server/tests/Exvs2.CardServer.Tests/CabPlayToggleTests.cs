using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Items 26-28 (2026-11-19): Game folders list, per-cab Play/Stop toggle, "Start with Play" ticks. Synthetic folders only;
/// no game or process is started: the process control is a fake.</summary>
public class CabPlayToggleTests
{
    private sealed class FakeProcs : ICabProcessControl
    {
        public readonly Dictionary<string, List<int>> ByExe = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<int> Asked = new(), Killed = new();
        public readonly HashSet<int> Exited = new();
        public bool CloseWorks = true;
        public IReadOnlyList<int> Find(string exePath) => ByExe.TryGetValue(Path.GetFullPath(exePath), out var l) ? l.Where(p => !Exited.Contains(p)).ToList() : new List<int>();
        public bool AskToClose(int pid) { Asked.Add(pid); if (CloseWorks) Exited.Add(pid); return true; }
        public bool HasExited(int pid) => Exited.Contains(pid);
        public void Kill(int pid) { Killed.Add(pid); Exited.Add(pid); }
    }

    private static string Game(TestClient c, string dir, bool card = false)
    {
        var game = Path.Combine(c.Dir, dir);
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, ExactExeRunningCheck.CabExe), new byte[64]);
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\nServer=127.0.0.1:28080\n");
        if (card) File.WriteAllText(Path.Combine(game, "card.ini"), "[card]\r\naccessCode=x\r\nchipId=y\r\n");
        return game;
    }

    [Fact]
    public async Task Stop_closes_only_that_cabs_exact_pid_and_never_another_cab()
    {
        await using var c = await TestClient.Start();
        var a = Game(c, "CabA"); var b = Game(c, "CabB");
        var ea = c.Rt.Games.Add(a, "A"); c.Rt.Games.Add(b, "B");
        var procs = new FakeProcs { CloseWorks = false };
        procs.ByExe[Path.GetFullPath(CabLauncher.ExeIn(a))] = new() { 4101 };
        procs.ByExe[Path.GetFullPath(CabLauncher.ExeIn(b))] = new() { 4202 };
        c.Rt.SeatChange.Processes = procs;
        c.Rt.SeatChange.CloseWait = TimeSpan.FromMilliseconds(50); c.Rt.SeatChange.StopCloseWait = TimeSpan.FromMilliseconds(50); c.Rt.SeatChange.KillWait = TimeSpan.FromMilliseconds(50);
        c.Rt.SeatChange.Delay = (_, _) => Task.CompletedTask;

        var r = await c.Post("api/op/cabs/stop", new { name = ea.Id });
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Empty(procs.Asked);
        Assert.Equal(new[] { 4101 }, procs.Killed);            // force-quit of that cab's tree (default)
        Assert.DoesNotContain(4202, procs.Asked.Concat(procs.Killed));

        // not running: says so, touches nothing
        var again = await c.Post("api/op/cabs/stop", new { name = ea.Id });
        Assert.Contains("wasn't running", again["message"]!.GetValue<string>());
        Assert.Single(procs.Killed);
    }

    [Fact]
    public async Task Start_with_Play_is_saved_per_folder_id_defaults_on_and_Play_with_none_ticked_starts_no_cab()
    {
        await using var c = await TestClient.Start();
        var e = c.Rt.Games.Add(Game(c, "CabA"), "A");
        Assert.True(e.LaunchWithPlay);
        var cabs = await c.Get("api/op/cabs");
        Assert.True(cabs["cabs"]!.AsArray().Single()!["launchWithPlay"]!.GetValue<bool>());

        await c.Post("api/op/cabs/launch-with-play", new { name = e.Id, on = false });
        Assert.False(c.Rt.Games.Find(e.Id).LaunchWithPlay);
        c.Rt.Games.Rename(e.Id, "A2");                              // survives a rename (stored by id in the list)
        Assert.False(c.Rt.Games.Find(e.Id).LaunchWithPlay);
        Assert.Contains("\"LaunchWithPlay\": false", File.ReadAllText(Path.Combine(c.Data, "gamefolders.json")));

        // older lists without the field load as ticked
        var games = await c.Get("api/op/games");
        Assert.False(games["folders"]!.AsArray().Single()!["launchWithPlay"]!.GetValue<bool>());

        // none ticked: Play gets the card server ready (LM is Off: cabs may still start, but none are ticked) and starts no cab
        var play = await c.Post("api/op/cabs/play", new { });
        Assert.Empty(play["results"]!.AsArray());
        Assert.Contains("No cab is ticked for Play", play["hint"]!.GetValue<string>());
    }

    private sealed class NotRunning : IExeRunningCheck { public string? Running(string exePath) => null; }

    [Fact]
    public async Task Main_Play_starts_only_the_ticked_cabs_and_Stop_closes_the_running_ones_by_pid()
    {
        await using var c = await TestClient.Start();
        var a = c.Rt.Games.Add(Game(c, "CabA"), "A"); var b = c.Rt.Games.Add(Game(c, "CabB"), "B"); var d = c.Rt.Games.Add(Game(c, "CabC"), "C");
        var started = new List<string>();
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new NotRunning(), start: psi => { started.Add(Path.GetFileName(psi.WorkingDirectory.TrimEnd('/', '\\'))); return 1; },
            delay: (_, _) => Task.CompletedTask);
        c.Rt.Parity.Settings.ExternalLm = true;   // the test LM is Off: use "another LM is running" so the start order passes
        await c.Post("api/op/cabs/launch-with-play", new { name = b.Id, on = false });

        var r = await c.Post("api/op/cabs/play", new { });
        Assert.Equal(new[] { "CabA", "CabC" }, started);
        Assert.Equal(2, r["results"]!.AsArray().Count);

        // nothing ticked: no cab starts, the hint says why
        started.Clear();
        await c.Post("api/op/cabs/launch-with-play", new { name = a.Id, on = false });
        await c.Post("api/op/cabs/launch-with-play", new { name = d.Id, on = false });
        var none = await c.Post("api/op/cabs/play", new { });
        Assert.Empty(started);
        Assert.Contains("No cab is ticked for Play", none["hint"]!.GetValue<string>());

        // a cab's own Play works regardless of its tick
        var one = await c.Post("api/op/cabs/play-one", new { name = b.Id });
        Assert.True(one["result"]!["started"]!.GetValue<bool>());

        // main Stop: only running cabs, each by its own pid
        var procs = new FakeProcs();
        procs.ByExe[Path.GetFullPath(CabLauncher.ExeIn(c.Rt.Games.Find(a.Id).Path))] = new() { 5101 };
        procs.ByExe[Path.GetFullPath(CabLauncher.ExeIn(c.Rt.Games.Find(d.Id).Path))] = new() { 5303 };
        c.Rt.SeatChange.Processes = procs; c.Rt.SeatChange.Delay = (_, _) => Task.CompletedTask;
        var stop = await c.Post("api/op/cabs/stop-all", new { });
        Assert.Equal(2, stop["results"]!.AsArray().Count);
        Assert.Empty(procs.Asked);
        Assert.Equal(new[] { 5101, 5303 }, procs.Killed.OrderBy(x => x));
        Assert.True(c.Rt.Started);   // card server keeps running
    }

    [Fact]
    public async Task Pages_have_the_folder_list_toggle_and_hidden_add_form()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var games = await c.Http.GetStringAsync("games");
        Assert.Contains("id=\"addfolderbtn\"", games);
        Assert.Contains("<form id=\"addform\" class=\"row card\" hidden>", games);
        Assert.Contains("id=\"cabrows\"", games);
        Assert.Contains("cabfolders-wrap", games);
        Assert.DoesNotContain("id=\"folderrows\"", games);
        Assert.DoesNotContain("class=\"tbl folderlist\"", games);
        var js = await c.Http.GetStringAsync("app.js");
        Assert.Contains("function bindFolderSettings", js);
        Assert.Contains("if (typeof pages.cabs === \"function\") await pages.cabs();", js);
        var g = js[js.IndexOf("function bindFolderSettings", StringComparison.Ordinal)..js.IndexOf("pages.patches = async", StringComparison.Ordinal)];
        Assert.Contains("openId = (!modal && openId === id) ? null : id", g);     // one editor open at a time (a dialog on Cabs and Game folders)
        Assert.Contains("/api/op/games/preview", g); Assert.Contains("/api/op/games/undo", g); Assert.Contains("/api/op/games/remove", g);
        var cabsHtml = await c.Http.GetStringAsync("cabs");
        Assert.Contains("Start with Play all</th>", cabsHtml);
        Assert.Contains("No LM</th>", cabsHtml);
        Assert.Contains("id=\"nolm\"", cabsHtml);
        Assert.Contains("Start without LM", cabsHtml);
        Assert.Contains("typically shows an LM error", cabsHtml);
        Assert.Contains("no TEST menu setting", cabsHtml);
        Assert.Contains("Gamepad play</th>", cabsHtml);
        Assert.Contains("Actions</th>", cabsHtml);
        Assert.Contains("id=\"preview\"", cabsHtml);
        Assert.Contains("id=\"pvok\"", cabsHtml);
        var pj = await c.Http.GetStringAsync("parity.js");
        Assert.Contains("/api/op/cabs/play-one", pj); Assert.Contains("/api/op/cabs/stop", pj); Assert.Contains("/api/op/cabs/launch-with-play", pj);
        Assert.Contains("/api/op/cabs/start-without-lm", pj); Assert.Contains("withoutLm", pj);
        Assert.Contains("bindFolderSettings", pj);
        Assert.Contains("emptyRow(9,", pj);   // With Play, No LM, Cab, State, server, Gamepad, Actions, Seat, Runner
        Assert.Contains("previewPad", pj);
        Assert.Contains("useGamePad", pj);
        Assert.Contains("openSettings", pj);
        Assert.Contains("text: \"Settings\"", pj);
        Assert.Contains("button.cabtoggle.danger", await c.Http.GetStringAsync("app.css"));
        // the row tick is the saved "with Play" choice; the top Play becomes a red Stop while cabs run
        Assert.Contains("aria-label\": `Start ${c.name} with Play all`", pj);
        Assert.DoesNotContain("r.withPlay", pj);
        Assert.Contains("/api/op/cabs/stop-all", js);
        Assert.Contains("b.classList.toggle(\"danger\", stop)", js);
        Assert.Contains("button.play.danger", await c.Http.GetStringAsync("app.css"));
    }

    [Fact]
    public async Task Start_without_LM_is_saved_per_folder_and_lets_play_skip_the_LM()
    {
        await using var c = await TestClient.Start();
        var a = c.Rt.Games.Add(Game(c, "CabA"), "A");
        var b = c.Rt.Games.Add(Game(c, "CabB"), "B");
        Assert.False(a.StartWithoutLm);
        var cabs = await c.Get("api/op/cabs");
        Assert.False(cabs["cabs"]!.AsArray().First(x => x!["id"]!.GetValue<string>() == a.Id)!["startWithoutLm"]!.GetValue<bool>());

        var set = await c.Post("api/op/cabs/start-without-lm", new { name = a.Id, on = true });
        Assert.True(set["startWithoutLm"]!.GetValue<bool>());
        Assert.True(c.Rt.Games.Find(a.Id).StartWithoutLm);
        c.Rt.Games.Rename(a.Id, "A2");
        Assert.True(c.Rt.Games.Find(a.Id).StartWithoutLm);
        Assert.Contains("\"StartWithoutLm\": true", File.ReadAllText(Path.Combine(c.Data, "gamefolders.json")));

        var started = new List<string>();
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new NotRunning(), start: psi => { started.Add(Path.GetFileName(psi.WorkingDirectory.TrimEnd('/', '\\'))); return 1; },
            delay: (_, _) => Task.CompletedTask);
        c.Rt.Parity.Settings.ExternalLm = false;

        // LM Off: Play starts every ticked cab (A is marked "no LM", B is not) and logs one warning.
        var offWarns = () => c.Rt.Log.Since(0, 5000).Count(l => l.Level == "warn" && l.Source == "cabs" && l.Text == ClientParity.LmOffLaunchWarning);
        var beforeOff = offWarns();
        var offPlay = await c.Post("api/op/cabs/play", new { });
        Assert.Equal(new[] { "CabA", "CabB" }, started);
        Assert.Equal(2, offPlay["results"]!.AsArray().Count);
        Assert.Equal(beforeOff + 1, offWarns());
        foreach (var g in new[] { a, b }) c.Rt.Parity.Cabs.Closed(CabLauncher.ExeIn(g.Path));

        // Official LM missing: Play still needs the LM when a ticked cab is not marked "no LM".
        started.Clear();
        c.Rt.Settings.Lm.Mode = LmMode.Official;
        c.Rt.Settings.Lm.OfficialExePath = "";
        await c.Rt.Lm.ApplyAsync(c.Rt.Settings.Lm);
        var mixed = await c.PostRaw("api/op/cabs/play", new { });
        var mixedBody = await mixed.Content.ReadAsStringAsync();
        Assert.False(mixed.IsSuccessStatusCode);
        Assert.Contains("LM", mixedBody);
        Assert.Empty(started);

        await c.Post("api/op/cabs/launch-with-play", new { name = b.Id, on = false });
        var play = await c.Post("api/op/cabs/play", new { });
        Assert.Equal(new[] { "CabA" }, started);
        Assert.Single(play["results"]!.AsArray());
        c.Rt.Parity.Cabs.Closed(CabLauncher.ExeIn(a.Path));

        started.Clear();
        var refused = await c.PostRaw("api/op/cabs/play-one", new { name = b.Id });
        var refusedBody = await refused.Content.ReadAsStringAsync();
        Assert.False(refused.IsSuccessStatusCode);
        Assert.Contains("LM", refusedBody);

        var launch = await c.Post("api/op/cabs/start", new { names = new[] { b.Id }, withoutLm = true });
        Assert.Equal(new[] { "CabB" }, started);
        Assert.False(c.Rt.Games.Find(b.Id).StartWithoutLm);   // per-launch flag is not saved
        Assert.False(c.Rt.Parity.Settings.ExternalLm);
    }
    }
