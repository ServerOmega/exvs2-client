using System.Net;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Items 31 and 32 (2026-11-19): light / dark / system theme; open the web UI when the Client starts.</summary>
public class ThemeAndStartTests
{
    static string Text(string f) => System.Text.Encoding.UTF8.GetString(ClientWeb.Asset(f)!);

    [Fact]
    public void Every_page_loads_the_theme_before_the_stylesheet_and_css_has_all_three_modes()
    {
        foreach (var page in new[] { "index", "servers", "card", "players", "games", "cabs", "replays", "binds", "patches", "updates", "settings", "logs", "setup", "event" })
        {
            var html = Text(page + ".html");
            var t = html.IndexOf("<script src=\"/theme.js", StringComparison.Ordinal);
            Assert.True(t >= 0 && t < html.IndexOf("/app.css", StringComparison.Ordinal), page);
            Assert.DoesNotMatch("src=\"/theme.js[^\"]*\" defer", html);   // must run before first paint
        }
        var css = Text("app.css");
        Assert.Contains(":root[data-theme=dark]", css);
        Assert.Contains("@media (prefers-color-scheme:dark){:root:not([data-theme=light])", css);
        Assert.Contains("--con-bg", css);
        var js = Text("theme.js");
        Assert.Contains("localStorage", js);
        Assert.Contains("removeAttribute(\"data-theme\")", js);   // System = follow the device, live
        Assert.Contains("[\"system\", \"System\"], [\"light\", \"Light\"], [\"dark\", \"Dark\"]", Text("app.js"));
    }

    [Fact]
    public async Task Theme_js_is_served_and_allowed_by_the_csp()
    {
        await using var c = await TestClient.Start();
        var r = await c.Http.GetAsync("theme.js");
        Assert.True(r.IsSuccessStatusCode);
        Assert.Contains("script-src 'self'", string.Join(";", r.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task Open_web_ui_on_start_setting_defaults_on_and_saves()
    {
        Assert.True(new ClientSettings().OpenWebOnStart);
        Assert.True(new ClientSettings().ShowLog);
        await using var c = await TestClient.Start();
        Assert.Contains("\"openWebOnStart\":true", await c.Http.GetStringAsync("api/op/settings"));
        await c.Post("api/op/settings", new { openWebOnStart = false });
        Assert.False(c.Rt.Settings.OpenWebOnStart);
        Assert.False(ClientSettings.Load(c.Data).OpenWebOnStart);
        Assert.Contains("id=\"openweb\"", Text("settings.html"));
    }

    [Fact]
    public async Task Client_bundles_mplus_1p_locally_for_latin_and_japanese()
    {
        var css = Text("app.css");
        Assert.Contains("font-family:\"M PLUS 1p\"", css);
        Assert.Contains("url(\"/fonts/MPLUS1p-Regular.woff2\")", css);
        Assert.Contains("url(\"/fonts/MPLUS1p-Medium.woff2\")", css);
        Assert.Contains("url(\"/fonts/MPLUS1p-Bold.woff2\")", css);
        Assert.DoesNotContain("fonts.googleapis.com", css);
        Assert.DoesNotContain("fonts.gstatic.com", css);
        Assert.NotNull(ClientWeb.Asset("fonts.MPLUS1p-Regular.woff2"));
        Assert.NotNull(ClientWeb.Asset("fonts.MPLUS1p-Medium.woff2"));
        Assert.NotNull(ClientWeb.Asset("fonts.MPLUS1p-Bold.woff2"));
        var ofl = Text("fonts.OFL.txt");
        Assert.Contains("SIL Open Font License", ofl);
        Assert.Contains("M+ Project Authors", ofl);
        await using var c = await TestClient.Start();
        foreach (var file in new[] { "MPLUS1p-Regular.woff2", "MPLUS1p-Medium.woff2", "MPLUS1p-Bold.woff2", "OFL.txt" })
        {
            var r = await c.Http.GetAsync("fonts/" + file);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.True((r.Content.Headers.ContentLength ?? 0) > 100, file);
        }
        var font = await c.Http.GetAsync("fonts/MPLUS1p-Regular.woff2");
        Assert.Equal("font/woff2", font.Content.Headers.ContentType?.MediaType);
        var sneak = await c.Http.GetAsync("fonts/not-a-font.woff2");
        Assert.Equal(HttpStatusCode.NotFound, sneak.StatusCode);
    }
}

