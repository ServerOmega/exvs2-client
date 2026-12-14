using System.Text;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13] Cabs facelift: status strip, cab cards, one Add cab menu, tabs across the top, and Cab Settings in
/// four tabs (Play, Controls, Card &amp; Network, Advanced). /games and /settings/games open Cabs.</summary>
public class CabsFaceliftTests
{
    private static string Asset(string name) => Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(name)!);

    [Fact]
    public void Cabs_page_has_the_strip_cards_add_menu_and_more_drawer()
    {
        var html = Asset("cabs.html");
        Assert.Contains("href=\"/cabs.css", html);
        Assert.Contains("class=\"cabstrip\"", html);
        Assert.Contains("id=\"startcabs\">Play all<", html);
        Assert.Contains("aria-label=\"Stop all cabs\"", html);
        Assert.Contains("Play all includes:", html);
        Assert.Contains("id=\"cabrows\" class=\"cabgrid\"", html);
        Assert.Contains("+ Add cab ▾", html);
        Assert.Contains("Add existing folder", html);
        Assert.Contains("Create extra cabs", html);
        Assert.DoesNotContain("<table class=\"tbl cabfolders\">", html);
        var more = html.IndexOf("id=\"cabtabs\"", StringComparison.Ordinal);
        Assert.True(more < html.IndexOf("id=\"cabrows\"", StringComparison.Ordinal), "the tabs sit above the cab cards");   // [2026-12-13] tabs across the top replaced the More rows
        foreach (var t in new[] { "cards", "seatmap", "arrange", "advanced" }) Assert.Contains("data-tab=\"" + t + "\"", html);
        Assert.Contains("data-cabtab=\"advanced\"", html);
        Assert.Contains("id=\"extlm\"", html);
        Assert.Contains("id=\"delay\"", html);
        var css = Asset("cabs.css");
        Assert.Contains("body[data-cabs=one] .multi-only", css);
        Assert.DoesNotContain("perspective", css);
    }

    [Fact]
    public void Cab_cards_have_play_settings_and_a_menu_and_one_cab_hides_the_multi_cab_chrome()
    {
        var js = Asset("parity.js");
        Assert.Contains("class: \"card cabcard\"", js);
        foreach (var t in new[] { "Change card…", "Change seat", "Gamepad play", "Start without LM", "Remove folder" }) Assert.Contains(t, js);
        Assert.Contains("document.body.dataset.cabs = data.cabs.length > 1 ? \"multi\"", js);
        Assert.Contains("\" of \" + data.cabs.length + \" running\"", js);
    }

    [Fact]
    public void Cab_settings_have_four_tabs_with_play_first_and_a_simple_footer()
    {
        var js = Asset("app.js");
        Assert.Contains("[[\"play\", \"Play\", playKids]", js);
        Assert.Contains("[\"net\", \"Card & Network\", netKids]", js);
        Assert.Contains("[\"advanced\", \"Advanced\", advKids]", js);
        Assert.Contains("(nCabs > 1 || netProblem)", js);
        Assert.Contains("Lower feels snappier. 4 is the arcade default.", js);
        Assert.Contains("Changes take effect next time this cab starts.", js);
        Assert.Contains("\"Review and save\"", js);
        Assert.Contains("data.realLm ? group(\"LM display\"", js);
        Assert.Contains("|| \"play\";", js);
    }

    [Theory]
    [InlineData("/games")]
    [InlineData("/settings/games")]
    public async Task Games_page_opens_cabs(string path)
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        using var req = new HttpRequestMessage(HttpMethod.Get, path.TrimStart('/'));
        req.Headers.Accept.ParseAdd("text/html");
        var res = await c.Http.SendAsync(req);
        Assert.Equal(System.Net.HttpStatusCode.Found, res.StatusCode);
        Assert.Equal("/cabs", res.Headers.Location?.OriginalString);
        Assert.DoesNotContain("\"games\"", Asset("settings-tabs.js"));
    }
}
