using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// A ban check that says blocked puts every cab this Client manages into offline cab mode.
/// A failed check leaves that alone. Clearing the ban does not clear a netcode fingerprint offline.
/// </summary>
public class BanOfflineTests
{
    const string Until = "2026-12-16T18:00:00Z";
    static readonly TimeZoneInfo East = TimeZoneInfo.CreateCustomTimeZone("test-east", TimeSpan.FromHours(-5), "test-east", "test-east");

    static void PointAtMatchmaker(TestClient c)
    {
        var path = c.Rt.Config.Path!;
        var cfg = ConfigLoader.Load(path);
        cfg.Config.Matchmaking.MatchUrl = "http://127.0.0.1:9/match";
        File.WriteAllText(path, JsonSerializer.Serialize(cfg.Config, ServerConfig.JsonOptions));
    }

    static string Cab(TestClient c, string name, string serial)
    {
        var dir = ParityFixtures.GameFolderOnline(c.Dir, name);
        File.AppendAllText(Path.Combine(dir, "config.ini"), "serial=" + serial + "\r\nIpAddress=127.0.0.1\r\n");
        c.Rt.Games.Add(dir, name);
        return dir;
    }

    [Fact]
    public void The_offline_banner_names_the_reason_and_a_timeout_end()
    {
        var ban = new ModerationView(new[] { new ModerationLine("x", "card_banned", "Griefing", null, "local", "card-ban") }, DateTimeOffset.UtcNow);
        Assert.Equal("Banned: Griefing. Offline play still works.", ModerationText.OfflineBanner(ban, East));
        var timeout = new ModerationView(new[] { new ModerationLine("x", "card_timeout", "Griefing", Until, "local", "card-timeout") }, DateTimeOffset.UtcNow);
        Assert.Equal("Timed out: Griefing until December 16, 2026, 1:00 PM. Offline play still works.", ModerationText.OfflineBanner(timeout, East));
    }

    [Fact]
    public async Task Adding_a_matchmaker_holds_cab_boots_until_the_first_ban_check()
    {
        await using var c = await TestClient.Start();
        var handler = new GateHandler();
        c.Rt.Moderation.Handler = () => handler;
        Cab(c, "CAB1", "FAKEPCB00001");
        PointAtMatchmaker(c);
        var check = c.Rt.Moderation.OnceAsync(CancellationToken.None);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(c.Rt.Moderation.HoldBoot);
        Assert.False(c.Rt.Server!.Context.Game.CabIntegrityBoot!(Redact.Serial("FAKEPCB00001"), IPAddress.Loopback));
        handler.Release.TrySetResult();
        await check;
        Assert.False(c.Rt.Moderation.HoldBoot);
        Assert.True(c.Rt.Server!.Context.Game.CabIntegrityBoot!(Redact.Serial("FAKEPCB00001"), IPAddress.Loopback));
    }

