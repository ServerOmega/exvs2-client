using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-21] Per-cab matchmaking server and import of gamedata-defaults.json from a previous Client folder.</summary>
public class CabMatchServerTests
{
    [Fact]
    public void Lookup_returns_the_folder_only_when_its_PCB_IP_is_unique()
    {
        var folders = new (string Id, string? PcbIp)[] { ("a", "10.8.0.2"), ("b", "10.8.0.3"), ("c", "10.8.0.2") };
        Assert.Equal("b", CabMatchLookup.FolderIdForIp(folders, IPAddress.Parse("10.8.0.3")));
        Assert.Null(CabMatchLookup.FolderIdForIp(folders, IPAddress.Parse("10.8.0.2")));
        Assert.Null(CabMatchLookup.FolderIdForIp(folders, IPAddress.Parse("10.8.0.9")));
        Assert.Equal("b", CabMatchLookup.FolderIdForIp(folders, IPAddress.Parse("::ffff:10.8.0.3")));
        Assert.True(CabMatchLookup.IpIsUnique(new[] { "10.8.0.3", "10.8.0.4" }, "10.8.0.3"));
        Assert.False(CabMatchLookup.IpIsUnique(new[] { "10.8.0.2", "10.8.0.2" }, "10.8.0.2"));
    }

