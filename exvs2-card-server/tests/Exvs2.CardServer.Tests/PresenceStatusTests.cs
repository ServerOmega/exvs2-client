using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08 presence] The player list's main menu / practice status reaches the matchmaker, and a cab that is still running
/// keeps reporting to the server it booted with after a live server switch.</summary>
public sealed class PresenceStatusTests
{
    private sealed class Capture : HttpMessageHandler
    {
        public JsonNode? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.Content is not null) Body = JsonNode.Parse(await req.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }

    private sealed class HoldingPresence(StubMatchmaker mm, bool fail) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _inner = new(mm, disposeHandler: false);
        public readonly TaskCompletionSource Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _hold = 1;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = req.Content is null ? null : JsonNode.Parse(await req.Content.ReadAsStringAsync(ct));
            var hold = req.RequestUri!.AbsolutePath == "/tag/presence" && body?["leave"] is null
                && Interlocked.Exchange(ref _hold, 0) == 1;
            if (hold)
            {
                Held.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            var response = await _inner.SendAsync(req, ct);
            if (!hold || !fail) return response;
            response.Dispose();
            return new(HttpStatusCode.ServiceUnavailable);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task Presence_carries_the_activity_word_and_its_age()
    {
        var h = new Capture();
        var pl = new PlayerListClient(h);
        await pl.SendAsync("http://mm.example:28090/match", "fake-secret",
            new PresenceReport(1000001, "ANN", false, "wired", "stable") { Activity = "menu", ActivityAgeSeconds = 42 }, default);
        Assert.Equal("menu", h.Body!["activity"]!.GetValue<string>());
        Assert.Equal(42, h.Body!["activityAgeSeconds"]!.GetValue<int>());

        await pl.SendAsync("http://mm.example:28090/match", "fake-secret",
            new PresenceReport(1000001, "ANN", false, "wired", "stable") { Activity = "practice", ActivityAgeSeconds = 99999 }, default);
        Assert.Equal("practice", h.Body!["activity"]!.GetValue<string>());
        Assert.Equal(3600, h.Body!["activityAgeSeconds"]!.GetValue<int>());   // the server's own limit

        await pl.SendAsync("http://mm.example:28090/match", "fake-secret",
            new PresenceReport(1000001, "ANN", false, "wired", "stable") { Activity = "training", ActivityAgeSeconds = 8 }, default);
        Assert.Equal("training", h.Body!["activity"]!.GetValue<string>());
        Assert.Equal(8, h.Body!["activityAgeSeconds"]!.GetValue<int>());

        // only the known words go out; anything else, or nothing, clears it
        await pl.SendAsync("http://mm.example:28090/match", "fake-secret",
            new PresenceReport(1000001, "ANN", false, "wired", "stable") { Activity = "192.168.1.5", ActivityAgeSeconds = 5 }, default);
        Assert.Null(h.Body!["activity"]);
        Assert.Null(h.Body!["activityAgeSeconds"]);
        await pl.SendAsync("http://mm.example:28090/match", "fake-secret", new PresenceReport(1000001, "ANN", false, "wired", "stable"), default);
        Assert.Null(h.Body!["activity"]);
    }

    [Fact]
    public async Task A_card_in_reports_main_menu_to_the_matchmaker()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        await ParityWebTests.CardIn(c, FakeCard.Make(61));
        await ParityWebTests.Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence" && JsonNode.Parse(x.Body)!["name"] is not null));
        var body = mm.Snapshot().Where(x => x.Path == "/tag/presence").Select(x => JsonNode.Parse(x.Body)!).Last(b => b["name"] is not null);
        Assert.Equal("menu", body["activity"]?.GetValue<string>());
        Assert.InRange(body["activityAgeSeconds"]!.GetValue<int>(), 0, 60);
    }

    [Fact]
    public void Pins_keep_the_first_server_per_folder_and_let_go_when_the_cab_closes()
    {
        var pins = new CabMatchPins();
        pins.Pin("E:/cab1", "http://old.example/match", "old-secret");
        pins.Pin("E:/cab1", "http://newer.example/match", "newer-secret");   // a second switch: the older server is the true one
        pins.Pin("E:/cab2", "", "x");
        pins.Pin("E:/cab3", "http://old.example/match", "");
        Assert.Equal(1, pins.Count);
        Assert.Equal(("http://old.example/match", "old-secret"), pins.For(new[] { "E:/none", "e:/CAB1" }));
        Assert.Null(pins.For(new[] { "E:/none" }));
        pins.Release(f => true);
        Assert.Equal(1, pins.Count);
        pins.Release(f => false);
        Assert.Equal(0, pins.Count);
    }

