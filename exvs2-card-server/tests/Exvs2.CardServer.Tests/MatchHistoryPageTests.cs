using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-20] Match history is its own sidebar page; combat stats and the post-match summary live there.</summary>
public class MatchHistoryPageTests
{
    [Fact]
    public void Page_and_sidebar_are_wired_and_my_card_links_here()
    {
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("history.html")!);
        Assert.Contains("id=\"histcard\"", html);
        Assert.Contains("/history.js", html);
        Assert.Contains("/cardplay.js", html);
        Assert.Contains("data-page=\"history\"", html);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("history.js")!);
        Assert.Contains("/api/card/history/cards", js);
        Assert.Contains("/api/card/combat", js);
        Assert.Contains("exvs2FillMatchHistory", js);
        var play = Encoding.UTF8.GetString(ClientWeb.Asset("cardplay.js")!);
        Assert.Contains("window.exvs2FillMatchHistory", play);
        Assert.Contains("exvs2OpenNetSummary", play);
        Assert.Contains("exvs2SuitPics", play);
        Assert.DoesNotContain("ensure(\"battle-history\"", play); // no longer injected on My card
        var card = Encoding.UTF8.GetString(ClientWeb.Asset("card.html")!);
        Assert.Contains("href=\"/history\">Match history", card);
        var app = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("[\"/history\", \"Match history\", false, ", app);
    }

    [Fact]
    public async Task This_pc_lists_every_card_and_opens_one_cards_history_without_signing_in()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("history")).StatusCode);
        // no cards yet: empty list, combat without a card asks to pick
        var empty = await c.Get("api/card/history/cards");
        Assert.Empty(empty["cards"]!.AsArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await c.Http.GetAsync("api/card/combat")).StatusCode);

        var a = await CurrentRoomTests.MakeCard(c, 801, "ALPHA");
        var b = await CurrentRoomTests.MakeCard(c, 802, "BRAVO");
        var list = await c.Get("api/card/history/cards");
        Assert.Equal(2, list["cards"]!.AsArray().Count);
        Assert.Contains(list["cards"]!.AsArray(), x => x!["name"]!.GetValue<string>() == "ALPHA");

        var hist = await c.Get($"api/card/combat?cardId={a.Id}&limit=50");
        Assert.Equal(a.Id, hist["cardId"]!.GetValue<long>());
        Assert.Equal("ALPHA", hist["cardName"]!.GetValue<string>());
        Assert.False(hist["you"]!.GetValue<bool>()); // not signed in as that card
        Assert.NotNull(hist["history"]);
    }
}
