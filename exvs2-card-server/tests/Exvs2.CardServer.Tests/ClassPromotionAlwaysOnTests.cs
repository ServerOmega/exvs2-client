using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;

using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-17] Class promotion and demotion is always on: the Settings switch is gone and a saved off value counts as on.</summary>
public class ClassPromotionAlwaysOnTests
{
    [Fact]
    public void Settings_page_has_no_class_promotion_switch_in_any_language()
    {
        var html = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("settings.html")!);
        Assert.DoesNotContain("classprog", html);
        Assert.DoesNotContain("Class promotion and demotion", html);
        Assert.DoesNotContain("classprog", System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!));
        foreach (var lang in new[] { "en", "es", "ja", "ko", "pt", "zh-Hans", "zh-Hant" })
        {
            var t = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("i18n." + lang + ".json")!);
            Assert.DoesNotContain("settings.class_promotion_and_demotion", t);
            Assert.DoesNotContain("settings.off_default_classes_stay_as", t);
        }
    }

    [Fact]
    public async Task Promotion_still_runs_when_old_settings_files_have_it_off()
    {
        await using var c = await TestClient.Start(dir =>
        {
            File.WriteAllText(Path.Combine(dir, "data", "client.json"), "{\"lm\":{\"mode\":\"off\"},\"classProgression\":false}");
        });
        c.Rt.Settings.SetupComplete = true;
        Assert.False(c.Rt.Settings.ClassProgression);   // the old saved value is still there...
        var settings = JsonNode.Parse(await c.Http.GetStringAsync("api/op/settings"))!;
        Assert.True(settings["classProgression"]!.GetValue<bool>());   // ...but the Client reports it on

        // an old cardserver.json that turns it off is ignored too
        c.Rt.Server!.Context.Config.Config.Cards.ClassProgression = false;

        var cab = new FakeCab();
        var card = FakeCard.Make(7717);
        async Task<Response> Send(Request req)
        {
            using var game = new HttpClient { BaseAddress = new Uri(c.Rt.WebUrl + "/") };
            using var content = new ByteArrayContent(req.ToByteArray());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
            content.Headers.Add("X-Nue-Protobuf-Revision", "141");
            using var resp = await game.PostAsync("", content);
            resp.EnsureSuccessStatusCode();
            return Response.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync());
        }
        var pre = await Send(cab.PreLoad(card));
        Assert.Equal(Error.Success, pre.Error);
        var session = pre.PreLoadCard.SessionId;
        uint pilot;
        if (pre.PreLoadCard.IsNewCard)
        {
            var reg = await Send(cab.Register(card, session));
            Assert.Equal(Error.Success, reg.Error);
            pilot = reg.RegisterCard.PilotId;
        }
        else pilot = pre.PreLoadCard.AmId;
        Assert.Equal(Error.Success, (await Send(cab.Load(session, pilot))).Error);

        // 20 solo class wins in one week: express promotion (Pilot -> Valiant)
        var cards = c.Rt.Server!.Context.Cards;
        for (int i = 0; i < 20; i++)
        {
            var cur = cards.FindByPilot(pilot)!;
            var req = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmClass, (ulong)(1_795_000_000 + 600 * i), afterRate: cur.Profile.RateSolo + 1);
            var cm = req.SaveVsmOnResult.Result.ClassMatchResult;
            cm.ClassIdSolo = cur.Profile.ClassIdSolo; cm.BeforeRate = cur.Profile.RateSolo; cm.ObtainedRate = 1;
            Assert.Equal(Error.Success, (await Send(req)).Error);
        }
        var after = cards.FindByPilot(pilot)!;
        Assert.NotNull(cards.ClassProgressOf(after.CardId));
        Assert.Equal(1, ClassProgression.Parse(cards.ClassProgressOf(after.CardId)).Solo.Promotions);
        Assert.Equal(2u, after.Profile.ClassIdSolo);

        // a settings save that asks to turn it off changes nothing
        var post = await c.Http.PostAsync("api/op/settings", new StringContent("{\"classProgression\":false}", System.Text.Encoding.UTF8, "application/json"));
        Assert.True(post.IsSuccessStatusCode);
        settings = JsonNode.Parse(await c.Http.GetStringAsync("api/op/settings"))!;
        Assert.True(settings["classProgression"]!.GetValue<bool>());
    }
}
