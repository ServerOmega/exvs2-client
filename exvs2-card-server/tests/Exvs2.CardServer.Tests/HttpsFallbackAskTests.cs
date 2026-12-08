using System.Text;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Auto mode never drops a saved HTTPS server to HTTP by itself. The Client retries the probe, keeps HTTPS,
/// and asks before using HTTP. Typed https:// (Always HTTPS) never falls back.
/// </summary>
public sealed class HttpsFallbackAskTests
{
    private static Func<string, bool, CancellationToken, Task<bool>> Answers(params string[] ok) =>
        (url, _, _) => Task.FromResult(ok.Contains(url, StringComparer.OrdinalIgnoreCase));

    private static Func<string, bool, CancellationToken, Task<HttpsProbeOutcome>> TlsFailsHttpsAnswersHttp(params string[] httpOk) =>
        (url, _, _) => Task.FromResult(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? HttpsProbeOutcome.TlsFailure
            : httpOk.Contains(url, StringComparer.OrdinalIgnoreCase) ? HttpsProbeOutcome.Ok : HttpsProbeOutcome.Transient);

    private static Func<string, bool, CancellationToken, Task<bool>> FailHttpsThenAnswer(string https, params string[] alsoOk)
    {
        var seen = 0;
        return (url, _, _) =>
        {
            if (string.Equals(url, https, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(Interlocked.Increment(ref seen) >= 2);
            return Task.FromResult(alsoOk.Contains(url, StringComparer.OrdinalIgnoreCase));
        };
    }

    [Fact]
    public void Fallback_prompt_is_one_plain_line_with_no_host_or_address()
    {
        Assert.Equal(HttpsFirst.FallbackAsk, HttpsFirst.FallbackAskText(null));
        Assert.Equal(HttpsFirst.FallbackAsk, HttpsFirst.FallbackAskText("local"));
        Assert.Equal(HttpsFirst.FallbackAsk, HttpsFirst.FallbackAskText("203.0.113.9"));
        Assert.Equal(HttpsFirst.FallbackAsk, HttpsFirst.FallbackAskText("mm.example.net"));
        Assert.Equal("Pub stopped answering securely. Connect without encryption? Your private key would cross the internet unencrypted.", HttpsFirst.FallbackAskText("Pub"));
        Assert.DoesNotContain("://", HttpsFirst.FallbackAsk);
        Assert.DoesNotContain("\n", HttpsFirst.FallbackAsk);
        Assert.DoesNotContain("28090", HttpsFirst.FallbackAsk);
        Assert.DoesNotContain("28443", HttpsFirst.FallbackAsk);
    }

    [Fact]
    public async Task Refresh_does_not_silently_fall_back_and_asks_when_http_answers()
    {
        await using var c = await TestClient.Start();
        var e = c.Rt.Servers.Add("https://203.0.113.9:28443/match", "Pub");
        c.Rt.PreferHttpsOnAdd = true;
        // [2026-12-08] only a real TLS or certificate failure on HTTPS can lead to the prompt
        c.Rt.HttpsFirstOutcomeProbe = TlsFailsHttpsAnswersHttp("http://203.0.113.9:28090/match");
        Assert.Null(await c.Rt.RefreshAutoHttpsAsync());
        Assert.Equal("https://203.0.113.9:28443/match", c.Rt.Servers.Get(e.Id).MatchUrl);
        Assert.Equal(HttpsFirst.ModeAuto, c.Rt.Servers.Get(e.Id).HttpsMode);
        var ask = c.Rt.HttpsFallbackAsk;
        Assert.NotNull(ask);
        Assert.Equal(e.Id, ask!.Id);
        Assert.Equal("Pub", ask.Label);
        Assert.Equal(HttpsFirst.FallbackAskText("Pub"), ask.Message);
        var status = await c.Get("api/status");
        Assert.Equal(e.Id, status["httpsFallbackAsk"]!["id"]!.GetValue<string>());
        Assert.Equal(ask.Message, status["httpsFallbackAsk"]!["message"]!.GetValue<string>());
        Assert.DoesNotContain("203.0.113", status["httpsFallbackAsk"]!.ToJsonString());
    }

    [Fact]
    public async Task Refresh_does_not_ask_when_http_also_fails()
    {
        await using var c = await TestClient.Start();
        var e = c.Rt.Servers.Add("https://203.0.113.9:28443/match", "Pub");
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = Answers();
        Assert.Null(await c.Rt.RefreshAutoHttpsAsync());
        Assert.Equal("https://203.0.113.9:28443/match", c.Rt.Servers.Get(e.Id).MatchUrl);
        Assert.Null(c.Rt.HttpsFallbackAsk);
    }

    [Fact]
    public async Task A_second_https_probe_success_does_not_ask()
    {
        await using var c = await TestClient.Start();
        var e = c.Rt.Servers.Add("https://203.0.113.9:28443/match", "Pub");
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = FailHttpsThenAnswer("https://203.0.113.9:28443/match", "http://203.0.113.9:28090/match");
        Assert.Null(await c.Rt.RefreshAutoHttpsAsync());
        Assert.Equal("https://203.0.113.9:28443/match", c.Rt.Servers.Get(e.Id).MatchUrl);
        Assert.Null(c.Rt.HttpsFallbackAsk);
    }

    [Fact]
    public async Task Connect_anyway_downgrades_until_https_answers_again()
    {
        await using var c = await TestClient.Start();
        var e = c.Rt.Servers.Add("https://203.0.113.9:28443/match", "Pub");
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstOutcomeProbe = TlsFailsHttpsAnswersHttp("http://203.0.113.9:28090/match");
        await c.Rt.RefreshAutoHttpsAsync();
        var r = await c.Post($"api/op/servers/{e.Id}/https-fallback", new { anyway = "true" });
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal("http://203.0.113.9:28090/match", r["matchUrl"]!.GetValue<string>());
        Assert.Equal(HttpsFirst.ModeAuto, r["httpsMode"]!.GetValue<string>());
        Assert.Equal(HttpsFirst.UsingHttpUntilHttps, r["httpsNote"]!.GetValue<string>());
        Assert.True(r["httpsFallbackAsk"] is null || r["httpsFallbackAsk"]!.GetValue<string?>() is null || r["httpsFallbackAsk"]!.GetValueKind() == System.Text.Json.JsonValueKind.Null);
        Assert.Equal("http://203.0.113.9:28090/match", c.Rt.Servers.Get(e.Id).MatchUrl);
        Assert.Equal(HttpsFirst.ModeAuto, c.Rt.Servers.Get(e.Id).HttpsMode);
        Assert.Null(c.Rt.HttpsFallbackAsk);

        c.Rt.HttpsFirstOutcomeProbe = null;
        c.Rt.HttpsFirstProbe = Answers("https://203.0.113.9:28443/match", "http://203.0.113.9:28090/match");
        var note = await c.Rt.RefreshAutoHttpsAsync();
        Assert.Equal(HttpsFirst.SwitchedHttps, note);
        Assert.Equal("https://203.0.113.9:28443/match", c.Rt.Servers.Get(e.Id).MatchUrl);
        Assert.Equal(HttpsFirst.ModeAuto, c.Rt.Servers.Get(e.Id).HttpsMode);
    }

    [Fact]
    public async Task Not_now_keeps_https_and_does_not_ask_again_until_the_cooldown_ends()
    {
        await using var c = await TestClient.Start();
        var now = DateTimeOffset.Parse("2026-12-07T16:00:00Z");
        c.Rt.HttpsClock = () => now;
        c.Rt.HttpsFallbackAskCooldown = TimeSpan.FromMinutes(10);
        var e = c.Rt.Servers.Add("https://203.0.113.9:28443/match", "Pub");
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstOutcomeProbe = TlsFailsHttpsAnswersHttp("http://203.0.113.9:28090/match");
        await c.Rt.RefreshAutoHttpsAsync();
        Assert.NotNull(c.Rt.HttpsFallbackAsk);
        var r = await c.Post($"api/op/servers/{e.Id}/https-fallback", new { anyway = "false" });
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal("https://203.0.113.9:28443/match", r["matchUrl"]!.GetValue<string>());
        Assert.Null(c.Rt.HttpsFallbackAsk);
        await c.Rt.RefreshAutoHttpsAsync();
        Assert.Null(c.Rt.HttpsFallbackAsk);
        Assert.Equal("https://203.0.113.9:28443/match", c.Rt.Servers.Get(e.Id).MatchUrl);

        now = now.AddMinutes(11);
        await c.Rt.RefreshAutoHttpsAsync();
        Assert.NotNull(c.Rt.HttpsFallbackAsk);
        Assert.Equal(e.Id, c.Rt.HttpsFallbackAsk!.Id);
    }

    [Fact]
    public async Task Manual_https_never_asks_and_never_falls_back()
    {
        await using var c = await TestClient.Start();
        var e = c.Rt.Servers.Add("https://203.0.113.9:28443/match", "Pub", httpsMode: HttpsFirst.ModeHttps);
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = Answers("http://203.0.113.9:28090/match");
        Assert.Null(await c.Rt.RefreshAutoHttpsAsync());
        Assert.Equal("https://203.0.113.9:28443/match", c.Rt.Servers.Get(e.Id).MatchUrl);
        Assert.Null(c.Rt.HttpsFallbackAsk);
    }

    [Fact]
    public void Ui_offers_connect_anyway_and_not_now_and_names_no_address()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("https-fallback-ask", js);
        Assert.Contains("/api/op/servers/", js);
        Assert.Contains("https-fallback", js);
        Assert.Contains("Connect anyway", js);
        Assert.Contains("Not now", js);
        Assert.DoesNotContain("198.51.100.11", js);
        Assert.DoesNotContain("203.0.113.9", js);
    }
}
