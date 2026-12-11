using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-10 bars] A server that doesn't measure connection bars is told apart from "not measured yet".</summary>
public sealed class BarsMeasuredTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("barsm-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class Fake(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    [Theory]
    [InlineData("""{"players":[],"barsMeasured":true}""", true)]
    [InlineData("""{"players":[],"barsMeasured":false}""", false)]
    [InlineData("""{"players":[]}""", null)]
    [InlineData("""{"players":[],"barsMeasured":"yes"}""", null)]
    public async Task PlayerListReadsBarsMeasured(string json, bool? want)
    {
        var r = await new PlayerListClient(new Fake(json)).FetchAsync("http://mm.example.net/match", default);
        Assert.Equal("online", r.State);
        Assert.Equal(want, r.BarsMeasured);
    }

    [Fact]
    public void PresenceKeepsTheProbeWhenTheFilterIsOffButBarsAreMeasured()
    {
        var r = PlayerListClient.ParseConn(JsonNode.Parse("""
            {"ok":true,"connFilter":{"enabled":false},"barsMeasured":true,
             "probe":{"port":28091,"session":"00112233445566778899aabbccddeeff","intervalMs":200},
             "connection":{"shown":"wired","bars":4,"rttMs":55.5}}
            """)!.AsObject())!;
        Assert.False(r.Enabled);                 // the filter stays off
        Assert.True(r.BarsMeasured);
        Assert.Equal(28091, r.ProbePort);
        Assert.Equal("00112233445566778899aabbccddeeff", r.ProbeSession);
        Assert.Equal(4, r.Bars);
        Assert.Equal(55.5, r.RttMs);

        // filter off and no bars-only probe: unchanged, no probe
        var off = PlayerListClient.ParseConn(JsonNode.Parse("""{"ok":true,"connFilter":{"enabled":false},"probe":{"port":28091,"session":"00112233445566778899aabbccddeeff"}}""")!.AsObject())!;
        Assert.False(off.Enabled);
        Assert.False(off.BarsMeasured);
        Assert.Null(off.ProbeSession);
        // a bad session is ignored
        var bad = PlayerListClient.ParseConn(JsonNode.Parse("""{"connFilter":{"enabled":false},"barsMeasured":true,"probe":{"port":28091,"session":"zz"}}""")!.AsObject())!;
        Assert.Null(bad.ProbeSession);
    }

    [Fact]
    public async Task MasterListKeepsConnFilterOfServersWithTheFilterOff()
    {
        const string listing = """
            {"service":"exvs2-master","servers":[
              {"id":"a","name":"Server A","matchUrl":"http://a.example.net:28080/match","connFilter":{"enabled":true,"bars":true}},
              {"id":"b","name":"Server B","matchUrl":"http://b.example.net:28080/match","connFilter":{"enabled":false,"bars":false}}
            ]}
            """;
        var l = new ClientMasterList(_dir, new Fake(listing));
        l.SetUrl("http://master.example.net");
        Assert.True((await l.FetchAsync(default)).Ok);
        var a = l.ListedConnFilter("http://a.example.net:28080/match");
        Assert.True(a.Found);
        Assert.True(a.Conn is { Enabled: true });
        var b = l.ListedConnFilter("http://b.example.net:28080/match");
        Assert.True(b.Found);
        Assert.True(b.Conn is { Enabled: false });
        Assert.False(l.ListedConnFilter("http://c.example.net/match").Found);

        // survives a restart from the saved cache
        var again = new ClientMasterList(_dir, new Fake(listing));
        Assert.True(again.ListedConnFilter("http://b.example.net:28080/match").Conn is { Enabled: false });
    }

    [Fact]
    public void PagesShowADashWhenAServerDoesntMeasureBars()
    {
        string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
        var app = Asset("app.js");
        Assert.Contains("This server doesn't measure connection quality", app);
        Assert.Contains("window.exvs2QNone = qNone;", app);
        var parity = Asset("parity.js");
        Assert.Contains("withBarsFlag", parity);
        Assert.Contains("r.barsMeasured === false", parity);
        foreach (var loc in ClientI18n.Locales)
            Assert.Contains("app.this_server_doesnt_measure", Asset($"i18n.{loc}.json"));
    }
}
