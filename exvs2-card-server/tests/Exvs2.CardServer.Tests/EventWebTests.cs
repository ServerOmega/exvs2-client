using System.Net.Http.Headers;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;

namespace Exvs2.CardServer.Tests;

public sealed class EventWebTests
{
    [Fact]
    public async Task Event_page_saves_and_applies_without_a_restart()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        // [2026-11-22] Event mode is inline in Settings; the old page redirects there.
        var page = await c.Http.GetAsync("settings/event");
        Assert.True(page.IsSuccessStatusCode);
        Assert.Contains("id=\"evsave\"", await page.Content.ReadAsStringAsync());
        Assert.True((await c.Http.GetAsync("event.js")).IsSuccessStatusCode);

        var st = await c.Get("api/op/event");
        Assert.True(st["enabled"]!.GetValue<bool>());
        Assert.Equal("fixed", st["mode"]!.GetValue<string>());
        Assert.Equal("oneOnOneAllCost", st["fixedRule"]!.GetValue<string>());
        Assert.Equal(7, st["rules"]!.AsArray().Count);

        using var game = new HttpClient { BaseAddress = new Uri(c.Rt.WebUrl + "/") };
        async Task<Response.Types.LoadGameData> Gd()
        {
            using var content = new ByteArrayContent(new FakeCab().R(MethodType.MthdLoadGameData).ToByteArray());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
            using var r = await game.PostAsync("", content);
            return Response.Parser.ParseFrom(await r.Content.ReadAsByteArrayAsync()).LoadGameData;
        }
        Assert.Equal(10u, (await Gd()).FesSetting.RuleType);

        var saved = await c.Post("api/op/event", new { enabled = true, mode = "fixed", fixedRule = "oneOnOneAllCost", timerSeconds = 180 });
        Assert.Equal("fixed", saved["mode"]!.GetValue<string>());
        var gd = await Gd();
        Assert.Equal(10u, gd.FesSetting.RuleType);
        Assert.Equal(180u, gd.FesSetting.Timer);
        Assert.Contains("\"event\"", File.ReadAllText(c.Rt.Config.Path!));

        await c.Post("api/op/event", new { enabled = false });
        Assert.Null((await Gd()).FesSetting);
        Assert.Equal(400, (int)(await c.PostRaw("api/op/event", new { fixedRule = "nope" })).StatusCode);
        Assert.Contains(c.Rt.Log.Since(0), l => l.Source == "event" && l.Text.Contains("off"));
    }
}
