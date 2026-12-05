using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-02] Client UI batch: card editor face-lift, Default Home button row, LM preview pop-up, sidebar.</summary>
public class CardEditorFaceliftTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Card_editor_has_a_card_header_and_a_grouped_menu_with_current_values()
    {
        var html = Asset("card.html");
        var js = Asset("cardedit.js");
        var css = Asset("cardedit.css");
        foreach (var id in new[] { "cardemblem", "cardlevel", "cardfacts" }) Assert.Contains($"id=\"{id}\"", html);
        // header facts sit between the name / actions and the editor, which still comes last
        Assert.True(html.IndexOf("id=\"cardout\"", StringComparison.Ordinal) < html.IndexOf("id=\"cardfacts\"", StringComparison.Ordinal));
        Assert.True(html.IndexOf("id=\"cardfacts\"", StringComparison.Ordinal) < html.IndexOf("id=\"editor\"", StringComparison.Ordinal));
        Assert.Contains("class: \"oe-side\"", js);
        Assert.Contains("oe-sitem-v", js);          // each page shows what it's set to now
        Assert.Contains("const HELP = {", js);       // one plain line per page for new players
        Assert.Contains("const drawHeader = () =>", js);
        Assert.Contains("Only you can change this card.", js);
        Assert.DoesNotContain("oe-tabbar", js);      // the old scrolling tab strip is gone
        Assert.Contains("body[data-page=card] #editor .oe-layout{display:grid", css);
        Assert.Contains("@media (max-width:899px)", css);
        // flat: no tilt or shine in the new block
        var block = css[css.IndexOf("[2026-12-02 face-lift]", StringComparison.Ordinal)..];
        Assert.DoesNotContain("skew", block);
        Assert.DoesNotContain("clip-path", block);
    }

    [Fact]
    public void Default_home_play_is_one_of_the_button_row_and_the_header_play_keeps_its_tab()
    {
        var css = Asset("skins.css");
        Assert.Contains(":root[data-skin=vsm] main button.play{clip-path:none;padding:8px 14px;box-shadow:none}", css);
        Assert.Contains(":root[data-skin=vsm] main button.play::after{content:none}", css);
        Assert.Contains(":root[data-skin=vsm] .play{clip-path:polygon(", css);   // header Play unchanged
        Assert.DoesNotContain(":root[data-skin=zeon] main button.play", css);
        Assert.DoesNotContain(":root[data-skin=frame] main button.play", css);
    }

    [Fact]
    public void Lm_preview_is_a_centered_pop_up_with_both_buttons_inside()
    {
        var html = Asset("settings.html");
        var js = Asset("app.js");
        var css = Asset("app.css");
        var start = html.IndexOf("id=\"lmpreview\"", StringComparison.Ordinal);
        var end = html.IndexOf("<div class=\"row end\" id=\"saverow\"", StringComparison.Ordinal);
        var box = html[start..end];
        Assert.Contains("role=\"dialog\"", box);
        Assert.Contains("aria-modal=\"true\"", box);
        Assert.Contains("id=\"lmpvcancel\"", box);
        Assert.Contains("id=\"lmpvconfirm\"", box);
        Assert.DoesNotContain("row end", box);       // settings-tabs.js must never mistake it for the Save row
        Assert.Contains("#lmpreview.lmpv-back{position:fixed;inset:0", css);
        Assert.Contains("place-items:center", css);
        Assert.Contains("document.body.append(box)", js);
        Assert.Contains("$(\"#lmpvconfirm\")?.addEventListener(\"click\"", js);
        Assert.Contains("e.key === \"Escape\"", js);
        // the page's own Save button is no longer relabelled "Stop the LM and save"
        Assert.DoesNotContain("$(\"#save\").textContent = pv.stopThenSave", js);
    }

    [Fact]
    public void Sidebar_account_is_centered_and_window_buttons_have_no_box()
    {
        var js = Asset("app.js");
        var css = Asset("app.css");
        Assert.Contains("class: \"shellbar\",", js);
        Assert.DoesNotContain("class: \"shellbar side-foot\"", js);
        Assert.Contains(".shellbar{flex:none;margin:auto 8px 0;padding:10px 6px 4px;border:0;background:none", css);
        Assert.Contains(".side-account{flex:none;margin:auto 8px 0;padding:12px 10px 14px;", css);
        Assert.Contains("align-items:center;gap:10px;text-align:center}", css);
        var name = js.IndexOf("class: \"side-account-name\"", StringComparison.Ordinal);
        var outBtn = js.IndexOf("id: \"side-out\"", StringComparison.Ordinal);
        Assert.True(name > 0 && outBtn > name);   // name on top, Sign out under it
    }
}
