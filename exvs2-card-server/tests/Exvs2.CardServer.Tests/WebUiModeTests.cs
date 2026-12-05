using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-01 EXV-114] Built-in web UI window: the webUiMode setting, its API, and the Settings control.</summary>
public class WebUiModeTests
{
    [Theory]
    [InlineData(null, "window")]
    [InlineData("", "window")]
    [InlineData("window", "window")]
    [InlineData("browser", "browser")]
    [InlineData(" Browser ", "browser")]
    [InlineData("electron", "window")]
    public void Mode_is_window_unless_browser(string? input, string expected)
    {
        Assert.Equal(expected, ClientSettings.NormalizeWebUiMode(input));
        Assert.Equal(expected, new ClientSettings { WebUiMode = input! }.WebUiMode);
    }

    [Fact]
    public void Default_is_window_and_it_round_trips_through_client_json()
    {
        Assert.Equal("window", new ClientSettings().WebUiMode);
        var json = JsonSerializer.Serialize(new ClientSettings { WebUiMode = "browser" }, ClientSettings.Json);
        Assert.Contains("\"webUiMode\": \"browser\"", json);
        Assert.Equal("browser", JsonSerializer.Deserialize<ClientSettings>(json, ClientSettings.Json)!.WebUiMode);
        Assert.Equal("window", JsonSerializer.Deserialize<ClientSettings>("{\"webUiMode\":\"weird\"}", ClientSettings.Json)!.WebUiMode);
    }

    [Fact]
    public async Task Settings_api_saves_the_mode_rejects_others_and_headless_has_no_window()
    {
        await using var c = await TestClient.Start();
        var s = await c.Http.GetStringAsync("api/op/settings");
        Assert.Contains("\"webUiMode\":\"window\"", s);
        Assert.Contains("\"webWindow\":false", s);   // headless: no built-in window, the browser is used
        Assert.False(c.Rt.WebWindowAvailable);
        await c.Post("api/op/settings", new { webUiMode = "browser" });
        Assert.Equal("browser", ClientSettings.Load(c.Data).WebUiMode);
        var bad = await c.PostRaw("api/op/settings", new { webUiMode = "chromium" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("browser", ClientSettings.Load(c.Data).WebUiMode);
    }

    [Fact]
    public void Settings_page_has_the_picker_wired_in_app_js()
    {
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("settings.html")!);
        Assert.Contains("<select id=\"webuimode\"><option value=\"window\">", html);
        Assert.Contains("<option value=\"browser\">", html);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("webUiMode: $(\"#webuimode\")", js);
        Assert.Contains("s.webWindow === false", js);
    }
}
