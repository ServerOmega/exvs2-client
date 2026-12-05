using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-20 split cabs] One Client, two matchmakers: cabs on the main game port get the active server, cabs on a
/// listen.extraGame port get that port's saved server (SRV_MATCH, STUN host, results label), with its own secret.
/// Fake addresses only (documentation / invalid hosts); nothing is contacted.
/// </summary>
public class SplitCabsTests
{
    private static int FreePort() { var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    private static async Task<Response> Send(string baseUrl, Request req)
    {
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl + "/") };
        using var content = new ByteArrayContent(req.ToByteArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        content.Headers.Add("X-Nue-Protobuf-Revision", "141");
        using var resp = await http.PostAsync("", content);
        Assert.Equal(200, (int)resp.StatusCode);
        return Response.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Cabs_on_the_extra_port_register_with_that_ports_server()
    {
        var extra = FreePort();
        await using var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, ConfigLoader.FileName);
            var cfg = JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"]!["matchUrl"] = "http://server-a.example.invalid:28090/match";
            cfg["matchmaking"]!["label"] = "Server A";
            cfg["listen"]!["extraGame"] = new JsonArray(new JsonObject { ["url"] = "http://127.0.0.1:" + extra, ["server"] = "Server B" });
            File.WriteAllText(path, cfg.ToJsonString());
        });
        // not saved yet: the extra port falls back to the active server, and Settings says so
        var st = await c.Get("api/op/settings");
        var route = st["cabRoutes"]!.AsArray().Single()!;
        Assert.Equal(extra.ToString(), route["port"]!.ToString());
        Assert.False(route["found"]!.GetValue<bool>());
        var main = "http://127.0.0.1:" + c.Rt.Server!.Context.GameListen!.IPEndPoint!.Port;
        var reg = await Send("http://127.0.0.1:" + extra, new FakeCab().RegisterPcb());
        Assert.Equal("http://server-a.example.invalid:28090/match", reg.RegisterPcb.ServerInfo.Single(i => i.ServerType == ServerType.SrvMatch).Uri);

        await c.Post("api/op/servers/add", new { matchUrl = "server-b.example.invalid:28090", label = "Server B", tagSecret = "fake-secret-fr", confirmPlainHttp = "true" });
        st = await c.Get("api/op/settings");
        route = st["cabRoutes"]!.AsArray().Single()!;
        Assert.True(route["found"]!.GetValue<bool>());
        Assert.True(route["secretSet"]!.GetValue<bool>());
        Assert.DoesNotContain("fake-secret-fr", st.ToJsonString());
        Assert.DoesNotContain("example.invalid", route.ToJsonString());

        reg = await Send("http://127.0.0.1:" + extra, new FakeCab().RegisterPcb());
        Assert.Equal("http://server-b.example.invalid:28090/match", reg.RegisterPcb.ServerInfo.Single(i => i.ServerType == ServerType.SrvMatch).Uri);
        Assert.Equal("server-b.example.invalid", reg.RegisterPcb.ServerInfo.Single(i => i.ServerType == ServerType.SrvStun).Uri);
        reg = await Send(main, new FakeCab().RegisterPcb());
        Assert.Equal("http://server-a.example.invalid:28090/match", reg.RegisterPcb.ServerInfo.Single(i => i.ServerType == ServerType.SrvMatch).Uri);
    }
}
