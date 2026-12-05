using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] My card two-column layout (Friends left, Customization right) and a readable Gauge UI picker.</summary>
public class CardPageUiTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void My_card_is_one_full_width_player_settings_editor()
    {
        // [2026-11-22] Profile, Friends and Teams and Recent results are gone (Friends and Match history have their own
        // nav entries); Player settings is the full-width focus. The player list switch and old Triad move into its tabs.
        var html = Asset("card.html");
        var css = Asset("cardedit.css");
        Assert.DoesNotContain("href=\"/friends\">Friends and Teams", html);
        Assert.DoesNotContain("id=\"friends-host\"", html);
        Assert.DoesNotContain("class=\"cardcols\"", html);
        Assert.DoesNotContain("id=\"recent\"", html);
        Assert.Contains("id=\"plcard-host\"", html);
        Assert.Contains("id=\"triad-host\"", html);
        Assert.Contains("id=\"editor\"", html);
        Assert.Contains("body[data-page=card] #editor{width:100%", css);
        Assert.Contains("body[data-page=card] main{max-width:min(1760px,100%)}", css);
        var js = Asset("social.js");
        Assert.Contains("page === \"card\"", js);
        Assert.Contains("location.replace(\"/friends\"", js);
        Assert.Contains("$(\"#plcard-host\")", Asset("parity.js"));
        var ce = Asset("cardedit.js");
        Assert.Contains("document.getElementById(\"plcard-host\")", ce);
        Assert.Contains("\"Region\", \"Profile\", \"Connection\", \"Triad\"", ce);
    }

    [Fact]
    public void Gauge_picker_uses_wide_previews_and_keeps_the_footer_on_screen()
    {
        var js = Asset("cardedit.js");
        var css = Asset("cardedit.css");
        Assert.Contains("previewCol = (prefix, px)", js);
        Assert.Contains("previewCol(\"gauges\", 340)", js);
        Assert.Contains("livePic:", js);
        Assert.Contains("oe-dlg-wide", js);
        Assert.Contains("oe-liveprev", js);
        Assert.Contains(".oe-dlg.oe-dlg-wide{width:min(1280px,calc(100vw - 32px))}", css);
        Assert.Contains(".oe-dlg>.oe-dlgb{padding:0 24px;overflow:auto;flex:1 1 auto;min-height:0}", css);
        Assert.Contains(".oe-dlg>.oe-dlgf{", css);
        Assert.Contains("flex-shrink:0", css);
        Assert.Contains("gauges/${id}.webp", js);
        Assert.Contains("${prefix}/${idOf(r)}.webp", js);
    }

    [Fact]
    public void Card_editor_uses_the_vs_mobile_customize_and_player_settings_layout()
    {
        var js = Asset("cardedit.js");
        var css = Asset("cardedit.css");
        Assert.Contains("label: \"Customize\"", js);
        Assert.Contains("label: \"Player settings\"", js);
        Assert.DoesNotContain("HEADING", js);
        Assert.DoesNotContain("CONTENT", js);
        Assert.DoesNotContain("HEADING", Asset("card.html"));
        Assert.DoesNotContain("HEADING", Asset("cardplay.js"));
        Assert.Contains("asList: true", js);
        Assert.Contains("previewCol(\"gauges\", 340)", js);
        Assert.Contains("window.exvs2OpenTeams", js);
        Assert.DoesNotContain("openTeamsTab: () => { tab = 8; redraw(); }", js);
        Assert.Contains("oe-decide", css);
        Assert.Contains("--oe-decide:#0a3040", css);
        Assert.Contains("--input", Asset("app.css"));
    }
}
