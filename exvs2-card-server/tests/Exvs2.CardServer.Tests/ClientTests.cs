using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Presence;
using Exvs2.CardServer.Web;
using Exvs2LmStandin.Discovery;

namespace Exvs2.CardServer.Tests;

/// <summary>A Client (card server + web UI on the game port) on ephemeral loopback ports with LM Off and its own temp folder.</summary>
public sealed class TestClient : IAsyncDisposable
{
    public required ClientRuntime Rt { get; init; }
    public required string Dir { get; init; }
    public required HttpClient Http { get; init; }
    public string Data => Rt.Config.DataDir;

    /// <param name="freshImport">[2026-12-02] false (default): an old-server import keeps the fixture's card ids, so older
    /// tests can sign in with the fixture's codes. true: the real behaviour, every imported card gets a new card id.</param>
    /// <param name="bundledHook">[2026-12-04] true (default): the Client has a fake bundled hook (marker bytes, never the real
    /// DLL), like a real package, so tests written before the hook-required gate can switch servers and go online. Pass false
    /// to test a Client without one.</param>
    public static async Task<TestClient> Start(Action<string>? prepare = null, bool freshImport = false, bool bundledHook = true,
        Action<ClientRuntime>? configureRuntime = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2client-test-" + Guid.NewGuid().ToString("n")[..12]);
        Directory.CreateDirectory(Path.Combine(dir, "data"));
        var cfg = TestServer.BaseConfig(); cfg.DataDir = "data";
        // Fixed free ports: the card server restarts in place after a matchmaking switch, like the real Client on 28080.
        cfg.Listen.Game = "http://127.0.0.1:" + FreeTcpPort(); cfg.Listen.Admin = "http://127.0.0.1:" + FreeTcpPort(); cfg.Listen.Owner = "http://127.0.0.1:" + FreeTcpPort();
        var path = Path.Combine(dir, ConfigLoader.FileName);
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, ServerConfig.JsonOptions));
        File.WriteAllText(Path.Combine(dir, "data", "client.json"), "{\"lm\":{\"mode\":\"off\"}}");
        // General web fixtures are offline; discovery tests explicitly supply fake public masters.
        File.WriteAllText(Path.Combine(dir, "data", "master_list.json"), "{\"version\":1,\"discoveryEnabled\":false,\"masters\":[]}");
        prepare?.Invoke(dir);
        if (bundledHook)   // [2026-12-06] a Client set up like a real one also accepts the fixture card reader (local test override)
            File.WriteAllText(Path.Combine(dir, "data", Exvs2.CardServer.Local.GameFiles.CardReaderTrust.OverrideFileName), "[\"" + ParityFixtures.ReaderFixtureSha + "\"]");
        if (bundledHook)   // [2026-12-06] and the fixture game exes the tests write (empty file, one marker byte): a local test override too
            File.WriteAllText(Path.Combine(dir, "data", Exvs2.CardServer.Local.GameFiles.GameExeTrust.OverrideFileName), "[\"" + ParityFixtures.ExeFixtureShas[0] + "\", \"" + ParityFixtures.ExeFixtureShas[1] + "\"]");
        var rt = new ClientRuntime(ConfigLoader.Load(path), headless: true) { ImportKeepsCardIdsForTests = !freshImport, WatchNetwork = false, PreferHttpsOnAdd = false };
        rt.ProcessScan = () => Array.Empty<Exvs2.CardServer.Local.Update.Blocker>();   // hermetic: the machine's real Clients / cabs don't count
        if (bundledHook)
        {
            var ship = Path.Combine(dir, "ship-hook"); Directory.CreateDirectory(ship);
            File.WriteAllBytes(Path.Combine(ship, Exvs2.CardServer.Local.GameFiles.ExeFingerprints.HookDllName), Encoding.ASCII.GetBytes("exvs2 test hook fixture, not a DLL"));
            rt.Hooks = new Exvs2.CardServer.Local.GameFiles.HookDllSettings(shippedDir: ship);
        }
        configureRuntime?.Invoke(rt);
        await rt.StartAsync(openBrowser: false);
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(rt.WebUrl + "/") };
        http.DefaultRequestHeaders.Add("X-Requested-With", "exvs2");
        return new TestClient { Rt = rt, Dir = dir, Http = http };
    }

    private static int FreeTcpPort() { var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    public async Task<JsonNode> Get(string url) { var r = await Http.GetAsync(url); Assert.True(r.IsSuccessStatusCode, $"{url}: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}"); return JsonNode.Parse(await r.Content.ReadAsStringAsync())!; }
    public async Task<HttpResponseMessage> PostRaw(string url, object body) => await Http.PostAsync(url, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
    public async Task<JsonNode> Post(string url, object body) { var r = await PostRaw(url, body); Assert.True(r.IsSuccessStatusCode, $"{url}: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}"); return JsonNode.Parse(await r.Content.ReadAsStringAsync())!; }

    public async Task WaitRestart()
    {
        for (int i = 0; i < 100; i++)
        {
            await Task.Delay(100);
            if (!Rt.Settings.RestartNeeded && Rt.Server is not null) { try { await Http.GetAsync("api/status"); return; } catch (HttpRequestException) { } }
        }
        throw new TimeoutException("card server didn't restart");
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await Rt.DisposeAsync();
        try { Directory.Delete(Dir, true); } catch { }
    }
}

public class ServerBrowserTests
{
    private static string Live(TestClient c) => Path.Combine(c.Data, "tag.secret");

    [Fact]
    public async Task SwitchServers_UsesEachServersOwnSecret_AndNeverReturnsIt()
    {
        await using var c = await TestClient.Start();
        var a = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:1", label = "Server A", tagSecret = "fake-secret-a" }))["id"]!.GetValue<string>();
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B", tagSecret = "fake-secret-b" }))["id"]!.GetValue<string>();
        var n = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:3", label = "No secret" }))["id"]!.GetValue<string>();

        await c.Post($"api/op/servers/{a}/use", new { });
        await c.WaitRestart();
        Assert.Equal("fake-secret-a", File.ReadAllText(Live(c)));
        Assert.Equal("http://127.0.0.1:1/match", c.Rt.Config.Config.Matchmaking.MatchUrl);
        Assert.True(c.Rt.Server!.Context.TagSecretSet);

        await c.Post($"api/op/servers/{b}/use", new { });
        await c.WaitRestart();
        Assert.Equal("fake-secret-b", File.ReadAllText(Live(c)));
        Assert.Equal("Server B", c.Rt.Config.Config.Matchmaking.Label);

        // A server without its own secret never gets another server's secret.
        await c.Post($"api/op/servers/{n}/use", new { });
        await c.WaitRestart();
        Assert.False(File.Exists(Live(c)));
        Assert.False(c.Rt.Server!.Context.TagSecretSet);

        // Saving a secret for the active server makes it live (after the automatic restart).
        var saved = await c.Post($"api/op/servers/{n}/secret", new { tagSecret = "fake-secret-new" });
        Assert.True(saved["active"]!.GetValue<bool>());
        await c.WaitRestart();
        Assert.Equal("fake-secret-new", File.ReadAllText(Live(c)));

        // Write-only: no API response, config or log line ever contains a secret.
        var list = (await c.Http.GetStringAsync("api/op/servers"));
        var settings = (await c.Http.GetStringAsync("api/op/settings"));
        var logs = string.Join("\n", c.Rt.Log.Since(0, 5000).Select(l => l.Text));
        foreach (var text in new[] { list, settings, logs, File.ReadAllText(Path.Combine(c.Dir, ConfigLoader.FileName)), File.ReadAllText(Path.Combine(c.Data, "servers.json")) })
            Assert.DoesNotContain("fake-secret", text);
        Assert.Contains("\"secretSaved\":true", list);
    }

    [Fact]
    public async Task ActiveServerCantBeRemoved_AndOthersLoseTheirSecret()
    {
        await using var c = await TestClient.Start();
        var a = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:1", label = "A" }))["id"]!.GetValue<string>();
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "B", tagSecret = "fake-b" }))["id"]!.GetValue<string>();
        await c.Post($"api/op/servers/{a}/use", new { });
        await c.WaitRestart();
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostRaw($"api/op/servers/{a}/remove", new { })).StatusCode);
        await c.Post($"api/op/servers/{b}/remove", new { });
        Assert.False(File.Exists(Path.Combine(c.Data, "server-secrets", b + ".secret")));
    }

    [Fact]
    public async Task ServerBrowser_IsOperatorOnly_AndCsrfProtected()
    {
        await using var c = await TestClient.Start();
        // DNS-rebinding: loopback connection but a foreign Host name is not "this PC".
        var req = new HttpRequestMessage(HttpMethod.Get, "api/op/servers"); req.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.SendAsync(req)).StatusCode);
        using var bare = new HttpClient { BaseAddress = c.Http.BaseAddress };
        var r = await bare.PostAsync("api/op/servers/add", new StringContent("{\"matchUrl\":\"127.0.0.1:1\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        var x = new HttpRequestMessage(HttpMethod.Post, "api/op/servers/add") { Content = new StringContent("{\"matchUrl\":\"127.0.0.1:1\"}", Encoding.UTF8, "application/json") };
        x.Headers.Add("Origin", "http://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.SendAsync(x)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/servers/add", new { matchUrl = "ftp://x" })).StatusCode);
    }

    [Theory]
    [InlineData("example.net", "http://example.net:28090/match")]
    [InlineData("1.2.3.4:28091", "http://1.2.3.4:28091/match")]
    [InlineData("https://mm.example.net/match", "https://mm.example.net/match")]
    [InlineData("http://u:p@example.net", null)]
    [InlineData("ftp://example.net", null)]
    public void MatchUrlNormalizes(string input, string? expected) => Assert.Equal(expected, ClientRuntime.NormalizeMatchUrl(input));
}