    [Fact]
    public async Task Blocked_puts_every_cab_offline_and_shows_the_reason()
    {
        await using var c = await TestClient.Start();
        var handler = new StickyHandler();
        c.Rt.Moderation.Handler = () => handler;
        c.Rt.Moderation.Zone = East;
        Cab(c, "CAB1", "FAKEPCB00001");
        Cab(c, "CAB2", "FAKEPCB00002");
        PointAtMatchmaker(c);

        var game = c.Rt.Server!.Context.Game;
        AssertHeldUntilChecked(c, game, "FAKEPCB00001");
        AssertHeldUntilChecked(c, game, "FAKEPCB00002");

        await c.Rt.Moderation.OnceAsync(CancellationToken.None);

        Assert.True(c.Rt.Moderation.CabsOffline);
        Assert.Contains("Banned: Griefing", c.Rt.Moderation.OfflineLine);
        Assert.Contains("Offline play still works.", c.Rt.Moderation.OfflineLine);
        Assert.False(game.CabIntegrityBoot!(Redact.Serial("FAKEPCB00001"), IPAddress.Loopback));
        Assert.False(game.CabIntegrityBoot!(Redact.Serial("FAKEPCB00002"), IPAddress.Loopback));
        Assert.True(game.CabLiveOffline!("anything"));
        Assert.True(game.CabIntegrityBlocked!(Redact.Serial("FAKEPCB00001")));

        var st = await c.Get("api/status?fresh=1");
        Assert.True(st["moderation"]!["blocked"]!.GetValue<bool>());
        Assert.Contains("Banned: Griefing", (string)st["banOffline"]!["text"]!);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("showBanOfflineBanner(status.banOffline)", js);
        Assert.Contains("ban-offline-banner", js);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task An_error_status_does_not_put_cabs_offline(int status)
    {
        await using var c = await TestClient.Start();
        var handler = new StickyHandler { Status = (HttpStatusCode)status, Body = """{"blocked":true,"error":"card_banned","reason":"Nope"}""" };
        c.Rt.Moderation.Handler = () => handler;
        Cab(c, "CAB1", "FAKEPCB00001");
        PointAtMatchmaker(c);
        var game = c.Rt.Server!.Context.Game;
        AssertHeldUntilChecked(c, game, "FAKEPCB00001");

        await c.Rt.Moderation.OnceAsync(CancellationToken.None);

        Assert.False(c.Rt.Moderation.CabsOffline);
        Assert.Null(c.Rt.Moderation.OfflineLine);
        Assert.True(game.CabIntegrityBoot!(Redact.Serial("FAKEPCB00001"), IPAddress.Loopback));
        Assert.False(game.CabLiveOffline!(Redact.Serial("FAKEPCB00001")));
        Assert.Contains(c.Rt.Log.Since(0, 5000), l => l.Text.Contains("ban check couldn't be read", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_network_error_or_broken_body_does_not_put_cabs_offline()
    {
        await using var c = await TestClient.Start();
        c.Rt.Moderation.Handler = () => new ThrowHandler();
        Cab(c, "CAB1", "FAKEPCB00001");
        PointAtMatchmaker(c);
        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        Assert.False(c.Rt.Moderation.CabsOffline);
        Assert.True(c.Rt.Server!.Context.Game.CabIntegrityBoot!(Redact.Serial("FAKEPCB00001"), IPAddress.Loopback));

        await using var c2 = await TestClient.Start();
        c2.Rt.Moderation.Handler = () => new StickyHandler { Body = "not json" };
        Cab(c2, "CAB1", "FAKEPCB00001");
        PointAtMatchmaker(c2);
        await c2.Rt.Moderation.OnceAsync(CancellationToken.None);
        Assert.False(c2.Rt.Moderation.CabsOffline);
        Assert.True(c2.Rt.Server!.Context.Game.CabIntegrityBoot!(Redact.Serial("FAKEPCB00001"), IPAddress.Loopback));
    }

    [Fact]
    public async Task A_later_clear_answer_lifts_ban_offline_so_cabs_can_boot_online()
    {
        await using var c = await TestClient.Start();
        var handler = new StickyHandler();
        c.Rt.Moderation.Handler = () => handler;
        Cab(c, "CAB1", "FAKEPCB00001");
        PointAtMatchmaker(c);
        var game = c.Rt.Server!.Context.Game;
        AssertHeldUntilChecked(c, game, "FAKEPCB00001");

        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        Assert.True(c.Rt.Moderation.CabsOffline);
        Assert.True(game.CabLiveOffline!(Redact.Serial("FAKEPCB00001")));

        handler.Body = """{"blocked":false}""";
        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        Assert.False(c.Rt.Moderation.CabsOffline);
        Assert.Null(c.Rt.Moderation.OfflineLine);
        Assert.False(game.CabLiveOffline!(Redact.Serial("FAKEPCB00001")));
        Assert.True(game.CabIntegrityBoot!(Redact.Serial("FAKEPCB00001"), IPAddress.Loopback));
        var st = await c.Get("api/status?fresh=1");
        Assert.True(st["moderation"] is null || st["moderation"]!.GetValueKind() == JsonValueKind.Null);
        Assert.True(st["banOffline"] is null || st["banOffline"]!.GetValueKind() == JsonValueKind.Null);
    }

    [Fact]
    public async Task Clearing_the_ban_does_not_clear_netcode_fingerprint_offline()
    {
        await using var c = await TestClient.Start();
        var handler = new StickyHandler();
        c.Rt.Moderation.Handler = () => handler;
        var dir = Cab(c, "CAB1", "FAKEPCB00001");
        File.WriteAllText(Path.Combine(dir, HookDllSettings.IniName), HookDllSettings.DefaultIni(lockNetcode: true).Replace("StallTrigger=4", "StallTrigger=8"), Encoding.ASCII);
        PointAtMatchmaker(c);
        var game = c.Rt.Server!.Context.Game;
        var entry = c.Rt.Games.List().First(g => g.Name == "CAB1");
        Assert.True(c.Rt.Parity.NetcodeGate.Fresh(entry).Blocks);
        AssertHeldUntilChecked(c, game, "FAKEPCB00001");

        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        Assert.True(c.Rt.Moderation.CabsOffline);
        Assert.True(c.Rt.Parity.NetcodeGate.Check(entry).Blocks);

        handler.Body = """{"blocked":false}""";
        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        Assert.False(c.Rt.Moderation.CabsOffline);
        Assert.True(c.Rt.Parity.NetcodeGate.Check(entry).Blocks);
        Assert.False(game.CabIntegrityBoot!(Redact.Serial("FAKEPCB00001"), IPAddress.Loopback));
        Assert.NotEmpty((await c.Get("api/op/netcode"))["cabs"]!.AsArray());
    }

    [Fact]
    public async Task A_failed_check_does_not_lift_a_ban_that_was_already_in_effect()
    {
        await using var c = await TestClient.Start();
        var handler = new StickyHandler();
        c.Rt.Moderation.Handler = () => handler;
        Cab(c, "CAB1", "FAKEPCB00001");
        PointAtMatchmaker(c);
        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        Assert.True(c.Rt.Moderation.CabsOffline);

        handler.Status = HttpStatusCode.Forbidden;
        handler.Body = "";
        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        Assert.True(c.Rt.Moderation.CabsOffline);
        Assert.True(c.Rt.Server!.Context.Game.CabLiveOffline!("pcb"));
    }

    [Fact]
    public async Task A_running_cab_that_booted_online_goes_offline_when_the_ban_starts()
    {
        await using var s = await TestServer.Start(WithMatchmaker());
        var cab = new FakeCab();
        s.Ctx.Game.CabIntegrityBoot = (_, _) => true;
        var live = false;
        s.Ctx.Game.CabLiveOffline = _ => live;
        var boot = await s.Send(cab.RegisterPcb());
        Assert.Contains(boot.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch);
        Assert.True((await s.Send(Ping(cab))).Ping.MatchmakingServer);

        live = true;
        Assert.False((await s.Send(Ping(cab))).Ping.MatchmakingServer);

        live = false;
        Assert.True((await s.Send(Ping(cab))).Ping.MatchmakingServer);
    }

    static ServerConfig WithMatchmaker()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.MatchUrl = "http://127.0.0.1:28999/match";
        cfg.Matchmaking.StunHost = "127.0.0.1";
        return cfg;
    }

    static Request Ping(FakeCab cab) { var r = cab.R(MethodType.MthdPing); r.Ping = new Request.Types.Ping(); return r; }

    /// <summary>A newly chosen matchmaker holds boots until its first ban check finishes. The background poll may already have finished that check.</summary>
    static void AssertHeldUntilChecked(TestClient c, GameService game, string serial)
    {
        var boot = game.CabIntegrityBoot!(Redact.Serial(serial), IPAddress.Loopback);
        if (!boot) return;
        // Boot is allowed only after that first check has finished. Re-read HoldBoot after the boot check so a poll that finishes between the two reads does not fail the test.
        Assert.False(c.Rt.Moderation.HoldBoot);
    }

    sealed class StickyHandler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Body { get; set; } = """{"blocked":true,"error":"card_banned","reason":"Griefing","scope":"local","kind":"card-ban"}""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") });
    }

    sealed class ThrowHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("down");
    }

    sealed class GateHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"blocked":false}""", Encoding.UTF8, "application/json") };
        }
    }
}