    [Fact]
    public async Task After_a_live_switch_a_running_cabs_card_keeps_reporting_to_the_server_the_cab_booted_with()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        c.Rt.Games.Add(dir, "CAB1");
        await ParityWebTests.CardIn(c, FakeCard.Make(62));
        var id = c.Rt.Parity.Here.Active().Single();
        Assert.Equal("fake-tag-secret-for-tests", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);
        await ParityWebTests.Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence"));
        await Task.Delay(200);                                // the report is on record once it has been answered

        c.Rt.Parity.CabRunningOverride = _ => true;          // the cab keeps running through the switch
        c.Rt.MatchBusyCheck = () => false;
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B", tagSecret = "fake-b" }))["id"]!.GetValue<string>();
        var r = await c.Post($"api/op/servers/{b}/use", new { });
        Assert.False(r["pending"]!.GetValue<bool>());
        await Task.Delay(300);                                // AfterLiveSwitchAsync runs in the background

        // the card is still reported to the old server: that is where the running cab searches
        Assert.Equal("fake-tag-secret-for-tests", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);
        var n0 = mm.Snapshot().Count(x => x.Path == "/tag/presence");
        await c.Rt.Parity.SendAsync(new[] { id }, CancellationToken.None);
        Assert.All(mm.Snapshot().Where(x => x.Path == "/tag/presence").Skip(n0), x => Assert.Equal("fake-tag-secret-for-tests", x.Secret));
        Assert.DoesNotContain(mm.Snapshot(), x => x.Secret == "fake-b");
        Assert.DoesNotContain(mm.Snapshot(), x => x.Path == "/tag/presence" && JsonNode.Parse(x.Body)!["leave"] is not null);   // no leave sent to the old server

