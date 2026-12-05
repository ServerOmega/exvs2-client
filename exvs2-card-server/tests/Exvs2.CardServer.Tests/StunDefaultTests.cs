using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Protocol.Game;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// 2026-11-19: cabs on the Client got SRV_MATCH but no SRV_STUN (stunHost empty in cardserver.json), so they asked the
/// Server A matchmaker for node ids and pings but never ran STUN and never sent EntryMatching. With no stunHost the card server
/// now sends the matchmaker's own host as SRV_STUN.
/// </summary>
public class StunDefaultTests
{
    [Theory]
    [InlineData("http://mm.example.invalid:28090/match", "", "mm.example.invalid")]
    [InlineData("https://mm.example.invalid/match", "", "mm.example.invalid")]
    [InlineData("http://mm.example.invalid:28090/match", "stun.example.invalid", "stun.example.invalid")]
    [InlineData("http://mm.example.invalid:28090/match", "off", "")]
    [InlineData("http://mm.example.invalid:28090/match", " None ", "")]
    [InlineData("", "", "")]
    [InlineData("not a url", "", "")]
    [InlineData("", "stun.example.invalid", "stun.example.invalid")]
    public void Effective_stun_host(string matchUrl, string stunHost, string expected)
    {
        var mm = new MatchmakingConfig { MatchUrl = matchUrl, StunHost = stunHost };
        Assert.Equal(expected, mm.EffectiveStunHost());
    }

    [Fact]
    public async Task RegisterPcb_sends_the_match_host_as_stun_when_no_stun_host_is_set()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.MatchUrl = "http://127.0.0.1:28999/match";
        cfg.Matchmaking.StunHost = "";
        await using var s = await TestServer.Start(cfg);
        var reg = await s.Send(new FakeCab().RegisterPcb());
        Assert.Equal(Error.Success, reg.Error);
        var stun = Assert.Single(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvStun);
        Assert.Equal("127.0.0.1", stun.Uri);
        Assert.Equal(3478u, stun.Port);
    }

    [Fact]
    public async Task RegisterPcb_sends_no_stun_when_stun_is_off_or_offline()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.MatchUrl = "http://127.0.0.1:28999/match";
        cfg.Matchmaking.StunHost = "off";
        await using (var s = await TestServer.Start(cfg))
        {
            var reg = await s.Send(new FakeCab().RegisterPcb());
            Assert.DoesNotContain(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvStun);
            Assert.Single(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch);
        }

        var offline = TestServer.BaseConfig();
        offline.Matchmaking.MatchUrl = "";
        offline.Matchmaking.StunHost = "";
        await using (var s = await TestServer.Start(offline))
        {
            var reg = await s.Send(new FakeCab().RegisterPcb());
            Assert.Empty(reg.RegisterPcb.ServerInfo);
        }
    }
}
