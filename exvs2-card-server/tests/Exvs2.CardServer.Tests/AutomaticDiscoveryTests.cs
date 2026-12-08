using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

[Collection("GlobalSecurityState")]
public sealed class AutomaticDiscoveryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("auto-catalog-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private const string Url = "https://region.example.net/match";
    private static string Listing(params string[] urls) => JsonSerializer.Serialize(new
    {
        service = "exvs2-master",
        servers = urls.Select((u, i) => new { id = "untrusted-" + i, name = "Region " + i, matchUrl = u }),
    });

    private sealed class Net(string listing) : HttpMessageHandler
    {
        public string Listing = listing;
        public bool MasterDown, DelayMaster, DelayPlayers, Unsupported, Oversize;
        public int Active, Peak;
        public readonly ConcurrentQueue<(string Method, string Url, bool HasCredential)> Calls = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Calls.Enqueue((req.Method.Method, req.RequestUri!.ToString(),
                req.Headers.Contains("X-Tag-Secret") || req.Headers.Contains("X-Pilot-Proof") || req.Headers.Authorization is not null));
            var active = Interlocked.Increment(ref Active);
            int seen;
            do { seen = Peak; } while (active > seen && Interlocked.CompareExchange(ref Peak, active, seen) != seen);
            try
            {
                var master = req.RequestUri.AbsolutePath.EndsWith("/api/v1/servers");
                if (master && MasterDown) return new(HttpStatusCode.ServiceUnavailable);
                if (master && DelayMaster || !master && DelayPlayers) await Task.Delay(TimeSpan.FromMinutes(1), ct);
                await Task.Delay(5, ct);
                var body = master ? Listing : req.RequestUri.AbsolutePath.EndsWith("/players")
                    ? Unsupported ? "{}" : """{"players":[{"name":"DEMO <safe>","state":"searching"}]}"""
                    : Unsupported ? "{}" : """{"version":"0.7.0+fixture","online":1,"searching":1,"inMatch":0}""";
                if (Oversize && !master) body = new string('x', 300 * 1024);
                return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
            finally { Interlocked.Decrement(ref Active); }
        }

    }

    private (ClientServerCatalog Catalog, ServerBook Book, ClientMasterList Master) Catalog(Net h)
    {
        var book = new ServerBook(_dir);
        var master = new ClientMasterList(_dir, h);
        master.SetUrl("https://master.example.net");
        return (new(book, master, h, h), book, master);
    }

    [Fact]
    public async Task Background_count_loop_discovers_and_reads_public_players_without_UI()
    {
        var h = new Net(Listing(Url));
        var (catalog, book, _) = Catalog(h);
        var counts = new ServerCounts(catalog, () => "https://la.example.net/match");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        counts.Changed += () => stop.Cancel();
        await counts.RunAsync(stop.Token);
        Assert.Single(counts.Lines);
        Assert.Contains(h.Calls, c => c.Url.EndsWith("/players"));
        Assert.Empty(book.List());
    }

    [Theory]
    [InlineData("""{"url":""}""", false, "")]
    [InlineData("""{"masters":[]}""", false, "")]
    [InlineData("""{"url":"https://custom.example.net"}""", true, "https://custom.example.net")]
    [InlineData("""{"version":1,"discoveryEnabled":false,"masters":["https://custom.example.net"]}""", false, "https://custom.example.net")]
    public async Task Legacy_explicit_disable_and_custom_masters_are_preserved(string json, bool enabled, string master)
    {
        File.WriteAllText(Path.Combine(_dir, "master_list.json"), json);
        var h = new Net(Listing(Url));
        var list = new ClientMasterList(_dir, h);
        Assert.Equal(enabled, list.DiscoveryEnabled);
        Assert.Equal(master, list.Url);
        await list.FetchAsync(default);
        Assert.Equal(enabled ? 1 : 0, h.Calls.Count);
        list.SetDiscoveryEnabled(false);
        Assert.Equal(master, list.Url);
        Assert.False(new ClientMasterList(_dir, h).DiscoveryEnabled);
    }

    [Fact]
    public async Task Corrupt_settings_fail_closed_instead_of_reenabling_default()
    {
        File.WriteAllText(Path.Combine(_dir, "master_list.json"), "{bad");
        var h = new Net(Listing(Url));
        var list = new ClientMasterList(_dir, h);
        Assert.False(list.DiscoveryEnabled);
        Assert.NotEmpty((await list.FetchAsync(default)).Message);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task Fresh_install_reports_master_setup_needed_without_contacting_a_fallback()
    {
        var h = new Net(Listing(Url));
        var list = new ClientMasterList(_dir, h);
        Assert.True(list.DiscoveryEnabled);
        Assert.Empty(list.Masters);
        var result = await list.FetchAsync(default);
        Assert.False(result.Ok);
        Assert.Contains("Servers > Master list", result.Message);
        var counts = new ServerCounts(new ClientServerCatalog(new ServerBook(_dir), list, h, h), () => "");
        await counts.RefreshAsync(default);
        Assert.Contains("Servers > Master list", counts.Message);
        Assert.Empty(counts.Lines);
        list.SetDiscoveryEnabled(false);
        list.SetDiscoveryEnabled(true);
        Assert.Empty(list.Masters);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task User_configured_public_IP_endpoint_remains_supported_with_a_documentation_only_fixture()
    {
        var h = new Net(Listing(Url));
        var list = new ClientMasterList(_dir, h);
        list.SetUrl("https://203.0.113.1/");
        Assert.True((await list.FetchAsync(default)).Ok);
        Assert.Equal("https://203.0.113.1/api/v1/servers", Assert.Single(h.Calls).Url);
        Assert.Equal("https://203.0.113.1", new ClientMasterList(_dir, h).Url);
    }

    [Fact]
    public async Task Catalog_and_players_are_available_without_save_or_credentials_and_reads_are_cached()
    {
        var h = new Net(Listing(Url));
        var (catalog, book, _) = Catalog(h);
        var view = await catalog.ReadAsync(default);
        var row = Assert.Single(view.Entries);
        Assert.False(row.Saved);
        Assert.Equal("https://master.example.net", Assert.Single(row.Sources));
        Assert.Equal("DEMO <safe>", Assert.Single(view.Samples[row.Id].Players.Players).Name);
        Assert.Equal(MatchState.Online, view.Samples[row.Id].Status.State);
        Assert.Empty(book.List());
        var calls = h.Calls.Count;
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => catalog.ReadAsync(default)));
        Assert.Equal(calls, h.Calls.Count);
        Assert.All(h.Calls, c => { Assert.Equal("GET", c.Method); Assert.False(c.HasCredential); });
    }

    [Fact]
    public async Task Discovery_status_reads_cannot_clear_the_selected_servers_STUN_hint()
    {
        AdvertisedStun.Note(Url, "stun.example.net:3478");
        try
        {
            var (catalog, _, _) = Catalog(new Net(Listing(Url)));
            await catalog.ReadAsync(default);
            Assert.Equal(("stun.example.net", 3478), AdvertisedStun.For(Url));
        }
        finally { AdvertisedStun.Note(Url, null); }
    }

    [Fact]
    public async Task Saved_https_alias_metadata_credentials_and_ids_win_without_writes_or_same_IP_merging()
    {
        var h = new Net(Listing("https://region.example.net:28443/match", "https://other.example.net:28443/match"));
        var (catalog, book, _) = Catalog(h);
        var saved = book.Add("http://region.example.net:28090/match", "My chosen label", "CUSTOM", "http");
        book.SetSecret(saved.Id, "synthetic-test-only");
        var before = File.ReadAllBytes(Path.Combine(_dir, "servers.json"));
        var view = await catalog.ReadAsync(default);
        Assert.Equal(2, view.Entries.Count);
        var merged = view.Entries.Single(e => e.Saved);
        Assert.Equal(saved.Id, merged.Id);
        Assert.Equal("My chosen label", merged.Label);
        Assert.Equal("CUSTOM", merged.Region);
        Assert.Equal("http", merged.HttpsMode);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_dir, "servers.json")));
        Assert.Equal("synthetic-test-only", book.ReadSecret(saved.Id));
        Assert.Equal(saved.Id, (await catalog.SaveAsync(ClientServerCatalog.DiscoveredId(saved.MatchUrl), default)).Id);
        Assert.Single(book.List());
    }

    [Fact]
    public async Task Use_or_optional_save_persists_only_chosen_entry_and_preserves_favorite_alias()
    {
        var (catalog, book, _) = Catalog(new Net(Listing(Url, "https://other.example.net/match")));
        var row = (await catalog.ListAsync(default)).Entries[0];
        var saved = await catalog.SaveAsync(row.Id, default);
        Assert.Single(book.List());
        Assert.False(book.HasSecret(saved.Id));
        var later = (await catalog.ListAsync(default)).Entries;
        Assert.Equal(saved.Id, catalog.Aliases(later)[row.Id]);
        var resolved = await catalog.ResolveAsync(row.Id, default);
        Assert.True(resolved.Saved);
        Assert.Equal(saved.Id, resolved.Id);
    }

    [Fact]
    public async Task Rename_keeps_discovery_id_and_duplicate_upgrade_twins_prefer_TLS_not_unverified_ids()
    {
        var h = new Net("""
          {"service":"exvs2-master","servers":[
          {"id":"same-claimed-id","name":"First","matchUrl":"http://region.example.net:28090/match"},
          {"id":"another-id","name":"TLS twin","matchUrl":"https://region.example.net:28443/match"},
          {"id":"same-claimed-id","name":"Different service","matchUrl":"https://region.example.net:28443/other/match"}]}
          """);
        var (catalog, _, master) = Catalog(h);
        var rows = (await catalog.ListAsync(default)).Entries;
        Assert.Equal(2, rows.Count);
        var id = rows[0].Id;
        Assert.Equal("https://region.example.net:28443/match", rows[0].MatchUrl);
        h.Listing = """{"service":"exvs2-master","servers":[{"id":"renamed-id","name":"New name","matchUrl":"https://region.example.net:28443/match"}]}""";
        master.InvalidateForTests();
        var renamed = Assert.Single((await catalog.ListAsync(default)).Entries);
        Assert.Equal(id, renamed.Id);
        Assert.Equal("New name", renamed.Label);
    }

    [Fact]
    public async Task Discovery_cap_is_explicit_and_never_drops_manually_saved_LAN_entries()
    {
        var (catalog, book, _) = Catalog(new Net(Listing(Enumerable.Range(0, 60).Select(i => $"https://r{i}.example.net/match").ToArray())));
        book.Add("http://192.168.10.3:28090/match", "Manual LAN");
        var result = await catalog.ListAsync(default);
        Assert.Equal(ClientServerCatalog.MaxDiscovered + 1, result.Entries.Count);
        Assert.Contains(result.Entries, r => r.Saved && r.Label == "Manual LAN");
        Assert.Contains("first 50", result.Message);
    }

    [Fact]
    public async Task Failure_uses_bounded_last_good_then_removal_drops_discovered_not_saved()
    {
        var h = new Net(Listing(Url, "https://other.example.net/match"));
        var (catalog, book, master) = Catalog(h);
        book.Add(Url, "Keep me");
        await catalog.ListAsync(default);
        h.MasterDown = true; master.InvalidateForTests();
        var failed = await catalog.ListAsync(default);
        Assert.Equal(2, failed.Entries.Count);
        Assert.All(failed.Entries, e => Assert.True(e.Stale));
        h.MasterDown = false; h.Listing = Listing(); master.InvalidateForTests();
        var recovered = await catalog.ListAsync(default);
        Assert.Equal("Keep me", Assert.Single(recovered.Entries).Label);
        master.SetDiscoveryEnabled(false);
        var calls = h.Calls.Count;
        Assert.Single((await catalog.ListAsync(default)).Entries);
        Assert.Equal(calls, h.Calls.Count);
    }

    [Fact]
    public async Task Expired_cache_and_changed_master_do_not_keep_polling_old_discoveries()
    {
        var h = new Net(Listing(Url));
        var (catalog, _, master) = Catalog(h);
        await catalog.ListAsync(default);
        var path = Path.Combine(_dir, "masterlist.cache.json");
        var cache = JsonNode.Parse(File.ReadAllText(path))!;
        cache["savedAt"] = DateTime.UtcNow.AddDays(-2);
        File.WriteAllText(path, cache.ToJsonString());
        h.MasterDown = true; master.InvalidateForTests();
        Assert.Empty((await catalog.ListAsync(default)).Entries);
        master.SetUrl("https://different.example.net");
        Assert.Empty((await catalog.ListAsync(default)).Entries);
    }

    [Fact]
    public async Task Unsupported_and_oversized_feeds_are_unknown_not_online_zero()
    {
        var h = new Net(Listing(Url)) { Unsupported = true };
        var (catalog, _, _) = Catalog(h);
        var sample = Assert.Single((await catalog.ReadAsync(default)).Samples).Value;
        Assert.Equal("no_list", sample.Players.State);
        Assert.NotEqual(MatchState.Online, sample.Status.State);
        Assert.Null(sample.Status.Online);
        var oversized = Catalog(new Net(Listing(Url)) { Oversize = true }).Catalog;
        sample = Assert.Single((await oversized.ReadAsync(default)).Samples).Value;
        Assert.NotEqual("online", sample.Players.State);
        Assert.NotEqual(MatchState.Online, sample.Status.State);
    }

    [Fact]
    public async Task Public_HTTP_and_private_entries_are_not_automatically_polled()
    {
        var h = new Net(Listing("http://public.example.net:28090/match", "https://127.0.0.1/match",
            "https://169.254.169.254/match", "https://168.63.129.16/match", "https://router.local/match"));
        var (catalog, _, _) = Catalog(h);
        var sample = Assert.Single((await catalog.ReadAsync(default)).Samples).Value;
        Assert.Equal("unavailable", sample.Players.State);
        Assert.All(h.Calls, c => Assert.EndsWith("/api/v1/servers", c.Url));
        var row = Assert.Single((await catalog.ListAsync(default)).Entries);
        await Assert.ThrowsAsync<Exvs2.CardServer.Http.ApiException>(() => catalog.SaveAsync(row.Id, default));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("168.63.129.16")]
    [InlineData("::1")]
    [InlineData("::ffff:10.1.1.1")]
    [InlineData("64:ff9b::a00:1")]
    [InlineData("2002:7f00:1::")]
    public void DNS_resolution_rejects_private_metadata_and_transition_addresses_even_in_mixed_answers(string address)
    {
        Assert.Throws<HttpRequestException>(() => PublicDiscoveryHttp.ValidateAddresses(new[]
            { IPAddress.Parse("203.0.113.1"), IPAddress.Parse(address) }));
        using var handler = PublicDiscoveryHttp.Handler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
    }

    [Fact]
    public async Task Polling_has_bounded_concurrency_and_timeouts()
    {
        var h = new Net(Listing(Enumerable.Range(0, 12).Select(i => $"https://r{i}.example.net/match").ToArray()));
        var (catalog, _, _) = Catalog(h);
        await catalog.ReadAsync(default);
        Assert.InRange(h.Peak, 1, ClientServerCatalog.Concurrency * 2);
        var slow = Catalog(new Net(Listing(Url)) { DelayPlayers = true }).Catalog;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        Assert.NotEqual("online", Assert.Single((await slow.ReadAsync(deadline.Token)).Samples).Value.Players.State);
    }

    [Fact]
    public async Task Master_body_limit_and_per_master_timeout_are_enforced()
    {
        var h = new Net(new string('x', ClientMasterList.MaxBytes + 1));
        var (_, _, master) = Catalog(h);
        Assert.False((await master.FetchAsync(default)).Ok);
        h.Listing = Listing(Url); h.DelayMaster = true; master.InvalidateForTests();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        Assert.False((await master.FetchAsync(deadline.Token)).Ok);
    }

    [Fact]
    public async Task Real_web_routes_aggregate_unsaved_catalog_and_never_switch_selected_target()
    {
        await using var c = await TestClient.Start();
        var la = c.Rt.Servers.Add("https://la.example.net/match", "Selected LA");
        c.Rt.Servers.SetSecret(la.Id, "synthetic-test-only");
        c.Rt.Config.Config.Matchmaking.MatchUrl = la.MatchUrl;
        c.Rt.Config.Config.Matchmaking.Label = la.Label;
        File.WriteAllText(c.Rt.Config.Path!, JsonSerializer.Serialize(c.Rt.Config.Config, Exvs2.CardServer.Core.Config.ServerConfig.JsonOptions));
        var before = c.Rt.SelectedMatchUrl();
        var h = new Net(Listing(Url));
        var master = new ClientMasterList(c.Data, h);
        master.SetUrl("https://master.example.net");
        c.Rt.Catalog = new(c.Rt.Servers, master, h, h);
        c.Rt.TagKeys = new ClientTagKeys(c.Rt, h);
        var browser = await c.Get("/api/op/servers");
        var row = Assert.Single(browser["servers"]!.AsArray(), r => !r!["saved"]!.GetValue<bool>());
        Assert.False(row!["saved"]!.GetValue<bool>());
        var all = await c.Get("/api/op/servers/players");
        var discovered = all["servers"]!.AsArray().Single(r => r!["id"]!.GetValue<string>() == row["id"]!.GetValue<string>());
        Assert.Equal("DEMO <safe>", discovered!["players"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(la.Id, Assert.Single(c.Rt.Servers.List()).Id);
        Assert.Equal(before, c.Rt.SelectedMatchUrl());
        Assert.Equal(la.MatchUrl, c.Rt.Config.Config.Matchmaking.MatchUrl);
        Assert.Equal("synthetic-test-only", c.Rt.Servers.ReadSecret(la.Id));
        Assert.Null(c.Rt.PendingMatchSwitch);
        Assert.All(h.Calls, request => Assert.False(request.HasCredential));
        await c.Post($"/api/op/servers/{row["id"]!.GetValue<string>()}/save", new { });
        Assert.Equal(2, c.Rt.Servers.List().Count);
        var afterSave = await c.Get($"/api/op/servers/{row["id"]!.GetValue<string>()}/players");
        Assert.Equal("DEMO <safe>", afterSave["players"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(before, c.Rt.SelectedMatchUrl());
        Assert.DoesNotContain(h.Calls, request => request.Method == "POST");
    }
}