    [Fact]
    public void Existing_folders_default_to_the_Client_server_and_SetMatchServer_saves()
    {
        var data = Path.Combine(Path.GetTempPath(), "exvs2ms-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(data);
        try
        {
            File.WriteAllText(Path.Combine(data, "gamefolders.json"), """[{"Id":"aaaaaaaaaaaa","Name":"Old","Path":"C:\\Games\\X","LaunchWithPlay":true}]""");
            var g = new GameFolderService(data);
            var e = Assert.Single(g.List());
            Assert.True(string.IsNullOrEmpty(e.MatchServerId));
            g.SetMatchServer(e.Id, "bbbbbbbbbbbb");
            Assert.Equal("bbbbbbbbbbbb", g.Find(e.Id).MatchServerId);
            g.SetMatchServer(e.Id, "");
            Assert.True(string.IsNullOrEmpty(g.Find(e.Id).MatchServerId));
            Assert.Throws<GameFolderException>(() => g.SetMatchServer(e.Id, "not-a-hex-id!"));
        }
        finally { Directory.Delete(data, true); }
    }

    [Fact]
    public async Task RegisterPcb_uses_the_folder_server_for_that_cabs_IP_and_keeps_it_until_the_next_boot()
    {
        await using var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, "cardserver.json");
            var cfg = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"]!["matchUrl"] = "http://server-a.example.invalid:28090/match";
            cfg["matchmaking"]!["label"] = "Server A";
            File.WriteAllText(path, cfg.ToJsonString());
        });
        var laIp = IPAddress.Parse("10.8.0.2");
        var twIp = IPAddress.Parse("10.8.0.3");
        var laDir = ParityFixtures.GameFolderOnline(c.Dir, "EXVS2IB_V29");
        var twDir = ParityFixtures.GameFolderOnline(c.Dir, "EXVS2IB_V29_P3");
        File.AppendAllText(Path.Combine(laDir, "config.ini"), "IpAddress=10.8.0.2\r\n");
        File.AppendAllText(Path.Combine(twDir, "config.ini"), "IpAddress=10.8.0.3\r\n");
        var laFold = c.Rt.Games.Add(laDir, "Cab 1");
        var twFold = c.Rt.Games.Add(twDir, "Cab 3");
        Assert.True(string.IsNullOrEmpty(laFold.MatchServerId));

        var tw = (await c.Post("api/op/servers/add", new { matchUrl = "server-c.example.invalid:28090", label = "Server C", tagSecret = "fake-secret-tw", confirmPlainHttp = "true" }))["id"]!.GetValue<string>();
        await c.Post("api/op/games/match-server", new { id = twFold.Id, serverId = tw });

        var games = await c.Get("api/op/games");
        Assert.Equal(tw, games["match"]![twFold.Id]!["id"]!.GetValue<string>());
        Assert.Contains("more than one matchmaking server", games["matchSplitWarning"]!.GetValue<string>());
        Assert.DoesNotContain("fake-secret-tw", games.ToJsonString());

        var game = c.Rt.Server!.Context.Game;
        // [2026-12-06 netcode active] these cabs booted with a working hook (its live file says the netcode is on)
        c.Rt.Parity.NetGate.ReadLive = (_, now) => new Exvs2.CardServer.Local.GameFiles.HookLiveSnap(now, -1, null, null, null, null,
            Array.Empty<Exvs2.CardServer.Local.GameFiles.HookLivePeer>(), null, new Exvs2.CardServer.Local.GameFiles.HookLiveStatus(true, 1, 1, 9, 0, 1, 7, 1, 1));
        var cab = new FakeCab();
        async Task<string> MatchUri(IPAddress ip)
        {
            var resp = await game.HandleAsync(cab.RegisterPcb(), ip, CancellationToken.None);
            return resp.RegisterPcb.ServerInfo.Single(i => i.ServerType == ServerType.SrvMatch).Uri;
        }

        Assert.Equal("http://server-a.example.invalid:28090/match", await MatchUri(laIp));
        var twReg = await game.HandleAsync(cab.RegisterPcb(), twIp, CancellationToken.None);
        Assert.Equal("http://server-c.example.invalid:28090/match", twReg.RegisterPcb.ServerInfo.Single(i => i.ServerType == ServerType.SrvMatch).Uri);
        Assert.Contains(twReg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvStun && i.Uri == "server-c.example.invalid");

        // changing the setting while the cab is already registered keeps the pinned server until the next boot
        await c.Post("api/op/games/match-server", new { id = twFold.Id, serverId = "" });
        Assert.Equal("http://server-c.example.invalid:28090/match", c.Rt.Parity.Match.ForIp(twIp)!.MatchUrl);
        var ping = new Request { Type = MethodType.MthdPing, RequestId = "p1", PcbSerial = cab.Serial, Ping = new Request.Types.Ping() };
        await game.HandleAsync(ping, twIp, CancellationToken.None);
        Assert.Equal("http://server-c.example.invalid:28090/match", c.Rt.Parity.Match.ForIp(twIp)!.MatchUrl);

        // a new RegisterPcb is a new boot: it picks up the Client default
        Assert.Equal("http://server-a.example.invalid:28090/match", await MatchUri(twIp));
        Assert.Null(c.Rt.Parity.Match.ForIp(twIp));
    }

    [Fact]
    public async Task LoadCard_presence_target_is_the_cabs_server_and_leaves_when_it_changes()
    {
        await using var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, "cardserver.json");
            var cfg = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"]!["matchUrl"] = "http://server-a.example.invalid:28090/match";
            cfg["matchmaking"]!["label"] = "Server A";
            File.WriteAllText(path, cfg.ToJsonString());
        });
        File.WriteAllText(Path.Combine(c.Data, "tag.secret"), "fake-secret-a");
        var tw = (await c.Post("api/op/servers/add", new { matchUrl = "server-c.example.invalid:28090", label = "Server C", tagSecret = "fake-secret-tw", confirmPlainHttp = "true" }))["id"]!.GetValue<string>();
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "EXVS2IB_V29_P3");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=10.8.0.3\r\n");
        var fold = c.Rt.Games.Add(dir, "Cab 3");
        await c.Post("api/op/games/match-server", new { id = fold.Id, serverId = tw });

        var game = c.Rt.Server!.Context.Game;
        var cab = new FakeCab();
        var card = FakeCard.Make(3);
        var ip = IPAddress.Parse("10.8.0.3");
        await game.HandleAsync(cab.RegisterPcb(), ip, CancellationToken.None);
        var pre = await game.HandleAsync(cab.PreLoad(card), ip, CancellationToken.None);
        Assert.Equal(Error.Success, pre.Error);
        var session = pre.PreLoadCard.SessionId;
        uint pilot;
        if (pre.PreLoadCard.IsNewCard)
        {
            var reg = await game.HandleAsync(cab.Register(card, session), ip, CancellationToken.None);
            Assert.Equal(Error.Success, reg.Error);
            pilot = reg.RegisterCard.PilotId;
        }
        else pilot = pre.PreLoadCard.AmId;
        var load = await game.HandleAsync(cab.Load(session, pilot), ip, CancellationToken.None);
        Assert.Equal(Error.Success, load.Error);
        var cardId = Assert.Single(c.Rt.Parity.Here.Active());
        var target = c.Rt.Parity.PresenceTarget(cardId);
        Assert.NotNull(target);
        Assert.Equal("http://server-c.example.invalid:28090/match", target!.Value.Url);
        Assert.Equal("fake-secret-tw", target.Value.Secret);
        Assert.DoesNotContain("fake-secret", (await c.Get("api/op/cabs")).ToJsonString());
    }

    [Fact]
    public async Task Dropdown_shows_the_server_from_the_cabs_config_ini_port()
    {
        var extra = FreePort();
        await using var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, "cardserver.json");
            var cfg = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"]!["matchUrl"] = "http://server-a.example.invalid:28090/match";
            cfg["matchmaking"]!["label"] = "Server A";
            cfg["listen"]!["extraGame"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["url"] = "http://127.0.0.1:" + extra, ["server"] = "Server C" });
            File.WriteAllText(path, cfg.ToJsonString());
        });
        var tw = (await c.Post("api/op/servers/add", new { matchUrl = "server-c.example.invalid:28090", label = "Server C", tagSecret = "fake-secret-tw", confirmPlainHttp = "true" }))["id"]!.GetValue<string>();
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "EXVS2IB_V29_P3");
        File.WriteAllText(Path.Combine(dir, "config.ini"), "[config]\r\nServer=127.0.0.1:" + extra + "\r\n");
        var fold = c.Rt.Games.Add(dir, "Cab 3");
        Assert.True(string.IsNullOrEmpty(fold.MatchServerId));
        c.Rt.Parity.Match.NoteBoundPorts();
        c.Rt.Parity.Match.MigrateClosed();
        Assert.Equal(tw, c.Rt.Games.Find(fold.Id).MatchServerId);
        var games = await c.Get("api/op/games");
        Assert.Equal(tw, games["match"]![fold.Id]!["id"]!.GetValue<string>());
        Assert.Equal("Server C", games["match"]![fold.Id]!["label"]!.GetValue<string>());
        Assert.Equal("127.0.0.1:" + extra, c.Rt.Games.State(fold.Id).Server);
    }

    [Fact]
    public async Task Assign_reuses_an_existing_extraGame_port_and_writes_config_ini_Server()
    {
        var extra = FreePort();
        await using var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, "cardserver.json");
            var cfg = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"]!["matchUrl"] = "http://server-a.example.invalid:28090/match";
            cfg["matchmaking"]!["label"] = "Server A";
            cfg["listen"]!["extraGame"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["url"] = "http://127.0.0.1:" + extra, ["server"] = "Server B" });
            File.WriteAllText(path, cfg.ToJsonString());
        });
        var fr = (await c.Post("api/op/servers/add", new { matchUrl = "server-b.example.invalid:28090", label = "Server B", tagSecret = "fake-secret-fr", confirmPlainHttp = "true" }))["id"]!.GetValue<string>();
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "EXVS2IB_V29_P2");
        var fold = c.Rt.Games.Add(dir, "Cab 2");
        var r = await c.Post("api/op/games/match-server", new { id = fold.Id, serverId = fr });
        Assert.False(r["restartNeeded"]!.GetValue<bool>());
        Assert.Equal("127.0.0.1:" + extra, c.Rt.Games.State(fold.Id).Server);
        Assert.Equal(fr, r["match"]![fold.Id]!["id"]!.GetValue<string>());
        var main = "http://127.0.0.1:" + c.Rt.Server!.Context.GameListen!.IPEndPoint!.Port;
        var extraUrl = "http://127.0.0.1:" + extra;
        var cab = new FakeCab();
        async Task<string> MatchUri(string url)
        {
            var resp = await SendProtobuf(url, cab.RegisterPcb());
            return resp.RegisterPcb.ServerInfo.Single(i => i.ServerType == ServerType.SrvMatch).Uri;
        }
        Assert.Equal("http://server-b.example.invalid:28090/match", await MatchUri(extraUrl));
        Assert.Equal("http://server-a.example.invalid:28090/match", await MatchUri(main));
    }

    // ---- [2026-11-22] stale this-PC ports from an older Client build (fresh cardserver.json without listen.extraGame) ----

    static async Task<(TestClient C, string Fr)> FreshClientWithServerB()
    {
        var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, "cardserver.json");
            var cfg = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"]!["matchUrl"] = "http://server-a.example.invalid:28090/match";
            cfg["matchmaking"]!["label"] = "Server A";
            File.WriteAllText(path, cfg.ToJsonString());
        });
        Assert.Empty(c.Rt.Config.Config.Listen.ExtraGame ?? new());
        var fr = (await c.Post("api/op/servers/add", new { matchUrl = "server-b.example.invalid:28090", label = "Server B", tagSecret = "fake-secret-fr", confirmPlainHttp = "true" }))["id"]!.GetValue<string>();
        return (c, fr);
    }

    static GameFolderEntry StaleCab(TestClient c, string folder, string name, string server, string serverId)
    {
        var dir = ParityFixtures.GameFolderOnline(c.Dir, folder);
        File.WriteAllText(Path.Combine(dir, "config.ini"), "[config]\r\nServer=" + server + "\r\n");
        var f = c.Rt.Games.Add(dir, name);
        c.Rt.Games.SetMatchServer(f.Id, serverId);
        c.Rt.Moderation.OnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        return c.Rt.Games.Find(f.Id);
    }

    static async Task<string> SrvMatchAt(int port)
    {
        var resp = await SendProtobuf("http://127.0.0.1:" + port, new FakeCab().RegisterPcb());
        return resp.RegisterPcb.ServerInfo.Single(i => i.ServerType == ServerType.SrvMatch).Uri;
    }

    [Fact]
    public async Task Card_server_start_reopens_stale_old_build_ports_and_two_cabs_on_one_server_share_one_port()
    {
        var (c, fr) = await FreshClientWithServerB();
        await using var _ = c;
        int p3 = FreePort(), p4 = FreePort();
        while (p4 == p3) p4 = FreePort();
        var cab3 = StaleCab(c, "EXVS2IB_V29_P3", "Cab 3", "127.0.0.1:" + p3, fr);
        var cab4 = StaleCab(c, "EXVS2IB_V29_P4", "Cab 4", "127.0.0.1:" + p4, fr);
        // the bug: neither port is ours, so Play refuses and a card server restart alone didn't help
        Assert.False(CabGamePorts.IsOurs(c.Rt, "127.0.0.1:" + p3));
        Assert.True(CabGamePorts.IsStaleOurs(c.Rt, "127.0.0.1:" + p3));

        await c.Rt.RestartCardServerAsync("(test)");

        var extra = Assert.Single(c.Rt.Config.Config.Listen.ExtraGame);
        Assert.Equal(p3, CardServerPort.PortOf(extra.Url));          // the first cab's old port is reused
        Assert.Equal("127.0.0.1:" + p3, c.Rt.Games.State(cab3.Id).Server);
        Assert.Equal("127.0.0.1:" + p3, c.Rt.Games.State(cab4.Id).Server); // same server, same port
        Assert.Contains("extraGame", File.ReadAllText(Path.Combine(c.Dir, "cardserver.json")));
        Assert.False(c.Rt.Parity.Match.PortNotBound(c.Rt.Games.Find(cab3.Id)));
        Assert.False(c.Rt.Parity.Match.PortNotBound(c.Rt.Games.Find(cab4.Id)));
        Assert.False(c.Rt.Settings.RestartNeeded);
        Assert.Equal("http://server-b.example.invalid:28090/match", await SrvMatchAt(p3));
        Assert.Equal(fr, c.Rt.Games.Find(cab3.Id).MatchServerId);
        Assert.Equal(fr, c.Rt.Games.Find(cab4.Id).MatchServerId);
        // Play's route check no longer throws (and needs no further restart)
        await c.Rt.Parity.ReadyCabRoutesAsync(new[] { cab3.Id, cab4.Id }, CancellationToken.None);
        Assert.False(c.Rt.Parity.PlayNeedsPortRestart(new[] { cab3.Id, cab4.Id }));
    }

    [Fact]
    public async Task Play_heals_stale_ports_and_restarts_only_the_card_server_when_no_cab_runs()
    {
        var (c, fr) = await FreshClientWithServerB();
        await using var _ = c;
        int p3 = FreePort(), p4 = FreePort();
        while (p4 == p3) p4 = FreePort();
        // cabs set up while the card server is already running (Attach didn't see them)
        var cab3 = StaleCab(c, "EXVS2IB_V29_P3", "Cab 3", "127.0.0.1:" + p3, fr);
        var cab4 = StaleCab(c, "EXVS2IB_V29_P4", "Cab 4", "127.0.0.1:" + p4, fr);
        var before = c.Rt.Server;
        Assert.True(c.Rt.Parity.PlayNeedsPortRestart(new[] { cab3.Id, cab4.Id }));

        await c.Rt.Parity.ReadyCabRoutesAsync(new[] { cab3.Id, cab4.Id }, CancellationToken.None);

        Assert.NotSame(before, c.Rt.Server);                          // the card server restarted by itself
        var port = CabGamePorts.PortFromServer(c.Rt.Games.State(cab3.Id).Server)!.Value;
        Assert.Equal(p3, port);
        Assert.Equal("127.0.0.1:" + p3, c.Rt.Games.State(cab4.Id).Server);
        Assert.Single(c.Rt.Config.Config.Listen.ExtraGame);
        Assert.False(c.Rt.Parity.Match.PortNotBound(c.Rt.Games.Find(cab3.Id)));
        Assert.False(c.Rt.Parity.Match.PortNotBound(c.Rt.Games.Find(cab4.Id)));
        Assert.Equal("http://server-b.example.invalid:28090/match", await SrvMatchAt(port));
        await c.Get("api/status");                                    // web UI is back on the same port
    }

    [Fact]
    public async Task A_stale_port_taken_by_something_else_is_left_alone_until_it_is_free()
    {
        var (c, fr) = await FreshClientWithServerB();
        await using var _ = c;
        var busy = new System.Net.Sockets.TcpListener(IPAddress.Any, 0);
        busy.Start();
        try
        {
            var taken = ((IPEndPoint)busy.LocalEndpoint).Port;
            var cab = StaleCab(c, "EXVS2IB_V29_P3", "Cab 3", "127.0.0.1:" + taken, fr);
            // [2026-12-05] another process is already listening (for example a second Client); leave the cab on that port
            await c.Rt.RestartCardServerAsync("(test)");
            Assert.Equal(taken, CabGamePorts.PortFromServer(c.Rt.Games.State(cab.Id).Server)!.Value);
            Assert.False(c.Rt.Parity.Match.PointsAtClosedPort(c.Rt.Games.Find(cab.Id)));
            busy.Stop();
            await c.Rt.RestartCardServerAsync("(test)");
            var now = CabGamePorts.PortFromServer(c.Rt.Games.State(cab.Id).Server)!.Value;
            Assert.False(c.Rt.Parity.Match.PortNotBound(c.Rt.Games.Find(cab.Id)));
            Assert.Equal("http://server-b.example.invalid:28090/match", await SrvMatchAt(now));
        }
        finally { try { busy.Stop(); } catch (ObjectDisposedException) { } }
    }

    [Fact]
    public async Task A_stale_port_another_cab_uses_for_a_different_server_is_not_reused()
    {
        var (c, fr) = await FreshClientWithServerB();
        await using var _ = c;
        var p = FreePort();
        var dirA = ParityFixtures.GameFolderOnline(c.Dir, "EXVS2IB_V29_P2");
        File.WriteAllText(Path.Combine(dirA, "config.ini"), "[config]\r\nServer=127.0.0.1:" + p + "\r\n");
        var a = c.Rt.Games.Add(dirA, "Cab 2");                         // no saved server
        var b = StaleCab(c, "EXVS2IB_V29_P3", "Cab 3", "127.0.0.1:" + p, fr);
        // while cab 2 still sits on that port it isn't reused for the other server
        Assert.True(c.Rt.Parity.Match.PointsAtClosedPort(c.Rt.Games.Find(a.Id)));
        await c.Rt.RestartCardServerAsync("(test)");
        // [2026-12-05] cab 2 (no saved server) is now pointed at the main game port, which frees the old port for cab 3's own server
        Assert.Equal("127.0.0.1:" + c.Rt.Server!.Context.GameListen!.IPEndPoint!.Port, c.Rt.Games.State(a.Id).Server);
        var now = CabGamePorts.PortFromServer(c.Rt.Games.State(b.Id).Server)!.Value;
        Assert.Equal("http://server-b.example.invalid:28090/match", await SrvMatchAt(now));
    }

    [Fact]
    public async Task A_cab_pointed_at_another_PC_is_left_alone()
    {
        var (c, fr) = await FreshClientWithServerB();
        await using var _ = c;
        var cab = StaleCab(c, "EXVS2IB_V29_P3", "Cab 3", "192.0.2.10:28081", fr);
        Assert.False(CabGamePorts.IsStaleOurs(c.Rt, "192.0.2.10:28081"));
        await c.Rt.RestartCardServerAsync("(test)");
        c.Rt.Parity.Match.ApplyPending(c.Rt.Games.Find(cab.Id));
        Assert.Equal("192.0.2.10:28081", c.Rt.Games.State(cab.Id).Server);
        Assert.Empty(c.Rt.Config.Config.Listen.ExtraGame ?? new());
        Assert.Equal(fr, c.Rt.Games.Find(cab.Id).MatchServerId);
        // [2026-12-05] a cab without a saved server whose this-PC port the Client doesn't open is pointed at the main game port
        var other = ParityFixtures.GameFolderOnline(c.Dir, "EXVS2IB_V29_P4");
        File.WriteAllText(Path.Combine(other, "config.ini"), "[config]\r\nServer=127.0.0.1:28099\r\n");
        var f4 = c.Rt.Games.Add(other, "Cab 4");
        await c.Rt.RestartCardServerAsync("(test)");
        Assert.Equal("127.0.0.1:" + c.Rt.Server!.Context.GameListen!.IPEndPoint!.Port, c.Rt.Games.State(f4.Id).Server);
    }

    static int FreePort() { var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    static async Task<Response> SendProtobuf(string baseUrl, Request req)
    {
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/") };
        using var content = new System.Net.Http.ByteArrayContent(req.ToByteArray());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-protobuf");
        content.Headers.Add("X-Nue-Protobuf-Revision", "141");
        using var resp = await http.PostAsync("", content);
        Assert.Equal(200, (int)resp.StatusCode);
        return Response.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public void Previous_client_folders_in_re_are_listed_and_import_copies_defaults_without_the_exe()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2re-" + Guid.NewGuid().ToString("n")[..8]);
        var re = Path.Combine(root, "_re");
        var cur = Path.Combine(re, "exvs2-client-test-new");
        var old = Path.Combine(re, "exvs2-client-test-0849-mycard-switch");
        var empty = Path.Combine(re, "exvs2-client-test-empty");
        Directory.CreateDirectory(Path.Combine(cur, "data"));
        Directory.CreateDirectory(Path.Combine(old, "data"));
        Directory.CreateDirectory(Path.Combine(empty, "data"));
        File.WriteAllText(Path.Combine(cur, "exvs2-client.exe"), "cur");
        File.WriteAllText(Path.Combine(old, "exvs2-client.exe"), "old-exe-must-not-copy");
        File.WriteAllText(Path.Combine(old, "cardserver.json"), """{"matchmaking":{"matchUrl":"http://server-a.example.invalid:28090/match"}}""");
        File.WriteAllText(Path.Combine(old, "data", GameTables.FileName), """{"loadGameData":{}}""");
        File.WriteAllText(Path.Combine(old, "data", "client.json"), """{"name":"from-old"}""");
        File.WriteAllText(Path.Combine(empty, "exvs2-client.exe"), "e");
        try
        {
            GameTables.ClearCache();
            var destDefaults = Path.Combine(cur, "data", GameTables.FileName);
            Assert.False(GameTables.IsAvailable(destDefaults));
            var found = PreviousClientData.Find(Path.Combine(cur, "data"), cur);
            var pick = Assert.Single(found);
            Assert.Equal("exvs2-client-test-0849-mycard-switch", pick.Name);
            Assert.True(pick.HasConfig);
            var msg = PreviousClientData.Import(pick.Path, Path.Combine(cur, "data"), cur, found);
            Assert.Contains("gamedata-defaults.json", msg);
            Assert.True(GameTables.IsAvailable(destDefaults));
            Assert.True(File.Exists(Path.Combine(cur, "data", "client.json")));
            Assert.False(File.Exists(Path.Combine(cur, "data", "exvs2-client.exe")));
            Assert.Equal("old-exe-must-not-copy", File.ReadAllText(Path.Combine(old, "exvs2-client.exe")));
            Assert.Throws<GameFolderException>(() => PreviousClientData.Import(empty, Path.Combine(cur, "data"), cur, found));
            Assert.Throws<GameFolderException>(() => PreviousClientData.Import(Path.Combine(root, "outside"), Path.Combine(cur, "data"), cur, found));
        }
        finally
        {
            GameTables.ClearCache();
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
