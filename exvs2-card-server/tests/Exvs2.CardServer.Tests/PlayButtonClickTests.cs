namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-24] The Client window's Play button needed a second click: activating the unfocused window rebuilt the
/// cab rows mid-press (Click never fired), and a stale status refresh could overwrite Starting… before PlayState flipped.
/// </summary>
public class PlayButtonClickTests
{
    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        return d!.FullName;
    }
    private static string Src(params string[] p) => File.ReadAllText(Path.Combine(new[] { Root(), "src" }.Concat(p).ToArray()));
    private static string Asset(string name) => File.ReadAllText(Path.Combine(Root(), "src", "Exvs2.CardServer", "Web", "wwwroot", name));

    [Fact]
    public void Home_Play_is_the_header_Play_and_leaves_an_in_flight_press_alone()
    {
        // [2026-12-01] the Client window is gone; Home's big Play presses the header Play (same press / busy / confirm rules)
        var js = Asset("home.js");
        Assert.Contains("$(\"#h-play\").addEventListener(\"click\", () => { const b = $(\"#play\"); if (b) b.click();", js);
        Assert.Contains("if (!(hdr && hdr.dataset.busy)) {", js);
        Assert.Contains("} else { setText(play, hdr.textContent); play.disabled = hdr.disabled; }", js);
        Assert.Contains("setText(play, d.play === \"starting\" ? \"Starting…\"", js);
    }

    [Fact]
    public void Home_cab_rows_are_updated_in_place_when_the_folder_list_is_unchanged()
    {
        var js = Asset("home.js");
        Assert.Contains("if (body.dataset.ids !== ids) {", js);
        Assert.Contains("for (const c of list) updateRow(rows.get(c.id), c);", js);
        Assert.Contains("if (document.activeElement !== r.pick) {", js);
        // per-cab Play: one press at a time, no double start
        Assert.Contains("if (!r || cabBusy.has(id)) return;", js);
        Assert.Contains("if (!cabBusy.has(c.id)) {", js);
    }

    [Fact]
    public void Web_Play_button_starts_on_pointerdown_and_status_polls_leave_an_in_flight_press_alone()
    {
        var js = Asset("app.js");
        var css = Asset("app.css");
        Assert.Contains("btn.addEventListener(\"pointerdown\"", js);
        Assert.Contains("if (btn.dataset.busy) return;", js);
        Assert.Contains("btn.dataset.busy = \"1\"", js);
        Assert.Contains("setText(btn, \"Starting…\")", js);
        Assert.Contains("setText(btn, \"Stopping…\")", js);
        Assert.Contains("if (fromPointer) { fromPointer = false; return; }", js);
        var update = js[js.IndexOf("function updatePlayButton(s)", StringComparison.Ordinal)..js.IndexOf("const PICKER_HINT", StringComparison.Ordinal)];
        Assert.Contains("if (b.dataset.busy) return;", update);
        Assert.Contains("setText(b, label)", update);
        Assert.DoesNotContain("b.textContent =", update);
        Assert.Contains("button.play:active,button.play[data-busy],button.play:disabled{filter:brightness(.88)}", css);
    }
}
