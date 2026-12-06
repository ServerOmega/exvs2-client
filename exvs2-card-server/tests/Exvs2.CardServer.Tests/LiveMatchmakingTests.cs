using System.Net;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.Extensions.Logging.Abstractions;

namespace Exvs2.CardServer.Tests;

/// <summary>Live matchmaking switch: no card server restart, per-server secrets, pending while a match is on.</summary>
public class LiveMatchmakingTests
{
    private sealed class Recorder : HttpMessageHandler
    {
        public readonly List<(string Url, string? Secret)> Calls = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            lock (Calls) Calls.Add((r.RequestUri!.ToString(), r.Headers.TryGetValues("X-Tag-Secret", out var v) ? v.Single() : null));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
        }
    }

    private static MatchmakingConfig Mm(string label, string url) => new() { Label = label, MatchUrl = url };

    [Fact]
    public async Task Swap_ChangesUrlAndSecret_AndNeverCarriesTheOldSecret()
    {
        var rec = new Recorder();
        var live = new LiveMatchmaking(Mm("Server A", "http://10.0.0.1:28090/match"), "fake-a", NullLogger.Instance, () => rec);
        await live.RoomsFor(7, default);
        Assert.Equal(1, live.Generation);
        live.Swap(Mm("Server B", "http://10.0.0.2:28090/match"), null);
        await live.RoomsFor(7, default);
        Assert.Equal("Server B", live.Settings.Label);
        Assert.False(live.TagSecretSet);
        Assert.Equal(2, live.Generation);
        Assert.StartsWith("http://10.0.0.1:28090/tag", rec.Calls[0].Url);
        Assert.Equal("fake-a", rec.Calls[0].Secret);
        Assert.StartsWith("http://10.0.0.2:28090/tag", rec.Calls[1].Url);
        Assert.Null(rec.Calls[1].Secret);
        live.Swap(Mm("offline", ""), "fake-x");
        Assert.False(live.Configured);
    }

    [Fact]
    public async Task RegisterPcb_UsesTheServerSwitchedTo_WithoutRestart()
    {
        await using var c = await TestClient.Start();
        var server = c.Rt.Server!;
        var a = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:1", label = "Server A" }))["id"]!.GetValue<string>();
        var r = await c.Post($"api/op/servers/{a}/use", new { });
        Assert.False(r["pending"]!.GetValue<bool>());
        Assert.Same(server, c.Rt.Server);                         // same card server: not restarted
        Assert.False(c.Rt.Settings.RestartNeeded);
        var reply = await server.Context.Game.HandleAsync(new FakeCab().RegisterPcb(), default);
        Assert.Contains(reply.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch && i.Uri == "http://127.0.0.1:1/match");
        Assert.Contains(c.Rt.Log.Since(0, 5000), l => l.Text.Contains("switched live") && l.Text.Contains("Server A"));
    }

    [Fact]
    public async Task SwitchWaitsForTheMatch_ShowsPending_ThenApplies()
    {
        await using var c = await TestClient.Start();
        var a = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:1", label = "Server A", tagSecret = "fake-a" }))["id"]!.GetValue<string>();
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B", tagSecret = "fake-b" }))["id"]!.GetValue<string>();
        await c.Post($"api/op/servers/{a}/use", new { });
        var busy = true;
        c.Rt.MatchBusyCheck = () => busy;
        var r = await c.Post($"api/op/servers/{b}/use", new { });
        Assert.True(r["pending"]!.GetValue<bool>());
        Assert.Equal("Server A", c.Rt.Server!.Context.Matchmaking.Label);   // still on Server A during the match
        var list = await c.Get("api/op/servers");
        Assert.Equal("Server B", list["pending"]!["label"]!.GetValue<string>());
        var rows = list["servers"]!.AsArray();
        Assert.True(rows.Single(x => x!["id"]!.GetValue<string>() == a)!["active"]!.GetValue<bool>());
        Assert.True(rows.Single(x => x!["id"]!.GetValue<string>() == b)!["pending"]!.GetValue<bool>());
        Assert.False(c.Rt.TryApplyPendingSwitch());                   // match still on
        busy = false;
        Assert.True(c.Rt.TryApplyPendingSwitch());
        Assert.Equal("Server B", c.Rt.Server!.Context.Matchmaking.Label);
        Assert.Null(c.Rt.PendingMatchSwitch);
        Assert.False(c.Rt.Settings.RestartNeeded);
        var logs = string.Join("\n", c.Rt.Log.Since(0, 5000).Select(l => l.Text));
        Assert.Contains("pending", logs);
        Assert.DoesNotContain("fake-", logs);
    }

    [Fact]
    public async Task SwitchNow_AppliesAPendingSwitchOnOperatorRequest()
    {
        await using var c = await TestClient.Start();
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B" }))["id"]!.GetValue<string>();
        c.Rt.MatchBusyCheck = () => true;
        await c.Post($"api/op/servers/{b}/use", new { });
        Assert.NotNull(c.Rt.PendingMatchSwitch);
        Assert.True((await c.Post("api/op/servers/switch-now", new { }))["ok"]!.GetValue<bool>());
        Assert.Equal("Server B", c.Rt.Server!.Context.Matchmaking.Label);
    }

    [Fact]
    public async Task CancelPendingSwitch_KeepsTheCurrentServer_AndDoesNotApplyLater()
    {
        await using var c = await TestClient.Start();
        var a = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:1", label = "Server A", tagSecret = "fake-a" }))["id"]!.GetValue<string>();
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B", tagSecret = "fake-b" }))["id"]!.GetValue<string>();
        await c.Post($"api/op/servers/{a}/use", new { });
        c.Rt.MatchBusyCheck = () => true;
        Assert.True((await c.Post($"api/op/servers/{b}/use", new { }))["pending"]!.GetValue<bool>());
        Assert.Equal("Server A", c.Rt.Server!.Context.Matchmaking.Label);
        var list = await c.Get("api/op/servers");
        Assert.Equal("Server B", list["pending"]!["label"]!.GetValue<string>());
        Assert.Equal("Server A", list["pending"]!["currentLabel"]!.GetValue<string>());
        var cancel = await c.Post("api/op/servers/switch-cancel", new { });
        Assert.True(cancel["ok"]!.GetValue<bool>());
        Assert.Equal("Server A", cancel["label"]!.GetValue<string>());
        Assert.Null(c.Rt.PendingMatchSwitch);
        Assert.Equal("Server A", c.Rt.Server!.Context.Matchmaking.Label);
        Assert.Equal("http://127.0.0.1:1/match", c.Rt.SelectedMatchUrl());
        var after = await c.Get("api/op/servers");
        Assert.True(after["pending"] is null || after["pending"]!.GetValueKind() == System.Text.Json.JsonValueKind.Null);
        var rows = after["servers"]!.AsArray();
        Assert.True(rows.Single(x => x!["id"]!.GetValue<string>() == a)!["active"]!.GetValue<bool>());
        Assert.False(rows.Single(x => x!["id"]!.GetValue<string>() == b)!["pending"]!.GetValue<bool>());
        c.Rt.MatchBusyCheck = () => false;
        Assert.False(c.Rt.TryApplyPendingSwitch());
        Assert.Equal("Server A", c.Rt.Server!.Context.Matchmaking.Label);
        Assert.False((await c.Post("api/op/servers/switch-cancel", new { }))["ok"]!.GetValue<bool>());
        var logs = string.Join("\n", c.Rt.Log.Since(0, 5000).Select(l => l.Text));
        Assert.Contains("cancelled", logs);
        Assert.Contains("staying on Server A", logs);
        Assert.DoesNotContain("fake-", logs);
    }
}
