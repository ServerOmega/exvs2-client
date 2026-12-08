using System.Net;
using System.Text;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>2026-11-19: optional master list source for the server browser (exvs2-lobbies docs/MASTER-SERVER.md).</summary>
public sealed class MasterListTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mlist-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class FakeMaster(string json, HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        public readonly List<string> Urls = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Urls.Add(r.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private const string Listing = """
        {"service":"exvs2-master","updatedAt":"2026-11-19T12:00:00Z","count":2,"servers":[
          {"id":"srv-a","name":"Server A Main","region":"US-West","description":"west coast","endpoint":"http://mm.example.net:28080","matchUrl":"http://mm.example.net:28080/match",
           "version":"0.7.0+abc1234","gameVersion":"IB-1.13-b106547","online":5,"searching":2,"inMatch":2,"matches":1,"verified":true,
           "lms":[{"id":"main","name":"Main","maxCabs":8}]},
          {"id":"srv-b","name":"","matchUrl":"http://no-name.example.net/match"},
          {"id":"srv-c","name":"Bad url","matchUrl":"ftp://x"}
        ]}
        """;

    [Theory]
    [InlineData("", "")]
    [InlineData("master.example.net", "https://master.example.net")]
    [InlineData("http://master.example.net:28200/", "http://master.example.net:28200")]
    [InlineData("https://master.example.net/api/v1/servers", "https://master.example.net")]
    [InlineData("ftp://x", null)]
    [InlineData("http://u:p@x.example.net", null)]
    public void Normalize(string raw, string? want) => Assert.Equal(want, ClientMasterList.Normalize(raw));

    [Fact]
    public async Task Configured_master_automatically_fetches_without_saving_each_server()
    {
        var h = new FakeMaster(Listing);
        var l = new ClientMasterList(_dir, h);
        l.SetUrl("https://master.example.net/");
        var r = await l.FetchAsync(default);
        Assert.True(r.Ok);
        Assert.Single(r.Rows);
        Assert.Equal(new[] { "https://master.example.net/api/v1/servers" }, h.Urls);
        l.SetDiscoveryEnabled(false);
        await l.FetchAsync(default);
        Assert.Single(h.Urls);
    }

    [Fact]
    public async Task Fetches_cleans_and_caches_the_list()
    {
        var h = new FakeMaster(Listing);
        var l = new ClientMasterList(_dir, h);
        l.SetUrl("http://master.example.net:28200/");
        var r = await l.FetchAsync(default);
        Assert.True(r.Ok);
        var row = Assert.Single(r.Rows);   // nameless and non-http rows dropped
        Assert.Equal("Server A Main", row.Name);
        Assert.Equal("http://mm.example.net:28080/match", row.MatchUrl);
        Assert.Equal("Main", Assert.Single(row.Lms).Name);
        Assert.Equal(new[] { "http://master.example.net:28200/api/v1/servers" }, h.Urls);
        await l.FetchAsync(default);
        Assert.Single(h.Urls);             // cached
        Assert.Equal("http://master.example.net:28200", new ClientMasterList(_dir, h).Url);   // saved
        l.SetUrl("");
        Assert.Equal("", l.Url);
    }

    [Fact]
    public async Task Connection_policy_is_kept_and_cleaned()
    {
        const string json = """
            {"service":"exvs2-master","servers":[
              {"id":"srv-a","name":"A","matchUrl":"http://a.example.net:28090/match","connFilter":{"enabled":true,"verifiedWired":true,
               "widenAfterSeconds":0,"bars":true,"widenSteps":[120,60,0,99999,60,30,240,480],"allowNeverWiden":true,"maxPairRttMs":5000}},
              {"id":"srv-b","name":"B","matchUrl":"http://b.example.net:28090/match","connFilter":{"enabled":false,"bars":true,"widenSteps":[60]}},
              {"id":"srv-c","name":"C","matchUrl":"http://c.example.net:28090/match"}
            ]}
            """;
        var l = new ClientMasterList(_dir, new FakeMaster(json));
        l.SetUrl("https://master.example.net");
        var r = await l.FetchAsync(default);
        Assert.Equal(3, r.Rows.Count);
        var cf = r.Rows[0].ConnFilter!;
        Assert.True(cf.VerifiedWired && cf.Bars && cf.AllowNeverWiden);
        Assert.Equal(new[] { 30, 60, 120, 240 }, cf.WidenSteps);
        Assert.Equal(1000, cf.MaxPairRttMs);
        Assert.Null(r.Rows[1].ConnFilter);   // off = no policy shown
        Assert.Null(r.Rows[2].ConnFilter);   // older server: no field
    }

    [Fact]
    public async Task Not_a_master_or_error_is_reported()
    {
        var l = new ClientMasterList(_dir, new FakeMaster("""{"service":"exvs2-matchmaking"}"""));
        l.SetUrl("https://x.example.net");
        Assert.False((await l.FetchAsync(default)).Ok);
        var l2 = new ClientMasterList(_dir, new FakeMaster("{}", HttpStatusCode.InternalServerError));
        l2.SetUrl("https://y.example.net");
        var r = await l2.FetchAsync(default);
        Assert.False(r.Ok);
        Assert.Contains("500", r.Message);
    }

    [Fact]
    public void Bad_url_is_refused() => Assert.Throws<ApiException>(() => new ClientMasterList(_dir).SetUrl("ftp://nope"));

    [Fact]
    public async Task Every_script_a_page_loads_is_served()
    {
        var c = await TestClient.Start();
        await using var _ = c;
        c.Rt.Settings.SetupComplete = true;
        var dir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Exvs2.CardServer", "Web", "wwwroot");
        var missing = new List<string>();
        foreach (var html in Directory.GetFiles(dir, "*.html"))
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(html), "<script src=\"/([a-z0-9_-]+\\.js)\""))
            {
                var r = await c.Http.GetAsync(m.Groups[1].Value);
                if (!r.IsSuccessStatusCode) missing.Add($"{Path.GetFileName(html)} -> {m.Groups[1].Value} ({(int)r.StatusCode})");
            }
        Assert.Empty(missing);
    }
}

