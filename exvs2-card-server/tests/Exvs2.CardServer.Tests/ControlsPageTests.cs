using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Items 14 and 35 (2026-11-19): the simpler Controls page keeps every feature; browser test input hint and names.</summary>
public class ControlsPageTests
{
    static string Text(string f) => System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(f)!);

    [Fact]
    public void Top_bar_has_cab_enabled_xinput_and_folds_the_rest()
    {
        var html = Text("binds.html");
        foreach (var id in new[] { "cab", "secenabled", "xinput", "sharekeys", "sharekeyshint", "gamepadplay", "gamepadplaywrap", "gamepadplayhint", "cabkind", "kbmode", "padoff", "testtoggle", "alsosnow", "support", "srvpads", "srvrefresh", "padconflicts", "sections", "tkey", "tpads", "padhint", "reset", "undo", "previewbtn", "preview", "pvnotes" })
            Assert.Contains($"id=\"{id}\"", html);
        Assert.Contains("<details id=\"advanced\"", html);
        Assert.Contains("Advanced / help", html);
        Assert.Matches("<details class=\"card fold\" id=\"srvcard\">(?![^<]*open)", html);   // pads table collapsed by default
        Assert.Contains("Press any button on each controller to show it here.", html);
        Assert.Contains("class=\"row end sticky\"", html);
    }

    [Fact]
    public void Bind_list_keeps_every_action_feature_with_chips_and_folds()
    {
        var js = Text("binds.js");
        foreach (var s in new[] { "COMBOS = [\"AB\", \"BC\", \"AC\", \"ABC\"]", "\"Start\", \"Coin\", \"Card\", \"Test\", \"Service\", \"Kill\"", "class: \"chip\"",
            "startCapture(s, a, false", "startCapture(s, a, true", "setBind(s, a, \"\")", "Type it instead", "class: \"fold device\"", "Use this pad (sets device name, number and mode)",
            "Button numbering for Bind", "Other keys in [", "Show axes", "usePad(s, k, api)", "shared between sections", "pads found" })
            Assert.Contains(s, js);
    }

    [Fact]
    public void Browser_test_input_names_pads_by_vid_pid_and_lists_pads_waiting_for_a_press()
    {
        var js = Text("binds.js");
        Assert.Contains("x.vidPid === vp", js);
        Assert.Contains("Press a button to test", js);
        Assert.Contains("$(\"#padhint\").hidden = list.length > 0 && list.length >= known;", js);
    }

    [Fact]
    public void Pad_vid_pid_is_formatted_like_browser_ids()
    {
        var p = new Exvs2.CardServer.Local.Input.PadDevice("d0", "Razer Panthera PS4", "directinput", 0, 14, 4, true, Vid: 0x1532, Pid: 0x0401);
        Assert.Equal("1532-0401", p.VidPid);
        Assert.Null(new Exvs2.CardServer.Local.Input.PadDevice("x0", "Pad", "xinput", 0, 10, 6, true).VidPid);
    }

    [Fact]
    public void Shared_keyboard_keys_option_is_on_the_page_and_preview_notes_are_styled()
    {
        var html = Text("binds.html");
        Assert.Contains("Allow one key for several buttons", html);
        Assert.Contains("class=\"pvnotes\"", html);
        var js = Text("binds.js");
        Assert.Contains("/api/op/binds/shared-keys", js);
        Assert.Contains("allowSharedKeyboardKeys", js);
        Assert.Contains("noteKinds", js);
        Assert.Contains("noteKind", js);
        var css = Text("binds.css");
        Assert.Contains(".pvnotes li.info", css);
        Assert.Contains(".pvnotes li.warn", css);
        Assert.Contains("var(--info-bg)", css);
        Assert.Contains("var(--warn-bg)", css);
    }

    [Fact]
    public void Gamepad_play_and_disabled_mode_warning_are_on_the_page()
    {
        var html = Text("binds.html");
        Assert.Contains("Gamepad play", html);
        Assert.Contains("id=\"kbmode\"", html);
        Assert.Contains("id=\"cabkind\"", html);
        var js = Text("binds.js");
        Assert.Contains("fixDisabledControllers", js);
        Assert.Contains("This can stop the keyboard working", js);
        Assert.Contains("previewKind === \"games\"", js);
        Assert.Contains("/api/op/games/apply", js);
        Assert.Contains("will be keyboard only", js);
        Assert.DoesNotContain("set(\"deviceName\", \"Keyboard only\"", js);
        Assert.Contains("folder.keyboardOnly", js);
        Assert.Contains("Gamepad play", Text("cabs.html"));
        Assert.Contains("Gamepad play</th>", Text("cabs.html"));
        var pj = Text("parity.js");
        Assert.Contains("emptyRow(9,", pj);   // With Play, No LM, and the rest of the cab table
        Assert.Contains("previewPad", pj);
        Assert.Contains("useGamePad", pj);
        Assert.Contains("showPreview", Text("app.js"));
        Assert.Contains("e.useGamePad = padPlay.checked", Text("app.js"));
    }

}
