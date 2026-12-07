using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>Review fixes on the HTTPS-first and plain-HTTP warning code: what the probe accepts, the manual switch, and the warning text.</summary>
public sealed class ClientSecurityReview20261207Tests
{
    private sealed class Reply(HttpStatusCode code, string contentType, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var res = new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8) };
            res.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            return Task.FromResult(res);
        }
    }

    [Fact]
    public async Task Match_probe_accepts_a_matchmaker_status_reply()
    {
        var h = new Reply(HttpStatusCode.OK, "application/json", """{"version":"0.7.0+test","online":3,"searching":1}""");
        Assert.True(await HttpsFirst.ProbeMatchAsync("https://mm.example.net:28443/match", h));
    }

    [Theory]
    [InlineData("text/html", "<html><body>Welcome</body></html>")]
    [InlineData("application/json", "{}")]
    [InlineData("application/json", """{"error":"nope"}""")]
    [InlineData("text/plain", "ok")]
    public async Task Match_probe_rejects_a_200_that_is_not_a_matchmaker_status(string type, string body)
    {
        var h = new Reply(HttpStatusCode.OK, type, body);
        Assert.False(await HttpsFirst.ProbeMatchAsync("https://mm.example.net:28443/match", h));
    }

    [Fact]
    public async Task Manual_switch_to_https_is_refused_while_https_does_not_answer()
    {
        await using var c = await TestClient.Start();
        var add = await c.Post("api/op/servers/add", new { matchUrl = "http://203.0.113.9:28090", label = "Pub", plainHttp = "true" });
        var id = add["id"]!.GetValue<string>();
        c.Rt.HttpsFirstProbe = (_, _, _) => Task.FromResult(false);
        var res = await c.PostRaw($"api/op/servers/{id}/use-https", new { });
        Assert.False(res.IsSuccessStatusCode);
        Assert.Equal(HttpsFirst.HttpsDidntAnswer, System.Text.Json.Nodes.JsonNode.Parse(await res.Content.ReadAsStringAsync())!["message"]!.GetValue<string>());
        var row = (await c.Get("api/op/servers"))["servers"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == id)!;
        Assert.StartsWith("http://", row["matchUrl"]!.GetValue<string>());
        Assert.NotEqual(HttpsFirst.ModeHttps, row["httpsMode"]!.GetValue<string>());
    }

    [Fact]
    public void Plain_http_warning_is_one_plain_line_with_no_host_or_address()
    {
        var text = ClientRuntime.PlainHttpRisk("http://203.0.113.9:28090/match");
        Assert.Equal(ClientRuntime.PlainHttpRiskText, text);
        Assert.DoesNotContain("203.0.113", text);
        Assert.DoesNotContain("28090", text);
        Assert.DoesNotContain("://", text);
        Assert.DoesNotContain("\n", text);
    }
}