/// <summary>[2026-11-20] The master list cache is rewritten on every refresh; it must not leave .bak-web- files.</summary>
public sealed class MasterListCacheBackupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mlcache-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class Changing : HttpMessageHandler
    {
        private int _n;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                $$$"""{"service":"exvs2-master","servers":[{"id":"a","name":"Server A","matchUrl":"http://mm.example.net/match","online":{{{Interlocked.Increment(ref _n)}}}}]}""", Encoding.UTF8, "application/json") });
    }

    private string[] Baks(string name = "masterlist.cache.json") => Directory.GetFiles(_dir, name + ".bak-web-*");

    [Fact]
    public async Task Refreshing_the_cache_leaves_no_backups()
    {
        var l = new ClientMasterList(_dir, new Changing());
        l.SetUrl("http://master.example.net");
        for (int i = 0; i < 5; i++) { l.InvalidateForTests(); Assert.True((await l.FetchAsync(default)).Ok); }
        Assert.True(File.Exists(Path.Combine(_dir, "masterlist.cache.json")));
        Assert.Empty(Baks());
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void Startup_prunes_old_cache_backups_to_the_newest_one()
    {
        for (int i = 0; i < 20; i++) File.WriteAllText(Path.Combine(_dir, $"masterlist.cache.json.bak-web-20261120-1852{i:00}-000"), "{}");
        File.WriteAllText(Path.Combine(_dir, "client.json.bak-web-20261120-133407-540"), "{}");   // other files' backups stay
        _ = new ClientMasterList(_dir);
        var left = Baks();
        Assert.Single(left);
        Assert.EndsWith("185219-000", left[0]);
        Assert.Single(Baks("client.json"));
    }

    [Fact]
    public void Settings_writes_still_back_up_but_not_when_unchanged()
    {
        var p = Path.Combine(_dir, "servers.json");
        AtomicSettings.Write(p, "[1]");
        AtomicSettings.Write(p, "[1]");      // same text: not rewritten, no backup
        Assert.Empty(Baks("servers.json"));
        AtomicSettings.Write(p, "[2]");
        Assert.Single(Baks("servers.json"));
        Assert.Equal("[2]", File.ReadAllText(p));
        AtomicSettings.Write(p, "[3]", backup: false);
        Assert.Single(Baks("servers.json"));
        Assert.Equal("[3]", File.ReadAllText(p));
    }
}
