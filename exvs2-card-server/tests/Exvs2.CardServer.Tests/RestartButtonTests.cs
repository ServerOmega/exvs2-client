using System.Text.Json.Nodes;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>"Restart card server" (Client window + web status page): warnings, card server only, logged.</summary>
public class RestartButtonTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NothingRunning_NoWarnings()
    {
        var r = RestartRisk.From(null, false, 0, null, null, Now);
        Assert.Empty(r.Warnings); Assert.False(r.CabRunning); Assert.False(r.MatchLikely);
    }

    [Fact]
    public void RunningCab_ConnectedCabs_AndAGameInProgress_AreWarned()
    {
        var r = RestartRisk.From("EXVS2IB_V29", true, 2, Now.AddMinutes(-3), Now.AddMinutes(-20), Now);
        Assert.True(r.CabRunning); Assert.True(r.MatchLikely); Assert.Equal(2, r.OpenCabs);
        Assert.Contains(r.Warnings, w => w == RestartRisk.OpenCabsWarning(2));
        Assert.Contains(r.Warnings, w => w.Contains("3 min ago") && w.Contains("mid-match"));
        Assert.Contains(RestartRisk.CabSessionNote, r.ConfirmText("Restart the card server?")!);
    }

    [Fact]
    public void ResultSavedAfterTheCard_OrOldCard_IsNotAMatch()
    {
        Assert.False(RestartRisk.From(null, false, 0, Now.AddMinutes(-5), Now.AddMinutes(-1), Now).MatchLikely);
        Assert.False(RestartRisk.From(null, false, 0, Now.AddMinutes(-40), null, Now).MatchLikely);
    }

    [Fact]
    public async Task WebRestart_RestartsOnlyTheCardServer_AndLogsIt()
    {
        await using var c = await TestClient.Start();
        var check = await c.Get("api/op/cardserver/restart-check");
        Assert.Empty(check["warnings"]!.AsArray());
        var lmBefore = c.Rt.Lm;
        var before = c.Rt.Server;
        await c.Post("api/op/cardserver/restart", new { });
        for (int i = 0; i < 100 && ReferenceEquals(c.Rt.Server, before); i++) await Task.Delay(100);
        await c.WaitRestart();
        Assert.NotSame(before, c.Rt.Server);
        Assert.Same(lmBefore, c.Rt.Lm);
        var logs = c.Rt.Log.Since(0, 5000).Select(l => l.Text).ToList();
        Assert.Contains(logs, l => l.Contains("Card server restart requested from the web UI"));
        Assert.Contains(logs, l => l.Contains("Card server restarted"));
    }

    [Fact]
    public async Task ConfirmedRestart_ProceedsWhileACabIsRunning()
    {
        await using var c = await TestClient.Start();
        var folder = ParityFixtures.GameFolder(Path.Combine(c.Dir, "Games"), "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = folder, name = "V29" });
        var exe = Path.Combine(folder, Exvs2.CardServer.Local.Parity.ExactExeRunningCheck.CabExe);
        c.Rt.Parity.Cabs = new Exvs2.CardServer.Local.Parity.CabLauncher(c.Data, c.Rt.Games, new Exvs2.CardServer.Local.Parity.ExactExeRunningCheck(() => new string?[] { exe }));

        var chk = await c.Get("api/op/cardserver/restart-check");
        Assert.True(chk["cabRunning"]!.GetValue<bool>());
        Assert.Equal(1, chk["openCabs"]!.GetValue<int>());
        Assert.Equal(RestartRisk.OpenCabsWarning(1), chk["cabSession"]!.GetValue<string>());
        Assert.Contains(RestartRisk.OpenCabsWarning(1), chk["warnings"]!.AsArray().Select(x => x!.GetValue<string>()));

        var before = c.Rt.Server;
        var r = await c.Post("api/op/cardserver/restart", new { confirm = true });
        Assert.True(r["ok"]!.GetValue<bool>());
        for (int i = 0; i < 100 && ReferenceEquals(c.Rt.Server, before); i++) await Task.Delay(100);
        await c.WaitRestart();
        Assert.NotSame(before, c.Rt.Server);
        Assert.True(c.Rt.Started);
    }

    [Fact]
    public async Task RestartRoutes_AreOperatorOnly_AndSameOrigin()
    {
        await using var c = await TestClient.Start();
        using var bare = new HttpClient { BaseAddress = c.Http.BaseAddress };
        var r = await bare.PostAsync("api/op/cardserver/restart", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.False(r.IsSuccessStatusCode);
    }
}