public class ClientWebTests
{
    [Fact]
    public async Task FirstRun_RedirectsToSetup_UntilFinished()
    {
        await using var c = await TestClient.Start();
        var r = await c.Http.GetAsync("");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/setup", r.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("setup")).StatusCode);
        await c.Post("api/op/settings", new { completeSetup = true, name = "Test Client" });
        r = await c.Http.GetAsync("");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("nosniff", r.Headers.GetValues("X-Content-Type-Options"));
        Assert.Equal("Test Client", (await c.Get("api/status"))["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task CabPosts_StillReachTheGame_AdminIsNotOnTheGamePort()
    {
        await using var c = await TestClient.Start();
        var game = await c.Http.PostAsync("game", new ByteArrayContent(new byte[] { 1, 2, 3 }));
        Assert.Equal(HttpStatusCode.BadRequest, game.StatusCode);   // the game endpoint's "not parseable"
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("admin/v1/health")).StatusCode);
    }


    [Fact]
    public async Task FolderBrowse_IsLocalOperatorOnly_AndFallsBackWhenHeadless()
    {
        await using var c = await TestClient.Start();
        var st = await c.Get("api/status");
        Assert.True(st["operatorAccess"]!.GetValue<bool>());
        Assert.False(st["folderPicker"]!.GetValue<bool>());
        var none = await c.Post("api/op/games/browse", new { });
        Assert.False(none["available"]!.GetValue<bool>());
        var folder = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        c.Rt.FolderPicker = _ => Task.FromResult<string?>(folder);
        Assert.True((await c.Get("api/status"))["folderPicker"]!.GetValue<bool>());
        var ok = await c.Post("api/op/games/browse", new { });
        Assert.True(ok["available"]!.GetValue<bool>());
        Assert.False(ok["cancelled"]!.GetValue<bool>());
        Assert.True(ok["exeFound"]!.GetValue<bool>());
        Assert.Equal(Path.GetFullPath(folder), ok["path"]!.GetValue<string>());
        c.Rt.FolderPicker = _ => Task.FromResult<string?>(null);
        var cancel = await c.Post("api/op/games/browse", new { });
        Assert.True(cancel["cancelled"]!.GetValue<bool>());
        var empty = Path.Combine(c.Dir, "empty-game");
        Directory.CreateDirectory(empty);
        c.Rt.FolderPicker = _ => Task.FromResult<string?>(empty);
        var warn = await c.Post("api/op/games/browse", new { });
        Assert.False(warn["exeFound"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(warn["warning"]?.GetValue<string>()));
        using var raw = new HttpClient { BaseAddress = c.Http.BaseAddress };
        Assert.Equal(HttpStatusCode.Forbidden, (await raw.PostAsync("api/op/games/browse", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
        var rebind = new HttpRequestMessage(HttpMethod.Post, "api/op/games/browse") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        rebind.Headers.Add("X-Requested-With", "exvs2");
        rebind.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.SendAsync(rebind)).StatusCode);
    }

    [Fact]
    public async Task OldServerBrowse_PicksADbFileOrFolder_LocalOperatorOnly()
    {
        await using var c = await TestClient.Start();
        Assert.False((await c.Get("api/status"))["oldServerPicker"]!.GetValue<bool>());
        Assert.False((await c.Post("api/op/import/browse", new { kind = "file" }))["available"]!.GetValue<bool>());

        var dir = Path.Combine(c.Dir, "old-server"); Directory.CreateDirectory(dir);
        var db = Path.Combine(dir, "ServerInfinite.db"); File.WriteAllBytes(db, new byte[] { 0 });
        OldServerPick? asked = null;
        c.Rt.OldServerPicker = (k, _) => { asked = k; return Task.FromResult<string?>(k == OldServerPick.Folder ? dir : db); };
        Assert.True((await c.Get("api/status"))["oldServerPicker"]!.GetValue<bool>());

        var file = await c.Post("api/op/import/browse", new { kind = "file" });
        Assert.Equal(OldServerPick.Database, asked);
        Assert.False(file["cancelled"]!.GetValue<bool>());
        Assert.Equal(Path.GetFullPath(db), file["path"]!.GetValue<string>());
        Assert.Null(file["warning"]);

        var folder = await c.Post("api/op/import/browse", new { kind = "folder" });
        Assert.Equal(OldServerPick.Folder, asked);
        Assert.Equal(Path.GetFullPath(dir), folder["path"]!.GetValue<string>());

        c.Rt.OldServerPicker = (_, _) => Task.FromResult<string?>(null);
        Assert.True((await c.Post("api/op/import/browse", new { kind = "file" }))["cancelled"]!.GetValue<bool>());

        var rebind = new HttpRequestMessage(HttpMethod.Post, "api/op/import/browse") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        rebind.Headers.Add("X-Requested-With", "exvs2");
        rebind.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.SendAsync(rebind)).StatusCode);
    }

    [Fact]
    public async Task PathBrowse_PicksFolderOrFilteredFile_LocalOperatorOnly()
    {
        await using var c = await TestClient.Start();
        Assert.False((await c.Get("api/status"))["pathPicker"]!.GetValue<bool>());
        Assert.False((await c.Post("api/op/fs/browse", new { kind = "dir" }))["available"]!.GetValue<bool>());

        var dir = Path.Combine(c.Dir, "pics"); Directory.CreateDirectory(dir);
        var json = Path.Combine(dir, "server.json"); File.WriteAllText(json, "{}");
        PathPick? asked = null;
        c.Rt.PathPicker = (req, _) => { asked = req; return Task.FromResult<string?>(req.Folder ? dir : json); };
        Assert.True((await c.Get("api/status"))["pathPicker"]!.GetValue<bool>());

        var folder = await c.Post("api/op/fs/browse", new { kind = "dir" });
        Assert.True(asked!.Folder);
        Assert.Equal("Choose a folder", asked.Title);
        Assert.False(folder["cancelled"]!.GetValue<bool>());
        Assert.Equal(Path.GetFullPath(dir), folder["path"]!.GetValue<string>());

        var file = await c.Post("api/op/fs/browse", new { kind = "json" });
        Assert.False(asked!.Folder);
        Assert.Equal("Choose server.json", asked.Title);
        Assert.Contains(asked.Filters!, f => f.Patterns.Contains("server.json") && f.Patterns.Contains("*.json"));
        Assert.Equal(Path.GetFullPath(json), file["path"]!.GetValue<string>());

        asked = null;
        var exe = await c.Post("api/op/fs/browse", new { kind = "any" });
        Assert.False(asked!.Folder);
        Assert.Contains(asked.Filters!, f => f.Patterns.Contains("*.exe"));
        Assert.Equal(Path.GetFullPath(json), exe["path"]!.GetValue<string>());

        c.Rt.PathPicker = (_, _) => Task.FromResult<string?>(null);
        Assert.True((await c.Post("api/op/fs/browse", new { kind = "json" }))["cancelled"]!.GetValue<bool>());

        // A folder kind still works through FolderPicker when PathPicker isn't set.
        c.Rt.PathPicker = null;
        c.Rt.FolderPicker = _ => Task.FromResult<string?>(dir);
        var viaFolder = await c.Post("api/op/fs/browse", new { kind = "dir" });
        Assert.Equal(Path.GetFullPath(dir), viaFolder["path"]!.GetValue<string>());
        Assert.Null(viaFolder["warning"]);   // not the game-folder "exe missing" warning

        var rebind = new HttpRequestMessage(HttpMethod.Post, "api/op/fs/browse") { Content = new StringContent("{\"kind\":\"json\"}", Encoding.UTF8, "application/json") };
        rebind.Headers.Add("X-Requested-With", "exvs2");
        rebind.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.SendAsync(rebind)).StatusCode);
    }

    [Fact]
    public async Task Operator_CantSeeOrEditCards_WithoutTheCard()
    {
        await using var c = await TestClient.Start();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.Http.GetAsync("api/card/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/name", new { name = "X" })).StatusCode);
        var bad = await c.PostRaw("api/card/login", new { accessCode = FakeCard.Make(1).AccessCode, chipId = FakeCard.Make(1).ChipId });
        Assert.False(bad.IsSuccessStatusCode);
    }

    // Item 17 (2026-11-19): "Use the card in <folder>" for a card this Client has never seen says so (loopback card.ini only),
    // while typed sign-in keeps the generic 401 so nobody can probe which cards exist.
    [Fact]
    public async Task FolderCardSignIn_UnknownCard_SaysNotOnThisClient_TypedStaysGeneric()
    {
        await using var c = await TestClient.Start();
        var a = FakeCard.Make(1701);
        var game = Path.Combine(c.Dir, "EXVS2IB_V29");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), new byte[64]);
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\nServer=127.0.0.1:28080\n");
        File.WriteAllText(Path.Combine(game, "card.ini"), $"[card]\r\naccessCode={a.AccessCode}\r\nchipId={a.ChipId}\r\n");
        { var added = c.Rt.Games.Add(game, "V29"); c.Rt.Games.SetUseClientCard(added.Id, false); }   // this test covers the card.ini path; Client card is on by default since 0.1.0-pre.4
        var name = c.Rt.Games.List().Single().Name;
        Assert.Equal(0, c.Rt.Server!.Context.Cards.CardCount());
        Assert.Contains("\"cards\":0", await c.Http.GetStringAsync("api/status"));

        var folder = await c.PostRaw("api/card/login", new { folder = name });
        Assert.Equal(HttpStatusCode.NotFound, folder.StatusCode);
        var body = await folder.Content.ReadAsStringAsync();
        Assert.Contains("\"error\":\"card_not_here\"", body);
        Assert.Equal("This card isn't on this Client yet. Import your old card server (Settings) or insert the card on a cab once.", System.Text.Json.Nodes.JsonNode.Parse(body)!["message"]!.GetValue<string>());
        Assert.DoesNotContain(a.AccessCode, body); Assert.DoesNotContain(a.ChipId, body);

        var typed = await c.PostRaw("api/card/login", new { accessCode = a.AccessCode, chipId = a.ChipId });
        Assert.Equal(HttpStatusCode.Unauthorized, typed.StatusCode);
        var tb = await typed.Content.ReadAsStringAsync();
        Assert.DoesNotContain("card_not_here", tb);
        Assert.Contains("Card sign-in failed", tb);

        // Once the card is on this Client (import or a cab insert), the same button signs in.
        using var f = new LegacyFixture();
        f.AddCard(a, "ALPHA", 1, 0, battles: 1);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        var ok = await c.PostRaw("api/card/login", new { folder = name });
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task CardPage_HasZeroCardsHint_AndNotHereLinks()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        Assert.Contains("id=\"zerocards\"", await c.Http.GetStringAsync("card"));
        Assert.Contains("id=\"import\"", await c.Http.GetStringAsync("settings"));
        var js = await c.Http.GetStringAsync("app.js");
        Assert.Contains("card_not_here", js);
        Assert.Contains("/settings#import", js);
        Assert.Contains("status.cardServer.cards === 0", js);
    }

    [Fact]
    public async Task RelayMode_WithoutToken_IsRefused_AndKeepsSavedToken()
    {
        await using var c = await TestClient.Start();
        var r = await c.PostRaw("api/op/settings", new { lm = new { mode = "relay", hubHost = "127.0.0.1", hubPort = 9, detectMs = 0 }, relayToken = "" });
        Assert.Equal(400, (int)r.StatusCode);
        Assert.Contains("Ask your hub operator for this token", await r.Content.ReadAsStringAsync());
        Assert.NotEqual(Exvs2.CardServer.Local.Lm.LmMode.Relay, c.Rt.Settings.Lm.Mode);
        var noHost = await c.PostRaw("api/op/settings", new { lm = new { mode = "relay", hubHost = "", hubPort = 48100, detectMs = 0 }, relayToken = "fake-relay-token" });
        Assert.Equal(400, (int)noHost.StatusCode);
        Assert.False(c.Rt.Lm.RelayTokenSet);
        c.Rt.Lm.SetRelayToken(new string('t', 40));
        await c.Post("api/op/settings", new { lm = new { mode = "relay", hubHost = "127.0.0.1", hubPort = 9, detectMs = 0 }, relayToken = (string?)null });
        Assert.Equal(Exvs2.CardServer.Local.Lm.LmMode.Relay, c.Rt.Settings.Lm.Mode);
        Assert.True(c.Rt.Lm.RelayTokenSet);
        await c.Post("api/op/settings", new { lm = new { mode = "off", detectMs = 0 } });
    }

    [Fact]
    public async Task SecretSettings_AreWriteOnly()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { matchUrl = "127.0.0.1:9", matchLabel = "T", tagSecret = "fake-settings-secret", relayToken = "fake-relay-token" });
        var s = await c.Http.GetStringAsync("api/op/settings");
        Assert.DoesNotContain("fake-", s);
        Assert.Contains("\"tagSecretSet\":true", s);
        Assert.Contains("\"relayTokenSet\":true", s);
        // Live switch: no restart needed, the running card server already uses the new server and its secret.
        Assert.False(c.Rt.Settings.RestartNeeded);
        Assert.True(c.Rt.Server!.Context.TagSecretSet);
        Assert.Equal("T", c.Rt.Server!.Context.Matchmaking.Label);
        Assert.Equal("fake-settings-secret", File.ReadAllText(Path.Combine(c.Data, "tag.secret")));
    }

    [Fact]
    public async Task ImportButton_WorksOnACopy_AndLeavesTheOldDatabaseUntouched()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(401);
        f.AddCard(a, "ALPHA", 3, 2, battles: 1);
        var hashBefore = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.DbPath)));
        await using var c = await TestClient.Start();
        var dry = await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = false });
        Assert.True(dry["dryRun"]!.GetValue<bool>());
        Assert.Equal(0, c.Rt.Server!.Context.Cards.CardCount());
        var run = await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        Assert.Equal(1, run["import"]!.GetValue<int>());
        Assert.Equal(1, c.Rt.Server!.Context.Cards.CardCount());
        Assert.Equal(hashBefore, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.DbPath))));
        // No copy of the old database (it holds card secrets) is left in the data folder; a backup of OUR database is.
        Assert.False(Directory.Exists(Path.Combine(c.Data, "import")));
        Assert.Single(Directory.GetFiles(Path.Combine(c.Data, "backups"), OldDbImport.BackupPrefix + "*.db"));
        // The card's owner can now sign in on the web page; the operator still can't edit it without the card.
        var login = await c.PostRaw("api/card/login", new { accessCode = a.AccessCode, chipId = a.ChipId });
        Assert.True(login.IsSuccessStatusCode, await login.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SetupPage_ImportStep_PreviewImportAndUndo()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(611);
        f.AddCard(a, "ALPHA", 3, 2, battles: 1);
        await using var c = await TestClient.Start();
        var page = await c.Http.GetStringAsync("setup");
        Assert.Contains("name=\"cardmode\" value=\"import\"", page);   // [2026-12-03] import is a choice in Setup's card step
        Assert.Contains("id=\"imppreview\"", page);
        Assert.Contains("id=\"imppreview\"", System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("settings.html")!));

        var none = await c.Get("api/op/import/undo");
        Assert.False(none["available"]!.GetValue<bool>());
        var prev = await c.Post("api/op/import/preview", new { path = f.DbPath, serverId = 1, apply = true });   // preview never applies
        Assert.True(prev["dryRun"]!.GetValue<bool>());
        Assert.Equal(1, prev["import"]!.GetValue<int>());
        Assert.True(prev["overwriteAnyCard"]!.GetValue<bool>());   // first-run setup
        Assert.NotEmpty(prev["categories"]!.AsArray());
        Assert.Equal(0, c.Rt.Server!.Context.Cards.CardCount());
        var raw = prev.ToJsonString();
        Assert.DoesNotContain(a.AccessCode, raw); Assert.DoesNotContain(a.ChipId, raw);

        var run = await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        Assert.Equal(1, run["import"]!.GetValue<int>());
        Assert.False(string.IsNullOrEmpty(run["backup"]!.GetValue<string>()));
        Assert.Equal(1, c.Rt.Server!.Context.Cards.CardCount());
        var u = await c.Get("api/op/import/undo");
        Assert.True(u["available"]!.GetValue<bool>());
        var undo = await c.Post("api/op/import/undo", new { force = false });
        Assert.True(undo["ok"]!.GetValue<bool>());
        Assert.Equal(0, c.Rt.Server!.Context.Cards.CardCount());

        // Cross-site posts are refused.
        var req = new HttpRequestMessage(HttpMethod.Post, "api/op/import") { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Add("Origin", "http://evil.example");
        using var plain = new HttpClient { BaseAddress = c.Http.BaseAddress };
        var bad = await plain.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, bad.StatusCode);
        // Bad input is a plain message, not a crash.
        var missing = await c.PostRaw("api/op/import/preview", new { path = "/no/such/folder" });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [Fact]
    public async Task SecondClient_OnTheSamePorts_IsRefused()
    {
        await using var c = await TestClient.Start();
        var cfg = TestServer.BaseConfig();
        cfg.Listen.Game = c.Rt.WebUrl;
        var clashes = PortCheck.FindInUse(cfg);
        Assert.Single(clashes);
        Assert.Contains("already in use", PortCheck.Message(clashes[0]));
    }
}

