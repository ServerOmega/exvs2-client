using System.Diagnostics;
using Exvs2.CardServer.Local.Input;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-05] Players: the Controls page's live pad view freezes. The pad list check used to run the driver probe while holding a
/// lock every page request waited on, the live poll had no time limit (one unanswered ask ended it for good), and a failed pad
/// list reload threw the list away. A slow driver or a slow reload can't hold the page up or stop the live view any more.
/// </summary>
public class ControllerPageFreezeTests
{
    static string Text(string f) => System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(f)!);

    sealed class SlowPads : IPadSource
    {
        public bool Available => true;
        public volatile string Sig = "x:0;d:";
        public readonly ManualResetEventSlim Release = new(true);
        public int Probes;
        public volatile bool Throw;
        public IReadOnlyList<PadDevice> List() => Array.Empty<PadDevice>();
        public IReadOnlyList<PadState> States() => Array.Empty<PadState>();
        public string Probe()
        {
            Interlocked.Increment(ref Probes);
            Release.Wait();
            if (Throw) throw new InvalidOperationException("driver");
            return Sig;
        }
    }

    [Fact]
    public async Task Pad_check_never_holds_page_requests_behind_a_slow_driver()
    {
        var src = new SlowPads();
        var now = DateTime.UtcNow;
        var w = new PadWatch(src, () => now, TimeSpan.FromSeconds(1)) { Wait = TimeSpan.FromMilliseconds(50) };
        Assert.Equal(0, w.Check());          // first probe is the baseline

        src.Release.Reset();                 // the driver stops answering
        src.Sig = "x:0;d:1/2/3/Pad";
        now = now.AddSeconds(2);
        var sw = Stopwatch.StartNew();
        var first = w.Check();               // starts the probe, waits only Wait for it
        Assert.True(sw.ElapsedMilliseconds < 1000, "the asker waited on the driver");
        Assert.Equal(0, first);

        // Every page request that arrives while the probe hangs gets the last revision straight away, with no second probe.
        var tasks = Enumerable.Range(0, 20).Select(_ => Task.Run(() => { var t = Stopwatch.StartNew(); var r = w.Check(); return (r, t.ElapsedMilliseconds); })).ToArray();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(tasks, t => { Assert.True(t.IsCompletedSuccessfully); Assert.Equal(0, t.Result.r); Assert.True(t.Result.ElapsedMilliseconds < 1000); });
        Assert.Equal(2, src.Probes);

        src.Release.Set();                   // the driver answers: the plug-in is noticed
        SpinWait.SpinUntil(() => w.Rev == 1, 3000);
        Assert.Equal(1, w.Rev);
    }

    [Fact]
    public void Pad_check_counts_a_change_when_the_driver_answers_in_time_and_ignores_a_failed_probe()
    {
        var src = new SlowPads();
        var now = DateTime.UtcNow;
        var w = new PadWatch(src, () => now, TimeSpan.FromSeconds(1));
        Assert.Equal(0, w.Check());
        now = now.AddSeconds(2); src.Sig = "x:0,1;d:";
        Assert.Equal(1, w.Check());          // answered at once: same call sees the new revision
        now = now.AddSeconds(2); src.Throw = true;
        Assert.Equal(1, w.Check());          // a driver hiccup is not a change
        now = now.AddSeconds(2); src.Throw = false;
        Assert.Equal(1, w.Check());          // and the same pads again are not one either
        now = now.AddMilliseconds(500);
        Assert.Equal(1, w.Check());          // not older than Every: no new probe
        Assert.Equal(4, src.Probes);
    }

    [Fact]
    public void Live_poll_is_limited_in_time_and_a_failed_reload_keeps_the_pad_list()
    {
        var js = Text("binds.js");
        // the live ask gives up after 4 s and the pad list ask after 15 s
        Assert.Contains("api(\"/api/op/pads/state\", undefined, { timeoutMs: 4000 })", js);
        Assert.Contains("api(\"/api/op/pads\", undefined, { timeoutMs: 15000 })", js);
        // the live view does not wait for a list reload, and starts only one at a time
        Assert.DoesNotContain("await loadServerPads({ announce: true })", js);
        Assert.Contains("!padsLoading", js);
        // a reload the poll started that fails keeps the list that is on screen
        Assert.Contains("if (!next && announce && srv?.available)", js);
        // the poll loop always schedules itself again, and backs off while the Client is not answering
        Assert.Contains("srvFails", js);
        // no DOM write when the live text did not change
        Assert.Contains("if (td.textContent !== text) td.textContent = text;", js);
        var app = Text("app.js");
        Assert.Contains("async function api(path, body, limit)", app);
        Assert.Contains("ac.abort()", app);
        Assert.Contains("The Client didn't answer in time.", app);
    }

    [Fact]
    public void Windows_pad_reads_share_one_read_and_one_hid_scan()
    {
        var src = File.ReadAllText(FindSrc("Exvs2.CardServer.Local", "Input", "PadDevices.cs"));
        Assert.Contains("Monitor.TryEnter(_stGate, StateWait)", src);
        var sys = File.ReadAllText(FindSrc("Exvs2.CardServer.Local", "Input", "WindowsPadSystem.cs"));
        Assert.Contains("Monitor.TryEnter(_hidGate, have ? 0 : Timeout.Infinite)", sys);
    }

    static string FindSrc(params string[] rel)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer"))) d = d.Parent;
        return Path.Combine(new[] { d!.FullName, "src" }.Concat(rel).ToArray());
    }
}
