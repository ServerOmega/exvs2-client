using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-04] One server is one row, whichever scheme it was saved with: the plain-HTTP address and its HTTPS twin
/// share a key, an invite registration, a favorite and the active mark. HTTPS is picked automatically; the only HTTPS
/// choice left is "Use the plain HTTP address anyway". No label on the page may render as a raw localization key.
/// All hosts here are documentation names (example.net, 203.0.113.x), never a real server.
/// </summary>
public sealed class ServerBrowserDedupeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sbdedupe-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private const string OwnKey = TagKeyClient.KeyPrefix + "fake-own-key-for-tests";
    private const string Http = "http://203.0.113.9:28090/match";
    private const string Https = "https://203.0.113.9:28443/match";

    // ---- identity ----

    [Theory]
    [InlineData("http://203.0.113.9:28090/match", "https://203.0.113.9:28443/match")]
    [InlineData("203.0.113.9:28090", "https://203.0.113.9:28443")]
    [InlineData("http://mm.example.net/match", "https://mm.example.net/match")]
    [InlineData("http://MM.example.net:8080/match", "https://mm.example.net:8080/match")]
    public void The_http_and_https_addresses_of_one_server_share_a_key(string a, string b) =>
        Assert.Equal(ServerBook.Key(a), ServerBook.Key(b));

    [Theory]
    [InlineData("http://203.0.113.9:28090/match", "http://203.0.113.10:28090/match")]
    [InlineData("http://203.0.113.9:28090/match", "http://203.0.113.9:28091/match")]
    [InlineData("http://203.0.113.9:28090/match", "https://203.0.113.9:28444/match")]
    public void Different_hosts_or_ports_stay_different_servers(string a, string b) =>
        Assert.NotEqual(ServerBook.Key(a), ServerBook.Key(b));

    [Fact]
    public void Adding_the_other_scheme_of_a_saved_server_returns_the_same_row()
    {
        var book = new ServerBook(_dir);
        var a = book.Add(Http, "My server");
        var b = book.Add(Https, "My server");
        Assert.Equal(a.Id, b.Id);
        Assert.Single(book.List());
        Assert.Equal(a.Id, book.FindByUrl(Https)!.Id);
        Assert.Equal(a.Id, book.FindByUrl(Http)!.Id);
    }

    [Fact]
    public void Find_by_url_prefers_the_row_written_exactly_like_it()
    {
        // two rows that predate the fix (written straight to the file)
        File.WriteAllText(Path.Combine(_dir, "servers.json"),
            $$"""[{"id":"aaaaaaaaaaaa","label":"A","matchUrl":"{{Http}}"},{"id":"bbbbbbbbbbbb","label":"B","matchUrl":"{{Https}}"}]""");
        var book = new ServerBook(_dir);
        Assert.Equal("bbbbbbbbbbbb", book.FindByUrl(Https)!.Id);
        Assert.Equal("aaaaaaaaaaaa", book.FindByUrl(Http)!.Id);
    }

    [Fact]
    public void A_master_server_id_finds_the_same_server_again()
    {
        var book = new ServerBook(_dir);
        var a = book.Ensure("http://mm.example.net:28090/match", "Name", null, out var added, serverId: "srv-1");
        Assert.True(added);
        var again = book.Ensure("http://moved.example.net:28090/match", "Name", null, out var addedAgain, serverId: "srv-1");
        Assert.False(addedAgain);
        Assert.Equal(a.Id, again.Id);
        Assert.Single(book.List());
    }

    // ---- merging rows saved twice ----

    private static void Write(string dir, params ServerBook.Entry[] rows) =>
        File.WriteAllText(Path.Combine(dir, "servers.json"), JsonSerializer.Serialize(rows.ToList(), ClientSettings.Json));

    [Fact]
    public void Merge_keeps_the_key_of_the_http_row_on_the_https_row_in_use_and_the_live_address()
    {
        Write(_dir,
            new ServerBook.Entry { Id = "aaaaaaaaaaaa", Label = "West", MatchUrl = Http, Region = "WEST" },
            new ServerBook.Entry { Id = "bbbbbbbbbbbb", Label = "West", MatchUrl = Https });
        var book = new ServerBook(_dir);
        book.SetSecret("aaaaaaaaaaaa", OwnKey);

        var changes = book.MergeDuplicates(preferId: "bbbbbbbbbbbb", activeUrl: Https);

        var one = Assert.Single(book.List());
        Assert.Equal("bbbbbbbbbbbb", one.Id);
        Assert.Equal(Https, one.MatchUrl);
        Assert.Equal("WEST", one.Region);
        Assert.True(book.HasSecret(one.Id));
        Assert.Equal(OwnKey, book.ReadSecret(one.Id));
        Assert.False(book.HasSecret("aaaaaaaaaaaa"));
        Assert.Equal("aaaaaaaaaaaa", Assert.Single(changes).FromId);
        Assert.Equal("bbbbbbbbbbbb", book.IdAliases()["aaaaaaaaaaaa"]);
    }

    [Fact]
    public void Merge_keeps_the_http_address_the_live_config_uses_so_the_two_agree()
    {
        Write(_dir,
            new ServerBook.Entry { Id = "aaaaaaaaaaaa", Label = "West", MatchUrl = Http },
            new ServerBook.Entry { Id = "bbbbbbbbbbbb", Label = "West", MatchUrl = Https });
        var book = new ServerBook(_dir);
        book.MergeDuplicates(preferId: "aaaaaaaaaaaa", activeUrl: Http);
        Assert.Equal(Http, Assert.Single(book.List()).MatchUrl);   // the next Auto HTTPS check moves it, with the live switch
    }

    [Fact]
    public void Merge_prefers_https_and_the_row_with_a_key_when_nothing_is_in_use()
    {
        Write(_dir,
            new ServerBook.Entry { Id = "aaaaaaaaaaaa", Label = "West", MatchUrl = Http },
            new ServerBook.Entry { Id = "bbbbbbbbbbbb", Label = "West", MatchUrl = Https });
        var book = new ServerBook(_dir);
        book.SetSecret("aaaaaaaaaaaa", OwnKey);
        book.MergeDuplicates();
        var one = Assert.Single(book.List());
        Assert.Equal("aaaaaaaaaaaa", one.Id);            // it holds the key
        Assert.Equal(Https, one.MatchUrl);                // and takes the HTTPS address
        Assert.Equal(OwnKey, book.ReadSecret(one.Id));
    }

    [Fact]
    public void Merge_keeps_plain_http_when_a_row_was_set_to_it()
    {
        Write(_dir,
            new ServerBook.Entry { Id = "aaaaaaaaaaaa", Label = "West", MatchUrl = Http, HttpsMode = HttpsFirst.ModeHttp },
            new ServerBook.Entry { Id = "bbbbbbbbbbbb", Label = "West", MatchUrl = Https });
        var book = new ServerBook(_dir);
        book.MergeDuplicates();
        var one = Assert.Single(book.List());
        Assert.Equal(Http, one.MatchUrl);
        Assert.Equal(HttpsFirst.ModeHttp, one.HttpsMode);
    }

    [Fact]
    public void Merge_never_loses_a_key_when_both_rows_have_one_and_hands_over_an_own_key_first()
    {
        Write(_dir,
            new ServerBook.Entry { Id = "aaaaaaaaaaaa", Label = "West", MatchUrl = Http },
            new ServerBook.Entry { Id = "bbbbbbbbbbbb", Label = "West", MatchUrl = Https },
            new ServerBook.Entry { Id = "cccccccccccc", Label = "West", MatchUrl = Https });
        var book = new ServerBook(_dir);
        book.SetSecret("bbbbbbbbbbbb", "pasted-shared-secret");
        book.SetSecret("cccccccccccc", OwnKey);
        book.MergeDuplicates(preferId: "aaaaaaaaaaaa", activeUrl: Http);
        var one = Assert.Single(book.List());
        Assert.True(book.HasSecret(one.Id));
        Assert.Equal(OwnKey, book.ReadSecret(one.Id));   // the invite registration is the one that cannot be asked for again
    }

    [Fact]
    public void Merge_follows_alias_chains_and_keeps_distinct_servers_apart()
    {
        Write(_dir,
            new ServerBook.Entry { Id = "aaaaaaaaaaaa", Label = "West", MatchUrl = Http },
            new ServerBook.Entry { Id = "bbbbbbbbbbbb", Label = "West", MatchUrl = Https },
            new ServerBook.Entry { Id = "dddddddddddd", Label = "Other", MatchUrl = "http://203.0.113.77:28090/match" });
        var book = new ServerBook(_dir);
        book.MergeDuplicates(preferId: "bbbbbbbbbbbb");
        Assert.Equal(2, book.List().Count);
        Write(_dir, book.List().Append(new ServerBook.Entry { Id = "eeeeeeeeeeee", Label = "West", MatchUrl = Http }).ToArray());
        book.MergeDuplicates(preferId: "eeeeeeeeeeee");
        var aliases = book.IdAliases();
        Assert.Equal("eeeeeeeeeeee", aliases["aaaaaaaaaaaa"]);
        Assert.Equal("eeeeeeeeeeee", aliases["bbbbbbbbbbbb"]);
    }

    [Fact]
    public async Task Startup_merges_a_saved_http_and_https_pair_into_the_row_in_use_and_keeps_the_key()
    {
        await using var c = await TestClient.Start();
        // what the user's data looked like: the http row has the key and the registration, the https row is the active one
        File.WriteAllText(Path.Combine(c.Data, "servers.json"), JsonSerializer.Serialize(new List<ServerBook.Entry>
        {
            new() { Id = "aaaaaaaaaaaa", Label = "West", MatchUrl = Http },
            new() { Id = "bbbbbbbbbbbb", Label = "West", MatchUrl = Https },
        }, ClientSettings.Json));
        c.Rt.Servers.SetSecret("aaaaaaaaaaaa", OwnKey);
        c.Rt.Config.Config.Matchmaking.MatchUrl = Https;
        var live = c.Rt.Servers.Get("bbbbbbbbbbbb");
        var other = c.Rt.Servers.Get("aaaaaaaaaaaa");

        var changes = c.Rt.DedupSavedServers();

        Assert.Single(changes);
        var one = Assert.Single(c.Rt.Servers.List());
        Assert.Equal(live.Id, one.Id);
        Assert.Equal(Https, one.MatchUrl);
        Assert.Equal(OwnKey, c.Rt.Servers.ReadSecret(one.Id));
        var api = await c.Get("api/op/servers");
        Assert.Single(api["servers"]!.AsArray());
        Assert.Equal(live.Id, api["idAliases"]![other.Id]!.GetValue<string>());
        Assert.True(api["servers"]![0]!["active"]!.GetValue<bool>());
        Assert.Empty(c.Rt.DedupSavedServers());   // idempotent: nothing left to merge on the next start
    }

    // ---- the user's flow: master list, invite, Save and next ----

    [Fact]
    public async Task Master_list_then_invite_then_save_keeps_one_row_that_holds_the_key_and_ends_on_https()
    {
        using var master = new LoopbackMaster("""
            {"service":"exvs2-master","servers":[{"id":"server-1","name":"My server","regionCode":"NA","matchUrl":"http://mm.example.net:28090/match"}]}
            """);
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (_, _, _) => Task.FromResult(false);   // HTTPS does not answer yet when the list is loaded
        await c.Post("api/op/servers/master", new { masters = master.Url });
        await c.Post("api/op/servers/master/import", new { activate = "false", preferRegion = "" });
        var row = Assert.Single((await c.Get("api/op/servers"))["servers"]!.AsArray());
        var id = row!["id"]!.GetValue<string>();
        Assert.Equal("http://mm.example.net:28090/match", row["matchUrl"]!.GetValue<string>());

        c.Rt.Servers.SetSecret(id, OwnKey);   // the invite was accepted on this row
        c.Rt.HttpsFirstProbe = (url, master, _) => Task.FromResult(!master && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

        // Setup "Next" saves the typed address
        await c.Post("api/op/settings", new { matchUrl = "mm.example.net:28090", matchLabel = "West" });

        var after = (await c.Get("api/op/servers"))["servers"]!.AsArray();
        var only = Assert.Single(after)!;
        Assert.Equal(id, only["id"]!.GetValue<string>());
        Assert.Equal("https://mm.example.net:28443/match", only["matchUrl"]!.GetValue<string>());
        Assert.True(only["secretSaved"]!.GetValue<bool>());
        Assert.Equal(OwnKey, c.Rt.Servers.ReadSecret(id));
        Assert.True(only["active"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Importing_a_list_upgrades_a_server_that_answers_on_https_right_away()
    {
        using var master = new LoopbackMaster("""
            {"service":"exvs2-master","servers":[{"id":"server-1","name":"My server","regionCode":"NA","matchUrl":"http://mm.example.net:28090/match"}]}
            """);
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (url, master, _) => Task.FromResult(!master && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));   // the loopback master itself is plain http
        await c.Post("api/op/servers/master", new { masters = master.Url });
        await c.Post("api/op/servers/master/import", new { activate = "false", preferRegion = "" });
        var row = Assert.Single((await c.Get("api/op/servers"))["servers"]!.AsArray())!;
        Assert.Equal("https://mm.example.net:28443/match", row["matchUrl"]!.GetValue<string>());
        Assert.Equal(HttpsFirst.SwitchedHttps, (await c.Get("api/op/servers"))["httpsNote"]!.GetValue<string>());
    }

    [Fact]
    public async Task Adding_the_https_twin_through_the_add_dialog_upgrades_the_saved_row_and_keeps_its_key()
    {
        await using var c = await TestClient.Start();
        var a = c.Rt.Servers.Add(Http, "My server");
        c.Rt.Servers.SetSecret(a.Id, OwnKey);
        var add = await c.Post("api/op/servers/add", new { matchUrl = Https, label = "My server" });
        Assert.Equal(a.Id, add["id"]!.GetValue<string>());
        var one = Assert.Single(c.Rt.Servers.List());
        Assert.Equal(Https, one.MatchUrl);
        Assert.Equal(OwnKey, c.Rt.Servers.ReadSecret(one.Id));
    }

    [Fact]
    public async Task A_stuck_duplicate_no_longer_blocks_the_automatic_upgrade()
    {
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (url, _, _) => Task.FromResult(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        var a = c.Rt.Servers.Add(Http, "My server");
        var list = c.Rt.Servers.List();
        list.Add(new ServerBook.Entry { Id = "bbbbbbbbbbbb", Label = "West", MatchUrl = Https });
        File.WriteAllText(Path.Combine(c.Data, "servers.json"), JsonSerializer.Serialize(list, ClientSettings.Json));
        await c.Rt.RefreshAutoHttpsAsync();
        var one = Assert.Single(c.Rt.Servers.List());
        Assert.Equal(Https, one.MatchUrl);
    }

    // ---- automatic HTTPS and the one opt-out ----

    [Fact]
    public async Task Plain_http_ticked_in_setup_keeps_the_address_on_http_and_is_never_upgraded()
    {
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (url, _, _) => Task.FromResult(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        var check = await c.Post("api/op/setup/check", new { step = "match", fields = new Dictionary<string, string?> { ["s-match"] = "203.0.113.9", ["s-matchport"] = "28090", ["s-master"] = "", ["s-plainhttp"] = "true" } });
        Assert.True(check["ok"]!.GetValue<bool>());
        Assert.True(check["preferredMatchUrl"] is null);
        await c.Post("api/op/settings", new { matchUrl = "203.0.113.9:28090", matchLabel = "West", plainHttp = true });
        var one = Assert.Single(c.Rt.Servers.List());
        Assert.Equal(Http, one.MatchUrl);
        Assert.Equal(HttpsFirst.ModeHttp, one.HttpsMode);
        Assert.Null(await c.Rt.RefreshAutoHttpsAsync());
        Assert.Equal(Http, c.Rt.Servers.Get(one.Id).MatchUrl);
    }

    [Fact]
    public async Task The_edit_dialog_option_switches_a_row_to_plain_http_and_back_to_automatic_https()
    {
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (url, _, _) => Task.FromResult(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        var e = c.Rt.Servers.Add(Https, "My server");
        await c.Post($"api/op/servers/{e.Id}/edit", new { label = "My server", region = "", plainHttp = "true" });
        Assert.Equal(Http, c.Rt.Servers.Get(e.Id).MatchUrl);
        Assert.Equal(HttpsFirst.ModeHttp, c.Rt.Servers.Get(e.Id).HttpsMode);
        var back = await c.Post($"api/op/servers/{e.Id}/edit", new { label = "My server", region = "", plainHttp = "false" });
        Assert.Equal(Https, c.Rt.Servers.Get(e.Id).MatchUrl);
        Assert.Equal(HttpsFirst.ModeAuto, c.Rt.Servers.Get(e.Id).HttpsMode);
        Assert.Equal(HttpsFirst.SwitchedHttps, back["httpsNote"]!.GetValue<string>());
    }

    [Fact]
    public async Task Auto_https_checks_again_later_not_only_at_startup()
    {
        // the periodic check calls this with onlyPlainHttp: only rows still on http are probed
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        var probed = new List<string>();
        c.Rt.HttpsFirstProbe = (url, _, _) => { lock (probed) probed.Add(url); return Task.FromResult(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)); };
        var onHttps = c.Rt.Servers.Add("https://203.0.113.20:28443/match", "Already");
        var onHttp = c.Rt.Servers.Add("http://203.0.113.21:28090/match", "Plain");
        await c.Rt.RefreshAutoHttpsAsync(onlyPlainHttp: true);
        Assert.StartsWith("https://203.0.113.21", c.Rt.Servers.Get(onHttp.Id).MatchUrl);
        Assert.DoesNotContain(probed, u => u.Contains("203.0.113.20"));
        Assert.Contains("TickAutoHttpsAsync", File.ReadAllText(SourceFile("Web", "ClientRuntime.cs")));
        Assert.Contains("_nextHttpsRecheck", File.ReadAllText(SourceFile("Web", "ClientRuntime.cs")));
    }

    // ---- no raw localization keys on the page ----

    static string Js(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);
    static Dictionary<string, string> En => JsonSerializer.Deserialize<Dictionary<string, string>>(Js("i18n.en.json"))!;

    [Fact]
    public void Every_translation_key_the_scripts_ask_for_has_an_entry_so_no_label_renders_as_a_raw_key()
    {
        var en = En;
        var missing = new List<string>();
        foreach (var name in new[] { "app.js", "home.js", "rooms.js", "room.js", "replays.js", "stats.js", "history.js", "social.js", "friends.js", "cardedit.js", "cardplay.js", "hook-options.js", "multicab.js", "arrange.js", "masterlist.js", "log-export.js", "settings-tabs.js", "event.js", "leaderboard.js", "binds.js" })
        {
            var bytes = ClientWeb.Asset(name);
            if (bytes is null) continue;
            var js = Encoding.UTF8.GetString(bytes);
            foreach (Match m in Regex.Matches(js, @"\b(?:tx|window\.t|t)\(\s*""([a-z][a-z0-9_]*(?:\.[a-z0-9_]+)+)"""))
                if (!en.ContainsKey(m.Groups[1].Value)) missing.Add($"{name}: {m.Groups[1].Value}");
        }
        foreach (var page in new[] { "index", "servers", "card", "players", "games", "cabs", "replays", "binds", "patches", "updates", "settings", "logs", "setup", "event", "history", "stats", "friends", "rooms", "room", "leaderboard", "home" })
        {
            var html = Js(page + ".html");
            foreach (Match m in Regex.Matches(html, "data-i18n=\"([^\"]+)\"")) if (!en.ContainsKey(m.Groups[1].Value)) missing.Add($"{page}.html: {m.Groups[1].Value}");
        }
        Assert.True(missing.Count == 0, "missing en.json entries: " + string.Join(", ", missing));
    }

    [Fact]
    public void A_missing_key_falls_back_to_the_english_text_and_never_shows_the_key()
    {
        var js = Js("app.js");
        var i = js.IndexOf("function tx(key, fallback", StringComparison.Ordinal);
        Assert.True(i >= 0);
        var body = js.Substring(i, 420);
        Assert.Contains("v !== key", body);
        Assert.Contains("fallback", body);
    }

    [Fact]
    public void The_server_rows_have_no_https_mode_buttons_and_no_label_is_a_bare_key()
    {
        var js = Js("app.js");
        foreach (var gone in new[] { "extra.always_https", "extra.always_http", "extra.auto_https", "extra.https_mode_saved", "\"Use HTTPS\"", "\"Always HTTPS\"", "\"Always HTTP\"", "\"Auto HTTPS\"" })
            Assert.DoesNotContain(gone, js);
        // every literal label given to a row action reads as words, not as a translation key
        var i = js.IndexOf("const rowActions = (s, intoMenu)", StringComparison.Ordinal);
        Assert.True(i >= 0);
        var end = js.IndexOf("const openMenu", i, StringComparison.Ordinal);
        var rows = js.Substring(i, end - i);
        foreach (Match m in Regex.Matches(rows, @"\badd\(\s*(?:tx\(\s*""[^""]+""\s*,\s*)?""([^""]+)"""))
            Assert.DoesNotMatch(@"^[a-z0-9_]+(\.[a-z0-9_]+)+$", m.Groups[1].Value);
        Assert.Contains("\"Edit\"", rows);
        Assert.Contains("\"Remove\"", rows);
    }

    [Fact]
    public void Plain_http_is_one_checkbox_in_edit_settings_and_setup_and_no_buttons()
    {
        var servers = Js("servers.html");
        var settings = Js("settings.html");
        var setup = Js("setup.html");
        Assert.Contains("id=\"e-plainhttp\"", servers);
        Assert.Contains("id=\"plainhttp\"", settings);
        Assert.Contains("id=\"s-plainhttp\"", setup);
        Assert.DoesNotContain("id=\"httpsmode\"", settings);
        Assert.DoesNotContain("id=\"usehttps\"", settings);
        Assert.DoesNotContain("id=\"s-usehttps\"", setup);
        Assert.DoesNotContain("<select id=\"httpsmode\"", settings);
        var js = Js("app.js");
        Assert.Contains("plainHttp", js);
        Assert.DoesNotContain("198.51.100.11", js);
        Assert.DoesNotContain("198.51.100.12", js);
        Assert.DoesNotContain("198.51.100.13", js);
    }

    [Fact]
    public void Favorites_made_on_a_merged_row_move_to_the_row_that_took_over()
    {
        var js = Js("app.js");
        Assert.Contains("moveFavs(r.idAliases)", js);
        Assert.Contains("idAliases", File.ReadAllText(SourceFile("Web", "ClientWeb.cs")));
    }

    static string SourceFile(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "Exvs2.CardServer"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return Path.Combine(new[] { dir!, "src", "Exvs2.CardServer" }.Concat(parts).ToArray());
    }

    private sealed class LoopbackMaster : IDisposable
    {
        readonly HttpListener _l;
        readonly CancellationTokenSource _cts = new();
        public string Url { get; }

        public LoopbackMaster(string json)
        {
            var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
            _l = new HttpListener();
            Url = $"http://127.0.0.1:{port}";
            _l.Prefixes.Add(Url + "/");
            _l.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        var ctx = await _l.GetContextAsync();
                        var ok = ctx.Request.Url?.AbsolutePath.TrimEnd('/') == "/api/v1/servers";
                        ctx.Response.StatusCode = ok ? 200 : 404;
                        ctx.Response.ContentType = "application/json";
                        var bytes = Encoding.UTF8.GetBytes(ok ? json : "{}");
                        ctx.Response.ContentLength64 = bytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    }
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
            });
        }

        public void Dispose() { _cts.Cancel(); try { _l.Close(); } catch { } _cts.Dispose(); }
    }
}