public class GameFolderTests
{
    private sealed class FakeRunning : ICabRunningCheck { public string? Running; public string? RunningIn(string folder) => Running; }

    private static byte[] TestMode(params (string Key, long Value)[] kv)
    {
        var storage = new JsonObject();
        foreach (var (k, v) in kv) storage[k] = new JsonObject { ["type"] = "int", ["value"] = v };
        storage["name"] = new JsonObject { ["type"] = "string", ["value"] = "keep me" };
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["format_version"] = 1, ["storage"] = storage }.ToJsonString());
        return TestModeFile.Pack(1, body, new byte[] { 0xAA, 0xBB });
    }

    private static (string Dir, GameFolderService Svc, FakeRunning Run, string Name) Make()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2gf-" + Guid.NewGuid().ToString("n")[..10]);
        var game = Path.Combine(root, "EXVS2IB");
        Directory.CreateDirectory(Path.Combine(game, "29"));
        File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(game, "config.ini"), "; my comment\r\n[config]\r\nserial=AbC9\r\nIpAddress=192.168.0.10\r\nServer=127.0.0.1:28080\r\n[display]\r\nResolution=720p\r\n");
        File.WriteAllText(Path.Combine(game, "lmnfig.ini"), "[config]\r\nIpAddress=192.168.0.10\r\nServer=127.0.0.1:28080\r\n");
        File.WriteAllBytes(Path.Combine(game, "29", "testmode_pcb.json"), TestMode((TestModeFile.NetworkIdKey, 0), (".TestModeParam.a.battleMode", 2), (".TestModeParam.b.battleMode", 1), (".TestModeParam.c.other", 7)));
        var run = new FakeRunning();
        var svc = new GameFolderService(Path.Combine(root, "data"), run, new LogFeed());
        var e = svc.Add(game, "Cab 1");
        return (game, svc, run, e.Name);
    }

    // Item 21 (2026-11-19): a save that didn't ask for it never changes battle mode, and the preview lists every file.
    [Fact]
    public void BattleMode_is_untouched_unless_asked_and_preview_lists_every_file()
    {
        var (dir, svc, _, name) = Make();
        Assert.False(new GameFolderEdit().BattleModeOnline);
        var p = svc.Preview(name, new GameFolderEdit { Resolution = "1080p" });
        Assert.DoesNotContain(p.Rows, r => r.Setting.Contains("battleMode"));
        Assert.DoesNotContain(p.Rows, r => r.File.Contains("testmode_pcb"));
        Assert.Contains(p.Rows, r => r.File == "config.ini" && r.Setting.Contains("Resolution") && r.Before == "720p" && r.After == "1080p");
        Assert.Contains(p.Notes, n => n.StartsWith("1 file(s) will change: config.ini"));
        Assert.True(svc.Apply(p.Id).Ok);
        TestModeFile.TryParse(File.ReadAllBytes(Path.Combine(dir, "29", "testmode_pcb.json")), out var t, out _);
        Assert.Equal(2, t!.Ints[".TestModeParam.a.battleMode"].Value);

        var both = svc.Preview(name, new GameFolderEdit { Resolution = "720p", BattleModeOnline = true });
        Assert.Contains(both.Notes, n => n.Contains("2 file(s) will change") && n.Contains("testmode_pcb.json"));
        Assert.Contains(both.Rows, r => r.File.Contains("testmode_pcb") && r.Before == "2" && r.After == "0 (online)");
    }

    private static void FakeDll(string dir, bool knowsKey) =>
        File.WriteAllBytes(Path.Combine(dir, "bngrw.dll"), Encoding.ASCII.GetBytes("MZ\0\0" + (knowsKey ? "EnableFullDevMenu\0devmenu\0" : "AutomaticCardButton\0") + "pad"));

    [Fact]
    public void FullDevMenu_WritesOnlyTheDevmenuKey_ToBothInis_AndUndoRestores()
    {
        var (dir, svc, _, name) = Make();
        FakeDll(dir, true);
        var cfgBefore = File.ReadAllBytes(Path.Combine(dir, "config.ini"));
        var dllBefore = File.ReadAllBytes(Path.Combine(dir, "bngrw.dll"));
        Assert.False(svc.State(name).FullDevMenu);
        Assert.True(svc.State(name).DllSupportsDevMenu);
        var p = svc.Preview(name, new GameFolderEdit { FullDevMenu = true, BattleModeOnline = false });
        Assert.Equal(2, p.Rows.Count);
        Assert.All(p.Rows, r => Assert.Equal("[devmenu] EnableFullDevMenu", r.Setting));
        Assert.True(svc.Apply(p.Id).Ok);
        var cfg = File.ReadAllText(Path.Combine(dir, "config.ini"));
        Assert.Equal(Encoding.UTF8.GetString(cfgBefore) + "\r\n[devmenu]\r\nEnableFullDevMenu=True\r\n", cfg);
        Assert.Contains("[devmenu]\r\nEnableFullDevMenu=True", File.ReadAllText(Path.Combine(dir, "lmnfig.ini")));
        Assert.Equal(dllBefore, File.ReadAllBytes(Path.Combine(dir, "bngrw.dll")));
        Assert.True(svc.State(name).FullDevMenu);
        // turning it off flips the same line only
        var off = svc.Preview(name, new GameFolderEdit { FullDevMenu = false, FullDevMenuAlsoLm = false, BattleModeOnline = false });
        Assert.Single(off.Rows);
        Assert.Equal("True", off.Rows[0].Before);
        Assert.Equal("False", off.Rows[0].After);
    }

    [Fact]
    public void FullDevMenu_UndoPutsTheIniBackByteForByte()
    {
        var (dir, svc, _, name) = Make();
        FakeDll(dir, true);
        var cfgBefore = File.ReadAllBytes(Path.Combine(dir, "config.ini"));
        var lmBefore = File.ReadAllBytes(Path.Combine(dir, "lmnfig.ini"));
        Assert.True(svc.Apply(svc.Preview(name, new GameFolderEdit { FullDevMenu = true, BattleModeOnline = false }).Id).Ok);
        Assert.True(svc.Undo(name).Ok);
        Assert.Equal(cfgBefore, File.ReadAllBytes(Path.Combine(dir, "config.ini")));
        Assert.Equal(lmBefore, File.ReadAllBytes(Path.Combine(dir, "lmnfig.ini")));
        Assert.False(svc.State(name).FullDevMenu);
    }

    [Fact]
    public void FullDevMenu_IsNotWritten_WhenTheDllDoesNotKnowTheKey_OrIsMissing()
    {
        var (dir, svc, _, name) = Make();
        var p = svc.Preview(name, new GameFolderEdit { FullDevMenu = true, BattleModeOnline = false });
        Assert.Empty(p.Rows);
        Assert.Contains(p.Notes, n => n.Contains("bngrw.dll not found"));
        FakeDll(dir, false);
        Assert.False(svc.State(name).DllSupportsDevMenu);
        var q = svc.Preview(name, new GameFolderEdit { FullDevMenu = true, BattleModeOnline = false });
        Assert.Empty(q.Rows);
        Assert.Equal("", q.Id);
        Assert.Contains(q.Notes, n => n.Contains("doesn't read EnableFullDevMenu"));
    }

    [Fact]
    public void FullDevMenu_WarnsAboutParamsTheDllNoLongerForces_AndTheLobbyId()
    {
        var (dir, svc, _, name) = Make();
        FakeDll(dir, true);
        File.WriteAllBytes(Path.Combine(dir, "29", "testmode_pcb.json"), TestMode((TestModeFile.NetworkIdKey, 0),
            (DevMenuSupport.DebugParamKey(6), 0), (DevMenuSupport.DebugParamKey(27), 1), (DevMenuSupport.WanGroupKey, 3)));
        var p = svc.Preview(name, new GameFolderEdit { FullDevMenu = true, BattleModeOnline = false });
        Assert.Contains(p.Notes, n => n.Contains("#6"));
        Assert.DoesNotContain(p.Notes, n => n.Contains("#27"));
        Assert.Contains(p.Notes, n => n.Contains("wanMatchingGroupId (3)"));
        // the json itself is never written by this setting
        Assert.DoesNotContain(p.Rows, r => r.File.Contains("testmode"));
    }

    [Theory]
    [InlineData("True", true)] [InlineData("1", true)] [InlineData(" on ", true)] [InlineData("YES", true)]
    [InlineData("False", false)] [InlineData("0", false)] [InlineData(null, false)] [InlineData("2", false)]
    public void DevMenu_IniValues_UseTheDllsWords(string? v, bool on) => Assert.Equal(on, DevMenuSupport.IsOn(v));

    [Fact]
    public void DevMenuOptions_PreviewApplyAndUndo_KeyDelay_AndFlags()
    {
        var (dir, svc, _, name) = Make();
        File.WriteAllBytes(Path.Combine(dir, "29", "testmode_pcb.json"), TestMode(
            (TestModeFile.NetworkIdKey, 0),
            (DevMenuSupport.KeyDelayKey, 4),
            (DevMenuSupport.DebugParamKey(6), 0),
            (DevMenuSupport.DebugParamKey(27), 1),
            (DevMenuSupport.WanGroupKey, 0),
            (DevMenuSupport.LanGroupKey, 0),
            (DevMenuSupport.InitWinstreakKey, 0),
            (DevMenuSupport.RouteBattleStageKey, 1)));
        var st = svc.State(name);
        Assert.Equal(4, st.DevOptions!.KeyDelay);
        Assert.Equal(0, st.DevOptions.Debug6);
        var p = svc.Preview(name, new GameFolderEdit { KeyDelay = 0, DebugParam6 = 1, WanMatchingGroupId = 3, BattleModeOnline = false });
        Assert.Contains(p.Rows, r => r.File.Contains("testmode_pcb") && r.Setting.Contains("Input latency") && r.Before == "4 frames" && r.After == "0 frames");
        Assert.Contains(p.Rows, r => r.Setting.StartsWith("#6") && r.After == "1 (on)");
        Assert.Contains(p.Rows, r => r.Setting.Contains("wanMatchingGroupId") && r.After == "3");
        Assert.Contains(p.Notes, n => n.Contains("wanMatchingGroupId at 3"));
        Assert.Contains(p.Notes, n => n.Contains("backed up first"));
        Assert.True(svc.Apply(p.Id).Ok);
        var after = svc.State(name).DevOptions!;
        Assert.Equal(0, after.KeyDelay);
        Assert.Equal(1, after.Debug6);
        Assert.Equal(1, after.Debug27); // unchanged
        Assert.Equal(3, after.WanMatchingGroupId);
        Assert.True(svc.Undo(name).Ok);
        Assert.Equal(4, svc.State(name).DevOptions!.KeyDelay);
        Assert.Equal(0, svc.State(name).DevOptions!.Debug6);
        Assert.Equal(0, svc.State(name).DevOptions!.WanMatchingGroupId);
        var bad = Assert.Throws<GameFolderException>(() => svc.Preview(name, new GameFolderEdit { KeyDelay = 17 }));
        Assert.Contains("0–16", bad.Message);
    }

    [Fact]
    public void NewFolderDefaults_TurnOnTheFullDevMenuWith6And27_WithBackups_AndUndo()
    {
        // [2026-11-20 item 14]
        var (dir, svc, _, name) = Make();
        FakeDll(dir, true);
        File.WriteAllBytes(Path.Combine(dir, "29", "testmode_pcb.json"), TestMode(
            (TestModeFile.NetworkIdKey, 0), (DevMenuSupport.DebugParamKey(6), 0), (DevMenuSupport.DebugParamKey(27), 0)));
        var cfgBefore = File.ReadAllBytes(Path.Combine(dir, "config.ini"));
        var msg = svc.DevMenuDefaults(name);
        Assert.StartsWith("Full dev menu on", msg);
        var st = svc.State(name);
        Assert.True(st.FullDevMenu);
        Assert.Equal((1, 1), (st.DevOptions!.Debug6, st.DevOptions.Debug27));
        Assert.Contains(Directory.GetFiles(dir), f => Path.GetFileName(f).StartsWith("config.ini" + GameFolderService.BackupTag));
        Assert.StartsWith("Full dev menu, #6 and #27 were already on", svc.DevMenuDefaults(name));
        Assert.True(svc.Undo(name).Ok);
        Assert.Equal(cfgBefore, File.ReadAllBytes(Path.Combine(dir, "config.ini")));
        Assert.Equal(0, svc.State(name).DevOptions!.Debug6);
        File.Delete(Path.Combine(dir, "bngrw.dll"));
        Assert.StartsWith("Dev menu defaults not set", svc.DevMenuDefaults(name));
    }

    [Fact]
    public void BattleModeOnline_ChangesOnlyBattleModes_AndKeepsTheContainerValid()
    {
        var (dir, svc, _, name) = Make();
        var p = svc.Preview(name, new GameFolderEdit { BattleModeOnline = true });
        Assert.Equal(2, p.Rows.Count(r => r.Setting.Contains("battleMode")));
        Assert.True(svc.Apply(p.Id).Ok);
        var data = File.ReadAllBytes(Path.Combine(dir, "29", "testmode_pcb.json"));
        Assert.True(TestModeFile.TryParse(data, out var parsed, out var why), why);
        Assert.All(parsed!.Ints.Where(v => TestModeFile.IsBattleModeKey(v.Key)), v => Assert.Equal(0, v.Value.Value));
        Assert.Equal(7, parsed.Ints[".TestModeParam.c.other"].Value);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, data[^2..]);
        // SHA-1 over header (16 bytes) + body is correct.
        var len = (int)BitConverter.ToUInt64(data, 8);
        var body = data[36..(36 + len)];
        Assert.Equal(SHA1.HashData(data[..16].Concat(body).ToArray()), data[16..36]);
        Assert.Contains("keep me", Encoding.UTF8.GetString(body));
    }

    [Fact]
    public void Edits_PreserveTheRestOfTheIni_SerialIsNeverShown_AndUndoRestores()
    {
        var (dir, svc, _, name) = Make();
        var before = File.ReadAllBytes(Path.Combine(dir, "config.ini"));
        var p = svc.Preview(name, new GameFolderEdit { Terminal = 1, Resolution = "1080p", PcbIp = "192.168.0.20", LmIp = "192.168.0.21", RandomizeSerial = true, Keyboard = new() { ["A"] = "Z" } });
        Assert.DoesNotContain(p.Rows, r => r.Before.Contains("AbC9") || r.After.Contains("AbC9"));
        Assert.True(svc.Apply(p.Id).Ok);
        var after = File.ReadAllText(Path.Combine(dir, "config.ini"));
        Assert.StartsWith("; my comment\r\n[config]\r\n", after);
        Assert.Contains("Resolution=1080p", after);
        Assert.DoesNotContain("serial=AbC9", after);
        Assert.Matches(@"serial=[A-HJ-NP-Za-km-z2-9]{4}\r\n", after);
        Assert.Contains("IpAddress=192.168.0.21", File.ReadAllText(Path.Combine(dir, "lmnfig.ini")));
        Assert.Equal(1, svc.State(name).Terminal);
        Assert.True(svc.Undo(name).Ok);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(dir, "config.ini")));
    }

    [Fact]
    public void Saves_AreAllowed_WhileTheCabRuns_AndRefusedWhenFilesChanged()
    {
        var (dir, svc, run, name) = Make();
        var p = svc.Preview(name, new GameFolderEdit { Resolution = "4k" });
        run.Running = "the game is running from this folder";
        var saved = svc.Apply(p.Id);
        Assert.True(saved.Ok);
        Assert.Contains("running", saved.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("restarts", saved.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("4k", File.ReadAllText(Path.Combine(dir, "config.ini")));
        Assert.False(svc.Undo(name).Ok);   // undo stays blocked while running
        run.Running = null;
        Assert.True(svc.Undo(name).Ok);
        var q = svc.Preview(name, new GameFolderEdit { Resolution = "4k" });
        File.AppendAllText(Path.Combine(dir, "config.ini"), "x=1\r\n");
        var stale = svc.Apply(q.Id);
        Assert.False(stale.Ok); Assert.Contains("stale", stale.Message);
        Assert.DoesNotContain("4k", File.ReadAllText(Path.Combine(dir, "config.ini")));
        Assert.Throws<GameFolderException>(() => svc.Preview(name, new GameFolderEdit { Resolution = "1440p" }));
    }

    [Fact]
    public void RunningCheck_MatchesTheExactFolder_NotASibling()
    {
        // Linux (Proton/Wine): Z:\ paths map to /, a bare exe name uses the process cwd, other drives are unknown.
        Assert.Equal("/games/EXVS2IB", CabRunningCheck.FolderOf(@"Z:\games\EXVS2IB\vsac29_Release.exe", () => null));
        Assert.Equal("/games/EXVS2IB_P2", CabRunningCheck.FolderOf("vsac29_Release.exe", () => "/games/EXVS2IB_P2"));
        Assert.Null(CabRunningCheck.FolderOf(@"C:\games\vsac29_Release.exe", () => null));
        // Exact folder match: a sibling "_P2" folder is a different cab.
        Assert.NotEqual(CabRunningCheck.Norm("/games/EXVS2IB"), CabRunningCheck.Norm("/games/EXVS2IB_P2"));
        Assert.Equal(CabRunningCheck.Norm("/games/EXVS2IB/"), CabRunningCheck.Norm("/games/EXVS2IB"));
    }

    [Fact]
    public void UseGamePad_CanBeTurnedOffAndOn()
    {
        var (dir, svc, run, name) = Make();
        File.WriteAllBytes(Path.Combine(dir, "29", "testmode_pcb.json"), TestMode((TestModeFile.UseGamePadKey, 1)));
        Assert.Equal(1, GameFolderService.ReadUseGamePad(dir));
        Assert.Equal(1, svc.State(name).UseGamePad);
        var off = svc.Preview(name, new GameFolderEdit { UseGamePad = false });
        Assert.Contains(off.Rows, r => r.File.Contains("testmode_pcb") && r.Setting.Contains("Gamepad") && r.Before == "1 (on)" && r.After == "0 (off)");
        Assert.True(svc.Apply(off.Id).Ok);
        Assert.Equal(0, GameFolderService.ReadUseGamePad(dir));
        run.Running = "the game is running from this folder";
        var blocked = svc.Preview(name, new GameFolderEdit { UseGamePad = true });
        Assert.NotNull(blocked.Running);
        run.Running = null;
        var on = svc.Preview(name, new GameFolderEdit { UseGamePad = true });
        Assert.Contains(on.Rows, r => r.After == "1 (on)");
        Assert.True(svc.Apply(on.Id).Ok);
        Assert.Equal(1, GameFolderService.ReadUseGamePad(dir));
        // the older on-only flag still turns it on
        File.WriteAllBytes(Path.Combine(dir, "29", "testmode_pcb.json"), TestMode((TestModeFile.UseGamePadKey, 0)));
        var legacy = svc.Preview(name, new GameFolderEdit { UseGamePadOn = true });
        Assert.Contains(legacy.Rows, r => r.After == "1 (on)");
    }
}

public class LmModuleTests
{
    [Fact]
    public async Task AnotherLmOnTheLan_IsDetected()
    {
        var port = (ushort)FreeUdpPort();
        var find = LmModule.OtherLmAsync(IPAddress.Loopback, port, 3000, CancellationToken.None);
        using var sender = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.3"), 0));
        var pkt = new DiscoveryPacket { Address = IPAddress.Parse("127.0.0.3"), Port = port, Role = DiscoveryPacket.RoleLm }.ToBytes();
        for (int i = 0; i < 10 && !find.IsCompleted; i++) { await sender.SendAsync(pkt, new IPEndPoint(IPAddress.Loopback, port)); await Task.Delay(100); }
        Assert.Equal(IPAddress.Parse("127.0.0.3"), await find);
    }

    [Fact]
    public async Task Quiet_Lan_FindsNothing()
    {
        Assert.Null(await LmModule.OtherLmAsync(IPAddress.Loopback, (ushort)FreeUdpPort(), 300, CancellationToken.None));
    }

    [Fact]
    public void OtherLmProbe_IsACabAnnounce()
    {
        using var cap = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        cap.Client.ReceiveTimeout = 500;
        var port = (ushort)((IPEndPoint)cap.Client.LocalEndPoint!).Port;
        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        sender.EnableBroadcast = true;
        LmModule.SendOtherLmProbe(new[] { sender }, IPAddress.Loopback, port);
        var ep = new IPEndPoint(IPAddress.Any, 0);
        var data = cap.Receive(ref ep);
        Assert.True(DiscoveryPacket.TryParse(data, out var pkt));
        Assert.True(pkt.IsClient);
        Assert.False(pkt.IsLm);
        Assert.Equal(0u, pkt.Flag);
    }

    [Fact]
    public async Task Probe_GetsAReplyFromASilentLmQuickly()
    {
        var port = (ushort)FreeUdpPort();
        using var listen = new UdpClient(AddressFamily.InterNetwork);
        listen.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listen.Client.Bind(new IPEndPoint(IPAddress.Any, port));
        using var replySock = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.3"), 0));
        var reply = new DiscoveryPacket { Address = IPAddress.Parse("127.0.0.3"), Port = port, Role = DiscoveryPacket.RoleLm, Flag = 1 }.ToBytes();
        var responder = Task.Run(async () =>
        {
            while (true)
            {
                UdpReceiveResult r;
                try { r = await listen.ReceiveAsync(); } catch { return; }
                if (!DiscoveryPacket.TryParse(r.Buffer, out var pkt) || !pkt.IsClient) continue;
                await replySock.SendAsync(reply, new IPEndPoint(IPAddress.Loopback, port));
                return;
            }
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var found = await LmModule.OtherLmAsync(IPAddress.Loopback, port, 2000, CancellationToken.None);
        sw.Stop();
        Assert.Equal(IPAddress.Parse("127.0.0.3"), found);
        Assert.True(sw.ElapsedMilliseconds < 500, $"probe reply took {sw.ElapsedMilliseconds} ms");
        await responder;
    }

    [Fact]
    public async Task OffMode_RunsNoLm()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2lm-" + Guid.NewGuid().ToString("n")[..8]);
        await using var lm = new LmModule(dir, new LogFeed());
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Off });
        Assert.Equal(LmState.Off, lm.Status().State);
        Assert.Null(lm.Node);
        Assert.Equal("Seat 1 · PCB_00", LmModule.SeatLabel(1));
        Assert.Equal("Seat 12 · PCB_11", LmModule.SeatLabel(12));
    }

    /// <summary>In-process simulated cab against the Client's built-in LM (Local mode): connect, get the LM's accept;
    /// a second Client LM on the same LAN IP is refused by the shared per-IP lock.</summary>
    [Fact]
    public async Task LocalMode_AnswersASimulatedCab_AndASecondLmOnTheSameIpIsRefused()
    {
        var lan = IPAddress.Parse("127.0.0.9");
        var dir = Path.Combine(Path.GetTempPath(), "exvs2lm-" + Guid.NewGuid().ToString("n")[..8]);
        var lockDir = Path.Combine(dir, "locks"); Directory.CreateDirectory(lockDir);
        var sessionPort = (ushort)FreeUdpPort();
        LmModule Make() => new(dir, new LogFeed()) { LockDir = lockDir, SessionPort = sessionPort, DiscoveryPort = (ushort)FreeUdpPort(), Discovery = false };
        await using var lm = Make();
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 100 });
        Assert.Equal(LmState.Running, lm.Status().State);

        using var cab = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.69"), 0));
        var lmEp = new IPEndPoint(lan, sessionPort);
        var accepted = false;
        for (int i = 0; i < 60 && !accepted; i++)
        {
            await cab.SendAsync(Exvs2LmStandin.Session.LinkFrames.EncodeConnect(), lmEp);
            using var to = new CancellationTokenSource(100);
            try
            {
                var r = await cab.ReceiveAsync(to.Token);
                accepted = Exvs2LmStandin.Session.SessionFraming.Decode(r.Buffer).Any(x => x.Kind == Exvs2LmStandin.Session.SessionRecordKind.Accept);
            }
            catch (OperationCanceledException) { }
        }
        Assert.True(accepted, "the built-in LM didn't accept the simulated cab");

        await using var second = Make();
        await second.ApplyAsync(new LmSettings { Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 100 });
        Assert.NotEqual(LmState.Running, second.Status().State);
        await lm.StopAsync();
        Assert.Equal(LmState.Off, lm.Status().State);
    }

    private static int FreeUdpPort() { using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); return ((IPEndPoint)u.Client.LocalEndPoint!).Port; }
}

