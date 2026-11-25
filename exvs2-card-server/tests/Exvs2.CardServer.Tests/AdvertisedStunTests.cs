using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Protocol.Game;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-25 server package] A matchmaker behind NAT advertises an outside STUN in /status; a card server that
/// reaches it on a private address (and has no StunHost) gives that STUN to its cabs.</summary>
public class AdvertisedStunTests
{
    [Theory]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.1.1", true)]
    [InlineData("172.32.1.1", false)]
    [InlineData("192.168.1.20", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("100.64.3.3", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("[fe80::1]", true)]
    [InlineData("localhost", true)]
    [InlineData("gamepc.local", true)]
    [InlineData("203.0.113.9", false)]
    [InlineData("mm.example.invalid", false)]
    public void Private_hosts(string host, bool expected) => Assert.Equal(expected, AdvertisedStun.IsPrivateHost(host));

    [Theory]
    [InlineData("stun.example.invalid:3478", "stun.example.invalid", 3478)]
    [InlineData("[2001:db8::1]:3500", "2001:db8::1", 3500)]
    [InlineData("stun.example.invalid", null, 0)]
    [InlineData("stun.example.invalid:0", null, 0)]
    [InlineData("192.168.1.2:3478", null, 0)]
    [InlineData("a b:1", null, 0)]
    [InlineData("", null, 0)]
    public void Parse(string s, string? host, int port)
    {
        var r = AdvertisedStun.Parse(s);
        if (host is null) Assert.Null(r);
        else Assert.Equal((host, port), r!.Value);
    }

    [Fact]
    public async Task Private_match_url_with_no_stun_host_uses_the_advertised_stun()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.MatchUrl = "http://192.168.77.5:28977/match";
        cfg.Matchmaking.StunHost = "";
        AdvertisedStun.Note(cfg.Matchmaking.MatchUrl, "stun.example.invalid:3479");
        try
        {
            await using var s = await TestServer.Start(cfg);
            var reg = await s.Send(new FakeCab().RegisterPcb());
            var stun = Assert.Single(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvStun);
            Assert.Equal(("stun.example.invalid", 3479u), (stun.Uri, stun.Port));
        }
        finally { AdvertisedStun.Note(cfg.Matchmaking.MatchUrl, null); }
    }

    [Fact]
    public async Task Own_stun_host_or_public_match_url_ignore_the_advertised_one()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.MatchUrl = "http://192.168.77.6:28978/match";
        cfg.Matchmaking.StunHost = "own-stun.example.invalid";
        AdvertisedStun.Note(cfg.Matchmaking.MatchUrl, "stun.example.invalid:3479");
        AdvertisedStun.Note("http://mm.example.invalid:28979/match", "stun.example.invalid:3479");
        try
        {
            await using (var s = await TestServer.Start(cfg))
            {
                var reg = await s.Send(new FakeCab().RegisterPcb());
                Assert.Equal("own-stun.example.invalid", Assert.Single(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvStun).Uri);
            }
            var pub = TestServer.BaseConfig();
            pub.Matchmaking.MatchUrl = "http://mm.example.invalid:28979/match";
            pub.Matchmaking.StunHost = "";
            await using (var s = await TestServer.Start(pub))
            {
                var reg = await s.Send(new FakeCab().RegisterPcb());
                Assert.Equal("mm.example.invalid", Assert.Single(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvStun).Uri);
            }
        }
        finally
        {
            AdvertisedStun.Note(cfg.Matchmaking.MatchUrl, null);
            AdvertisedStun.Note("http://mm.example.invalid:28979/match", null);
        }
    }

    [Fact]
    public async Task The_status_probe_learns_and_forgets_the_advertised_stun()
    {
        var url = "http://192.168.77.7:28980/match";
        var body = """{"service":"exvs2-matchmaking","version":"0.7.0+x","online":0,"stun":"stun.example.invalid:3478"}""";
        var probe = new Exvs2.CardServer.Local.Net.MatchmakerProbe(new StubHandler(() => body));
        await probe.CheckAsync(url);
        Assert.Equal(("stun.example.invalid", 3478), AdvertisedStun.For(url)!.Value);
        body = """{"service":"exvs2-matchmaking","version":"0.7.0+x","online":0}""";
        await probe.CheckAsync(url);
        Assert.Null(AdvertisedStun.For(url));
    }

    private sealed class StubHandler(Func<string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body()) });
    }
}
