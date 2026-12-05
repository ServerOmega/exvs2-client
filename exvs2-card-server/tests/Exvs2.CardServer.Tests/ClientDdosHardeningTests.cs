using System.Net;
using System.Text;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-27 security] Matchmaker reply caps, no redirects, and master-list rows that point at this PC or the LAN.</summary>
public sealed class ClientDdosHardeningTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ddos-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Theory]
    [InlineData("mm.example.net", true)]
    [InlineData("8.8.4.4", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.1", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.1.72", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("100.128.0.1", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("[::1]", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("localhost", false)]
    [InlineData("router.local", false)]
    [InlineData("nas.lan", false)]
    [InlineData("intranet", false)]
    [InlineData("", false)]
    public void Public_host_classification(string host, bool expected) => Assert.Equal(expected, PublicAddress.IsPublicHost(host));

    private sealed class Fixed(string body, HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task Master_list_drops_rows_and_hubs_that_point_at_this_pc_or_the_lan()
    {
        var json = """
            {"service":"exvs2-master","updatedAt":"2026-11-27T12:00:00Z","servers":[
              {"id":"a","name":"Public","matchUrl":"http://mm.example.net:28090/match","hub":{"host":"hub.example.net","port":48100}},
              {"id":"b","name":"Loop","matchUrl":"http://127.0.0.1:28090/match"},
              {"id":"c","name":"Lan","matchUrl":"http://192.168.1.1/match"},
              {"id":"d","name":"Ten","matchUrl":"http://10.0.0.1:28090/match"},
              {"id":"e","name":"Meta","matchUrl":"http://169.254.169.254/match"},
              {"id":"f","name":"Cgnat","matchUrl":"http://100.64.1.1:28090/match"},
              {"id":"g","name":"Local","matchUrl":"http://localhost:28090/match"},
              {"id":"h","name":"V6","matchUrl":"http://[::1]:28090/match"},
              {"id":"i","name":"LanHub","matchUrl":"http://mm2.example.net:28090/match","hub":{"host":"192.168.1.245","port":48100}}
            ]}
            """;
        var l = new ClientMasterList(_dir, new Fixed(json));
        l.SetUrl("https://master.example.net");
        var r = await l.FetchAsync(CancellationToken.None);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(new[] { "Public", "LanHub" }, r.Rows.Select(x => x.Name).OrderBy(x => x == "LanHub").ToArray());
        Assert.NotNull(r.Rows.Single(x => x.Name == "Public").Hub);
        Assert.Null(r.Rows.Single(x => x.Name == "LanHub").Hub);   // the server stays, its LAN hub doesn't
    }

    [Fact]
    public void Addresses_typed_by_hand_may_still_be_on_the_lan()
    {
        Assert.Equal("http://192.168.1.10:28090/match", ClientRuntime.NormalizeMatchUrl("192.168.1.10"));
        Assert.Equal("http://127.0.0.1:28090/match", ClientRuntime.NormalizeMatchUrl("127.0.0.1"));
    }

    [Fact]
    public void Matchmaker_handler_never_follows_redirects_or_keeps_cookies()
    {
        using var h = MmHttp.Handler();
        Assert.False(h.AllowAutoRedirect);
        Assert.False(h.UseCookies);
        Assert.Equal(64, h.MaxResponseHeadersLength);
    }

    [Fact]
    public async Task A_huge_matchmaker_reply_is_refused_not_buffered()
    {
        using var http = MmHttp.Client(new Fixed(new string('x', (int)MmHttp.MaxReplyBytes + 1024)), TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync("http://mm.example.net/tag/rooms"));
        using var ok = MmHttp.Client(new Fixed("{\"rooms\":[]}"), TimeSpan.FromSeconds(5));
        Assert.Equal("{\"rooms\":[]}", await ok.GetStringAsync("http://mm.example.net/tag/rooms"));
    }

    [Fact]
    public async Task A_redirect_reply_is_returned_not_followed()
    {
        // a real socket: a tiny HTTP server that answers 302 to the LAN
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var hits = 0;
        var server = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            Interlocked.Increment(ref hits);
            var s = c.GetStream(); var buf = new byte[4096]; await s.ReadAsync(buf);
            var resp = "HTTP/1.1 302 Found\r\nLocation: http://192.168.1.1/admin\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(resp));
        });
        using var http = MmHttp.Client(MmHttp.Handler(), TimeSpan.FromSeconds(5));
        using var r = await http.GetAsync($"http://127.0.0.1:{port}/tag/rooms");
        Assert.Equal(HttpStatusCode.Found, r.StatusCode);
        await server;
        listener.Stop();
        Assert.Equal(1, hits);
    }
}
