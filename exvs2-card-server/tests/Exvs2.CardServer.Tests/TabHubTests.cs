using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class TabHubTests
{
    [Fact]
    public async Task No_tab_or_stale_tab_falls_back_to_new_page()
    {
        var h = new TabHub();
        Assert.False(await h.FocusExisting(""));
        var t = h.Add("ui");
        Assert.False(await h.FocusExisting("", TimeSpan.FromMilliseconds(10)));
        Assert.Equal(0, h.Count("ui"));
    }

    [Fact]
    public async Task Acknowledged_tab_is_reused_and_receives_cab_route()
    {
        var h = new TabHub(); var t = h.Add("ui");
        var focus = h.FocusExisting("/cabs?cab=test#graphics");
        var msg = await t.Out.Reader.ReadAsync();
        Assert.Contains("event: focus", msg);
        Assert.Contains("/cabs?cab=test#graphics", msg);
        var data = System.Text.Json.JsonDocument.Parse(msg.Split("data: ")[1]);
        Assert.True(h.Ack(data.RootElement.GetProperty("nonce").GetString()!));
        Assert.True(await focus);
        Assert.False(h.Ack(data.RootElement.GetProperty("nonce").GetString()!)); // single use
    }

    [Fact]
    public async Task Room_tabs_are_never_reused_and_new_game_reaches_every_room_tab_only()
    {
        var h = new TabHub(); var a = h.Add("room"); var b = h.Add("room"); var ui = h.Add("ui");
        Assert.Equal(2, h.NewRoom());
        Assert.Contains("event: room", await a.Out.Reader.ReadAsync());
        Assert.Contains("event: room", await b.Out.Reader.ReadAsync());
        Assert.False(ui.Out.Reader.TryRead(out _));
        h.Remove(ui.Id);
        Assert.False(await h.FocusExisting(""));
        Assert.True(ClientRuntime.IsRoomPath("/room"));
        Assert.True(ClientRuntime.IsRoomPath("/room?x=1"));
        Assert.False(ClientRuntime.IsRoomPath("/rooms"));
    }

    [Fact]
    public async Task Clients_own_window_is_never_the_tab_open_in_browser_brings_forward()
    {
        // [2026-12-02] The built-in window's Open in browser found the window itself (used last) and no browser opened.
        var h = new TabHub(); var shell = h.Add("shell");
        Assert.Equal("shell", shell.Kind);
        Assert.Equal(0, h.Count("ui"));
        Assert.False(await h.FocusExisting("/settings", TimeSpan.FromMilliseconds(10)));
        Assert.False(shell.Out.Reader.TryRead(out _));
        Assert.Equal(1, h.Count("shell"));   // not dropped as stale either
        Assert.Equal("ui", h.Add("weird").Kind);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("room ? \"room\" : SHELL ? \"shell\" : \"ui\"", js);
    }

    [Fact]
    public async Task FocusShell_raises_the_clients_own_window_and_does_not_drop_it_if_it_is_slow()
    {
        var h = new TabHub(); var shell = h.Add("shell"); var ui = h.Add("ui");
        var focus = h.FocusShell("/card");
        var msg = await shell.Out.Reader.ReadAsync();
        Assert.Contains("event: focus", msg);
        Assert.Contains("/card", msg);
        var data = System.Text.Json.JsonDocument.Parse(msg.Split("data: ")[1]);
        Assert.True(h.Ack(data.RootElement.GetProperty("nonce").GetString()!));
        Assert.True(await focus);
        Assert.False(ui.Out.Reader.TryRead(out _));
        // A quiet shell tab is kept (the Linux app window may still be starting); FocusExisting still drops a quiet UI tab.
        Assert.False(await h.FocusShell("/x", TimeSpan.FromMilliseconds(10)));
        Assert.Equal(1, h.Count("shell"));
        Assert.False(await h.FocusExisting("", TimeSpan.FromMilliseconds(10)));
        Assert.Equal(0, h.Count("ui"));
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("//example.com")]
    [InlineData("/\\example.com")]
    [InlineData("/bad\npath")]
    public void Only_same_origin_paths_are_sent(string path) => Assert.Equal("", TabHub.SafePath(path));

    [Fact]
    public void Browser_fallbacks_and_setup_link_are_present()
    {
        string A(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
        var js = A("app.js");
        Assert.Contains("new EventSource(\"/api/tabs/events?kind=\"", js);
        Assert.Contains("window.focus()", js);
        Assert.Contains("Notification.permission === \"granted\"", js);
        Assert.Contains("location.reload()", js);
        Assert.Contains("Run setup again", A("settings.html"));
    }

    [Fact]
    public void Home_hides_setup_once_done_and_shows_it_without_game_folders()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "src", "Exvs2.CardServer", "Web", "ClientShell.cs"))) dir = Path.GetDirectoryName(dir);
        var shell = File.ReadAllText(Path.Combine(dir!, "src", "Exvs2.CardServer", "Web", "ClientShell.cs"));
        Assert.Contains("if (!rt.Settings.SetupComplete) return true;", shell);
        Assert.Contains("rt.Games.List().Count == 0", shell);
        Assert.Contains("$(\"#h-setup\").hidden = !d.setupNeeded;", Encoding.UTF8.GetString(ClientWeb.Asset("home.js")!));
    }
}