        // the cab is closed: the next start reads the new server, so the card reports there
        c.Rt.Parity.CabRunningOverride = _ => false;
        await c.Rt.Parity.SendAsync(new[] { id }, CancellationToken.None);
        Assert.Equal("fake-b", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);
        Assert.Contains(mm.Snapshot(), x => x.Path == "/tag/presence" && x.Secret == "fake-b");
    }

    [Fact]
    public async Task A_new_boot_replaces_the_presence_pin_without_a_closed_heartbeat()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        c.Rt.Games.Add(dir, "CAB1");
        await ParityWebTests.CardIn(c, FakeCard.Make(63));
        var id = Assert.Single(c.Rt.Parity.Here.Active());
        await c.Rt.Parity.SendAsync(new[] { id }, default);
        c.Rt.Parity.CabRunningOverride = _ => true;
        c.Rt.MatchBusyCheck = () => false;
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B", tagSecret = "fake-b" }))["id"]!.GetValue<string>();
        await c.Post($"api/op/servers/{b}/use", new { });
        await c.Rt.Moderation.OnceAsync(default);
        Assert.Equal("fake-tag-secret-for-tests", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);

        var other = ParityFixtures.GameFolderOnline(c.Dir, "CAB2");
        File.AppendAllText(Path.Combine(other, "config.ini"), "IpAddress=127.0.0.2\r\n");
        c.Rt.Games.Add(other, "CAB2");
        c.Rt.Parity.CabPins.Pin(other, "http://127.0.0.1:9/match", "other-secret");
        c.Rt.Parity.NetGate.ReadLive = (_, now) => new(now, -1, null, null, null, null,
            Array.Empty<Exvs2.CardServer.Local.GameFiles.HookLivePeer>(), null,
            new(true, 1, 1, 9, 0, 1, 7, 1, 1));
        File.WriteAllText(Path.Combine(dir, "lmnfig.ini"), "[config]\r\nIpAddress=10.55.0.10\r\n");
        var monitor = new FakeCab("FAKELM000001").RegisterPcb();
        monitor.RegisterPcb.PcbType = PcbType.PcbLiveMonitor;
        await c.Rt.Server!.Context.Game.HandleAsync(monitor, IPAddress.Parse("10.55.0.10"), default);
        Assert.Equal("fake-tag-secret-for-tests", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);
        var response = await c.Rt.Server!.Context.Game.HandleAsync(new FakeCab().RegisterPcb(), IPAddress.Loopback, default);
        Assert.Equal(Error.Success, response.Error);
        Assert.Contains(response.RegisterPcb.ServerInfo, s => s.ServerType == ServerType.SrvMatch && s.Uri == "http://127.0.0.1:2/match");
        await c.Rt.Parity.SendAsync(new[] { id }, default);
        Assert.Equal("fake-b", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);
        var reports = mm.Snapshot().Where(x => x.Path == "/tag/presence").ToList();
        Assert.Contains(reports, x => x.Secret == "fake-tag-secret-for-tests" && JsonNode.Parse(x.Body)!["leave"] is not null);
        var last = reports.Last(x => JsonNode.Parse(x.Body)!["leave"] is null);
        Assert.Equal("fake-b", last.Secret);
        Assert.NotNull(JsonNode.Parse(last.Body)!["hookKey"]);
        Assert.Equal("other-secret", c.Rt.Parity.CabPins.For(new[] { other })!.Value.Secret);

        var next = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:3", label = "Server C", tagSecret = "fake-c" }))["id"]!.GetValue<string>();
        await c.Post($"api/op/servers/{next}/use", new { });
        await c.Rt.Parity.SendAsync(new[] { id }, default);
        Assert.Equal("fake-b", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task An_old_inflight_heartbeat_cannot_restore_the_previous_boots_destination(int oldOutcome)
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        c.Rt.Games.Add(dir, "CAB1");
        await ParityWebTests.CardIn(c, FakeCard.Make(64));
        var id = Assert.Single(c.Rt.Parity.Here.Active());
        await c.Rt.Parity.SendAsync(new[] { id }, default);
        c.Rt.Parity.CabRunningOverride = _ => true;
        c.Rt.MatchBusyCheck = () => false;
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B", tagSecret = "fake-b" }))["id"]!.GetValue<string>();
        await c.Post($"api/op/servers/{b}/use", new { });
        await c.Rt.Moderation.OnceAsync(default);
        var held = new HoldingPresence(mm, fail: oldOutcome == 1);
        c.Rt.Parity.Remote = new PlayerListClient(held);
        using var cancel = new CancellationTokenSource();
        var oldSend = c.Rt.Parity.SendAsync(new[] { id }, cancel.Token);
        try
        {
            await held.Held.Task.WaitAsync(TimeSpan.FromSeconds(5));
            c.Rt.Parity.NetGate.ReadLive = (_, now) => new(now, -1, null, null, null, null,
                Array.Empty<Exvs2.CardServer.Local.GameFiles.HookLivePeer>(), null,
                new(true, 1, 1, 9, 0, 1, 7, 1, 1));
            await c.Rt.Server!.Context.Game.HandleAsync(new FakeCab().RegisterPcb(), IPAddress.Loopback, default);
            Assert.Equal("fake-b", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);
            if (oldOutcome == 2) cancel.Cancel();
        }
        finally { held.Release.TrySetResult(); }
        await oldSend;
        await c.Rt.Parity.SendAsync(new[] { id }, default);
        var reports = mm.Snapshot().Where(x => x.Path == "/tag/presence").ToList();
        Assert.Contains(reports, x => x.Secret == "fake-tag-secret-for-tests" && JsonNode.Parse(x.Body)!["leave"] is not null);
        Assert.DoesNotContain(reports, x => x.Secret == "fake-b" && JsonNode.Parse(x.Body)!["leave"] is not null);
        Assert.Equal("fake-b", reports.Last().Secret);
        Assert.NotNull(JsonNode.Parse(reports.Last().Body)!["hookKey"]);
    }

    [Fact]
    public async Task The_boot_notification_uses_the_generated_response_after_online_gating()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var lifetime = c;
        var game = c.Rt.Server!.Context.Game;
        game.CabIntegrityBoot = (_, _) => true;
        game.CabOnlineGate = (_, _) => false;
        var notified = false;
        string? actual = "not called";
        var heldBoot = false;
        game.CabinetMatchmakingRegistered += (_, _, url, held) => { notified = true; actual = url; heldBoot = held; };
        var response = await game.HandleAsync(new FakeCab().RegisterPcb(), IPAddress.Loopback, default);
        Assert.DoesNotContain(response.RegisterPcb.ServerInfo, x => x.ServerType == ServerType.SrvMatch);
        Assert.True(notified);
        Assert.Null(actual);
        Assert.True(heldBoot);
    }

    [Fact]
    public void An_old_process_down_check_cannot_release_a_new_registration()
    {
        var pins = new CabMatchPins();
        pins.Pin("cab", "http://old.example/match", "old-secret");
        pins.Release(folder =>
        {
            pins.Registered(folder, "http://new.example/match", "new-secret");
            return false;
        });
        Assert.Equal(("http://new.example/match", "new-secret"), pins.For(new[] { "cab" }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_boot_without_a_usable_presence_target_keeps_the_running_cabs_pin(int reason)
    {
        var (c, _) = await ParityWebTests.Start();
        await using var _ = c;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        c.Rt.Games.Add(dir, "CAB1");
        await ParityWebTests.CardIn(c, FakeCard.Make(65));
        var id = Assert.Single(c.Rt.Parity.Here.Active());
        await c.Rt.Parity.SendAsync(new[] { id }, default);
        c.Rt.Parity.CabRunningOverride = _ => true;
        c.Rt.MatchBusyCheck = () => false;
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B", tagSecret = "fake-b" }))["id"]!.GetValue<string>();
        await c.Post($"api/op/servers/{b}/use", new { });
        // the running cab booted with the first server, so its presence stays there after the switch
        Assert.Equal("fake-tag-secret-for-tests", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);

        // the cab restarts, but a gate holds that boot offline: it gets no matchmaker, so nothing moves
        c.Rt.Parity.NetGate.ReadLive = (_, now) => new(now, -1, null, null, null, null,
            Array.Empty<Exvs2.CardServer.Local.GameFiles.HookLivePeer>(), null,
            new(true, 1, 1, 9, 0, 1, 7, 1, 1));
        var game = c.Rt.Server!.Context.Game;
        game.CabIntegrityBoot = (_, _) => reason != 0;
        game.CabOnlineGate = (_, _) => reason != 1;
        if (reason == 2) game.GateMatchmaking = _ => new() { MatchUrl = "" };
        if (reason == 3)
        {
            c.Rt.Servers.ClearSecret(b);
            File.WriteAllText(Path.Combine(c.Data, "tag.secret"), "");
        }
        var held = await game.HandleAsync(new FakeCab().RegisterPcb(), IPAddress.Loopback, default);
        if (reason != 3) Assert.DoesNotContain(held.RegisterPcb.ServerInfo, s => s.ServerType == ServerType.SrvMatch);
        else Assert.Contains(held.RegisterPcb.ServerInfo, s => s.ServerType == ServerType.SrvMatch);
        Assert.Equal("fake-tag-secret-for-tests", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);

        // the next boot that passes its checks does move it to the server it was given
        game.CabOnlineGate = (_, _) => true;
        game.CabIntegrityBoot = (_, _) => true;
        game.GateMatchmaking = null;
        File.WriteAllText(Path.Combine(c.Data, "tag.secret"), "fake-b");
        var ok = await game.HandleAsync(new FakeCab().RegisterPcb(), IPAddress.Loopback, default);
        Assert.Contains(ok.RegisterPcb.ServerInfo, s => s.ServerType == ServerType.SrvMatch && s.Uri == "http://127.0.0.1:2/match");
        Assert.Equal("fake-b", c.Rt.Parity.PresenceTarget(id)!.Value.Secret);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_boot_rebind_uses_the_pcb_tag_when_the_address_is_missing_or_ambiguous(bool sharedAddress)
    {
        var (c, _) = await ParityWebTests.Start();
        await using var _ = c;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        // config.ini lists another address than the one the request comes from, so only the PCB tag identifies the folder
        var address = sharedAddress ? "127.0.0.1" : "127.0.0.9";
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=" + address + "\r\nserial=" + FakeCab.DefaultSerial + "\r\n");
        var folder = c.Rt.Games.Add(dir, "CAB1");
        c.Rt.Parity.CabRunningOverride = _ => true;
        if (sharedAddress)
        {
            var other = ParityFixtures.GameFolderOnline(c.Dir, "CAB2");
            File.AppendAllText(Path.Combine(other, "config.ini"), "IpAddress=127.0.0.1\r\nserial=OTHER-CAB\r\n");
            c.Rt.Games.Add(other, "CAB2");
            c.Rt.Parity.CabPins.Pin(other, "http://old.example/match", "other-secret");
        }
        c.Rt.MatchBusyCheck = () => false;
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B", tagSecret = "fake-b" }))["id"]!.GetValue<string>();
        await c.Post($"api/op/servers/{b}/use", new { });
        await c.Rt.Moderation.OnceAsync(default);
        c.Rt.Parity.NetGate.ReadLive = (_, now) => new(now, -1, null, null, null, null,
            Array.Empty<Exvs2.CardServer.Local.GameFiles.HookLivePeer>(), null,
            new(true, 1, 1, 9, 0, 1, 7, 1, 1));
        Assert.Equal("fake-tag-secret-for-tests", c.Rt.Parity.CabPins.For(new[] { folder.Path })!.Value.Secret);
        var response = await c.Rt.Server!.Context.Game.HandleAsync(new FakeCab().RegisterPcb(), IPAddress.Loopback, default);
        Assert.Contains(response.RegisterPcb.ServerInfo, s => s.ServerType == ServerType.SrvMatch && s.Uri == "http://127.0.0.1:2/match");
        Assert.Equal("fake-b", c.Rt.Parity.CabPins.For(new[] { folder.Path })!.Value.Secret);
        if (sharedAddress)
            Assert.Equal("other-secret", c.Rt.Parity.CabPins.For(new[] { Path.Combine(c.Dir, "CAB2") })!.Value.Secret);
    }
}
