using System.Net;
using System.Net.Sockets;
using System.Text;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08, from #15 by ahhlun] Public discovered reads: connect only to a checked public IP, read-only signature
/// checks are covered in MmSignatureTests, a reply without a players array is no list, and card out clears presence.</summary>
public sealed class PublicReadPortTests
{
    private static IPAddress Ip(string host) => IPAddress.Parse(host);

    [Theory]
    [InlineData("https://master.example.net", true)]
    [InlineData("http://master.example.net:8080", true)]
    [InlineData("https://8.8.8.8", true)]
    [InlineData("http://127.0.0.1:8080", false)]
    [InlineData("http://localhost:8080", false)]
    [InlineData("http://192.168.1.20", false)]
    [InlineData("http://10.0.0.5", false)]
    [InlineData("http://[::1]:8080", false)]
    [InlineData("http://master.local", false)]
    [InlineData("", false)]
    public void Only_public_hosts_are_public_targets(string url, bool expected) =>
        Assert.Equal(expected, PublicReadHttp.IsPublicTarget(url));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("10.1.2.3")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("168.63.129.16")]
    [InlineData("::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:10.1.1.1")]
    [InlineData("64:ff9b::a00:1")]
    [InlineData("2002:7f00:1::")]
    public void Dns_answers_with_any_non_public_address_are_rejected(string address)
    {
        Assert.Throws<HttpRequestException>(() => PublicReadHttp.ValidateAddresses(new[] { Ip("8.8.8.8"), Ip(address) }));
        Assert.Throws<HttpRequestException>(() => PublicReadHttp.ValidateAddresses(Array.Empty<IPAddress>()));
    }

    [Fact]
    public void All_public_dns_answers_pass() =>
        PublicReadHttp.ValidateAddresses(new[] { Ip("8.8.8.8"), Ip("2606:4700::1111") });

    private sealed class Recorder : HttpMessageHandler
    {
        public readonly List<string> Calls = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Calls.Add(req.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    [Fact]
    public async Task Router_guards_only_marked_reads_of_public_hosts()
    {
        var normal = new Recorder();
        var guarded = new Recorder();
        using var c = new HttpClient(new PublicReadRouter(normal, guarded));
        await c.GetAsync("https://master.example.net/api/v1/servers");                                       // public, not marked
        using (var r = new HttpRequestMessage(HttpMethod.Get, "https://master.example.net/api/v1/servers").AsPublicRead(true))
            await c.SendAsync(r);                                                                             // public, marked
        using (var r = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:8080/api/v1/servers").AsPublicRead(true))
            await c.SendAsync(r);                                                                             // loopback, marked
        using (var r = new HttpRequestMessage(HttpMethod.Get, "http://192.168.1.20/status").AsPublicRead(true))
            await c.SendAsync(r);                                                                             // LAN, marked
        Assert.Equal(3, normal.Calls.Count);
        Assert.Single(guarded.Calls);
    }

    [Fact]
    public async Task Guarded_connect_refuses_a_public_name_that_resolves_to_a_private_address()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var old = PublicReadHttp.Resolve;
        try
        {
            PublicReadHttp.Resolve = (_, _) => Task.FromResult(new[] { IPAddress.Loopback });
            using var c = new HttpClient(PublicReadHttp.GuardedHandler()) { Timeout = TimeSpan.FromSeconds(5) };
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => c.GetAsync($"http://rebind.example.net:{port}/api/v1/servers"));
            Assert.Contains("non-public", ex.ToString());
            Assert.False(listener.Pending(), "the guarded transport must not connect to the private address");
        }
        finally { PublicReadHttp.Resolve = old; listener.Stop(); }
    }

    private sealed class CountingResolver(IPAddress[] answer)
    {
        public readonly List<string> Hosts = new();
        public Task<IPAddress[]> Resolve(string host, CancellationToken ct) { lock (Hosts) Hosts.Add(host); return Task.FromResult(answer); }
    }

    [Fact]
    public async Task Guarded_transport_resolves_once_and_refuses_a_private_answer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var old = PublicReadHttp.Resolve;
        var resolver = new CountingResolver(new[] { IPAddress.Loopback });
        try
        {
            PublicReadHttp.Resolve = resolver.Resolve;
            using var c = new HttpClient(PublicReadHttp.GuardedHandler()) { Timeout = TimeSpan.FromSeconds(5) };
            await Assert.ThrowsAsync<HttpRequestException>(() => c.GetAsync($"http://listed.example.net:{port}/status"));
            Assert.Equal(new[] { "listed.example.net" }, resolver.Hosts);
            Assert.False(listener.Pending());
        }
        finally { PublicReadHttp.Resolve = old; listener.Stop(); }
    }

    // ---- master list: public masters guarded, LAN / loopback masters unchanged ----

    private static async Task<(string Body, string Path)> ServeOnce(TcpListener listener)
    {
        using var s = await listener.AcceptTcpClientAsync();
        var stream = s.GetStream();
        var buf = new byte[8192];
        var n = await stream.ReadAsync(buf);
        var reqText = Encoding.ASCII.GetString(buf, 0, n);
        var path = reqText.Split(' ')[1];
        var body = "{\"service\":\"exvs2-master\",\"servers\":[{\"id\":\"a\",\"name\":\"Listed A\",\"matchUrl\":\"https://listed.example.net/match\"}]}";
        var resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(resp));
        return (body, path);
    }

    [Fact]
    public async Task Loopback_master_still_answers_through_the_router()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = ServeOnce(listener);
        var dir = Directory.CreateTempSubdirectory("public-read-master-").FullName;
        try
        {
            var list = new ClientMasterList(dir);
            list.SetUrl($"http://127.0.0.1:{port}");
            var r = await list.FetchAsync(CancellationToken.None);
            Assert.True(r.Ok, r.Message);
            Assert.Single(r.Rows);
            Assert.Equal("/api/v1/servers", (await serve).Path);
        }
        finally { listener.Stop(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Public_master_whose_name_resolves_privately_is_not_contacted()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var old = PublicReadHttp.Resolve;
        var dir = Directory.CreateTempSubdirectory("public-read-master-").FullName;
        try
        {
            PublicReadHttp.Resolve = (_, _) => Task.FromResult(new[] { IPAddress.Loopback });
            var list = new ClientMasterList(dir);
            list.SetUrl($"http://master.example.net:{port}");
            var r = await list.FetchAsync(CancellationToken.None);
            Assert.False(r.Ok);
            Assert.Empty(r.Rows);
            await Task.Delay(100);
            Assert.False(listener.Pending(), "a public master name that resolves to this PC must not be contacted");
        }
        finally { PublicReadHttp.Resolve = old; listener.Stop(); Directory.Delete(dir, true); }
    }

    // ---- player list: no players array = no list ----

    private sealed class Reply(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"online\":3}")]
    [InlineData("{\"players\":null}")]
    [InlineData("{\"players\":\"none\"}")]
    public async Task Reply_without_a_players_array_is_no_list_not_zero_players(string json)
    {
        var client = new PlayerListClient(new Reply(json));
        var r = await client.FetchAsync("https://listed.example.net/match", CancellationToken.None);
        Assert.Equal("no_list", r.State);
        Assert.Empty(r.Players);
    }

    [Fact]
    public async Task Reply_that_is_not_a_JSON_object_is_not_shown_as_online()
    {
        var client = new PlayerListClient(new Reply("[]"));
        var r = await client.FetchAsync("https://listed.example.net/match", CancellationToken.None);
        Assert.NotEqual("online", r.State);
        Assert.Empty(r.Players);
    }

    [Fact]
    public async Task Reply_with_an_empty_players_array_is_still_zero_players()
    {
        var client = new PlayerListClient(new Reply("{\"players\":[]}"));
        var r = await client.FetchAsync("https://listed.example.net/match", CancellationToken.None);
        Assert.Equal("online", r.State);
        Assert.Empty(r.Players);
    }
}
