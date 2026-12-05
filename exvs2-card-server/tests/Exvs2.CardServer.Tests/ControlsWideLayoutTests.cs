using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-23] Controls and Setup > Controller use the window on wide / ultrawide displays,
/// with the bind table and Test input side by side, and stay readable at 1280px and on a phone.
/// </summary>
public class ControlsWideLayoutTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Setup_controller_and_Controls_use_a_wide_cap()
    {
        var css = Asset("app.css");
        Assert.Contains("body[data-page=binds] main{max-width:min(96vw,2400px)", css);
        Assert.Contains("body[data-page=setup]:has([data-step=controller]:not([hidden])) main{max-width:min(96vw,2400px);width:100%}", css);
        Assert.DoesNotContain("body[data-page=binds] main{max-width:min(2194px,100%)", css);
    }

    [Fact]
    public void Wide_screens_lay_out_binds_and_test_input_in_two_or_three_columns()
    {
        var binds = Asset("binds.css");
        var app = Asset("app.css");
        Assert.Contains("@media (min-width:1280px)", binds);
        Assert.Contains("grid-template-columns:minmax(200px,260px) minmax(0,1fr)", binds);
        Assert.Contains(".bindlayout.withtest{grid-template-columns:minmax(0,1fr) minmax(300px,380px)}", binds);
        Assert.Contains("@media (min-width:1920px)", binds);
        Assert.Contains("minmax(480px,720px)", binds);
        Assert.Contains("@media (min-width:2560px)", binds);
        Assert.Contains("minmax(560px,880px)", binds);
        Assert.Contains("@media (max-width:1279px)", binds);
        Assert.Contains(".bindlayout.withtest{grid-template-columns:minmax(0,1fr)}", binds);
        Assert.Contains("@media (min-width:1920px)", app);
        Assert.Contains("body[data-page=setup] .wizbinds{display:grid;grid-template-columns:minmax(260px,340px) minmax(0,1fr) minmax(480px,720px)", app);
        Assert.Contains("@media (max-width:820px){.bindlayout.withtest{grid-template-columns:minmax(0,1fr)}}", binds);
    }

    [Fact]
    public void Visualizer_grows_on_wide_screens_and_six_looks_do_not_cap_its_width()
    {
        var cv = Asset("ctlviz.css");
        Assert.Contains(".cv-svg{display:block;width:100%;max-width:520px", cv);
        Assert.Contains("@media (min-width:1280px){.cv-svg{max-width:640px}}", cv);
        Assert.Contains("@media (min-width:1920px){.cv-svg{max-width:760px}}", cv);
        Assert.Contains("@media (min-width:2560px){.cv-svg{max-width:900px}}", cv);
        var skins = Asset("skins.css");
        foreach (var skin in new[] { "vsm", "fed", "zeon", "hud", "frame", "neo" })
        {
            Assert.Contains($"data-skin={skin}", skins);
            Assert.DoesNotContain($":root[data-skin={skin}] .cv-svg", skins);
            Assert.DoesNotContain($":root[data-skin={skin}] main{{max-width:", skins.Replace(" ", ""));
        }
    }

    [Fact]
    public void Controls_header_is_a_controller_picker_with_quiet_switches()
    {
        foreach (var page in new[] { "binds.html", "setup.html" })
        {
            var html = Asset(page);
            Assert.Contains("id=\"padchoices\" class=\"padchoices\" role=\"listbox\"", html);
            foreach (var id in new[] { "cab", "padpick", "secenabled", "xinput", "testtoggle", "cabstate", "padpickfor", "padlive" }) Assert.Contains($"id=\"{id}\"", html);
            Assert.Contains("<label class=\"switch\"", html);
            Assert.DoesNotContain("<label class=\"grow\">Pad for", html);
            Assert.DoesNotContain("<span id=\"cabstate\" class=\"pill\"></span>", html);   // no "Closed" pill
        }
        var b = Asset("binds.html");
        Assert.Contains("<div hidden><label>Cab<select id=\"cab\"></select></label>", b);   // the Cabs list picks the cab
        Assert.Contains("id=\"testclose\" title=\"Close test input\" aria-label=\"Close test input\" hidden", b);
        var js = Asset("binds.js");
        Assert.Contains("function drawPadChoices(sel)", js);
        Assert.Contains("sel.value = o.value; pickPad(o.value);", js);
        Assert.Contains("$(\"#cabstate\").hidden = !folder.running;", js);
        var css = Asset("binds.css");
        Assert.Contains(".padchoice.on{", css);
        Assert.Contains("label.switch input:checked+.knob", css);
    }
}