public class CabLaunchTests
{
    [Fact]
    public void Windows_StartsTheExeInItsFolder()
    {
        var p = CabLaunch.Build("/games/EXVS2IB", "vsac29_Release.exe", null, windows: true);
        Assert.EndsWith("vsac29_Release.exe", p.FileName);
        Assert.Equal("/games/EXVS2IB", p.WorkingDirectory);
    }

    [Fact]
    public void Linux_UsesWineProtonOrUmu_WithAPerCabPrefix()
    {
        var wine = CabLaunch.Build("/games/EXVS2IB", "vsac29_Release.exe", new LinuxRunner { Kind = RunnerKind.Wine }, windows: false);
        Assert.Equal("wine", wine.FileName);
        Assert.Equal("/games/EXVS2IB/.exvs2-prefix", wine.Environment["WINEPREFIX"]);
        var proton = CabLaunch.Build("/games/EXVS2IB", "vsac29_Release.exe", new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = "/opt/proton", PrefixPath = "/p/cab1" }, windows: false);
        Assert.Equal("/opt/proton/proton", proton.FileName);
        Assert.Equal(new[] { "run", "/games/EXVS2IB/vsac29_Release.exe" }, proton.ArgumentList);
        Assert.Equal("/p/cab1", proton.Environment["STEAM_COMPAT_DATA_PATH"]);
        var umu = CabLaunch.Build("/games/EXVS2IB", "vsac29_Release.exe", new LinuxRunner { Kind = RunnerKind.Umu }, windows: false);
        Assert.Equal("0", umu.Environment["GAMEID"]);
        Assert.Throws<GameFolderException>(() => CabLaunch.Build("/g", "x.exe", new LinuxRunner { Kind = RunnerKind.Native }, windows: false));
    }
}
