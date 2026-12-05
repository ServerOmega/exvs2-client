using System.Net;
using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-01 web-UI-only Client] The desktop window is gone: Home (/home + /api/op/client/*) shows what it showed, the
/// built-in web view window is the Client's main window (no top bar; Back / Reload / Open in browser in the sidebar),
/// and every page of this web UI, Current room included, stays in that window.
/// </summary>
public class ClientShellTests
{
    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
    static string Src(params string[] p) => File.ReadAllText(Path.Combine(new[] { Root(), "src" }.Concat(p).ToArray()));
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/home", "/home")]
    [InlineData("/cabs?cab=ab%20c#seats", "/cabs?cab=ab%20c#seats")]
    [InlineData("/room", "/room")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("home", null)]
    [InlineData("//evil.example/x", null)]
    [InlineData("/\\evil.example", null)]
    [InlineData("https://evil.example/", null)]
    [InlineData("/a\\b", null)]
    [InlineData("/a\r\nSet-Cookie: x=1", null)]
    public void Only_paths_on_this_web_UI_are_accepted(string? input, string? expected) => Assert.Equal(expected, ClientShell.SafeLocalPath(input));

    [Fact]
    public void Overlong_paths_are_refused() => Assert.Null(ClientShell.SafeLocalPath("/" + new string('a', 2048)));

    [Fact]
    public async Task Home_data_shell_cookie_lm_ip_and_close_to_tray()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { completeSetup = true, name = "Test Client" });

        var home = await c.Get("api/op/client/home");
        Assert.Equal("Test Client", home["name"]!.GetValue<string>());
        Assert.NotNull(home["versions"]!["client"]);
        Assert.True(home["cardServer"]!["running"]!.GetValue<bool>());
        Assert.False(string.IsNullOrEmpty(home["lm"]!["state"]!.GetValue<string>()));     // enums as words, not numbers
        Assert.False(string.IsNullOrEmpty(home["matchmaking"]!["state"]!.GetValue<string>()));
        Assert.NotNull(home["cabs"]!.AsArray());
        Assert.True(home["options"]!["closeToTray"]!.GetValue<bool>());

        // the page itself
        var page = await c.Http.GetAsync("home");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("data-page=\"home\"", await page.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("home.js")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("home.css")).StatusCode);

        // the built-in window's first navigation: cookie + redirect to a local path only
        var r = await c.Http.GetAsync("client/shell?to=" + Uri.EscapeDataString("/cabs?cab=x"));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/cabs?cab=x", r.Headers.Location!.OriginalString);
        var cookie = string.Join(";", r.Headers.GetValues("Set-Cookie"));
        Assert.Contains(ClientShell.ShellCookie + "=1", cookie);
        Assert.Contains("samesite=strict", cookie.ToLowerInvariant());
        foreach (var bad in new[] { "//evil.example/", "https://evil.example/", "" })
        {
            var x = await c.Http.GetAsync("client/shell?to=" + Uri.EscapeDataString(bad));
            Assert.Equal("/home", x.Headers.Location!.OriginalString);
        }

        // LM IP…: Auto, a listed address, or a valid custom IPv4; same-origin only
        var ip = await c.Get("api/op/client/lm-ip");
        Assert.Contains(ip["choices"]!.AsArray(), ch => ch!["value"]!.GetValue<string>() == "auto");
        var badIp = await c.PostRaw("api/op/client/lm-ip", new { value = "not-an-ip" });
        Assert.Equal(HttpStatusCode.BadRequest, badIp.StatusCode);
        Assert.Contains("valid address, like 192.168.1.69", await badIp.Content.ReadAsStringAsync());
        c.Http.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostRaw("api/op/client/lm-ip", new { value = "auto" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostRaw("api/op/client/open-browser", new { path = "/" })).StatusCode);
        c.Http.DefaultRequestHeaders.Remove("Origin");
        await c.Post("api/op/client/lm-ip", new { value = "auto" });
        Assert.Equal("auto", ClientSettings.Load(c.Data).Lm.LanIp);

        // closing the window: tray (default) or quit, saved like the other Settings
        Assert.True(new ClientSettings().CloseToTray);
        await c.Post("api/op/settings", new { closeToTray = false });
        Assert.False(ClientSettings.Load(c.Data).CloseToTray);
        Assert.False((await c.Get("api/op/settings"))["closeToTray"]!.GetValue<bool>());
        Assert.False((await c.Get("api/op/client/home"))["options"]!["closeToTray"]!.GetValue<bool>());

        // without the X-Requested-With header (another site's form) nothing here answers
        using var raw = new HttpClient { BaseAddress = c.Http.BaseAddress };
        Assert.Equal(HttpStatusCode.Forbidden, (await raw.PostAsync("api/op/client/lm-ip", new StringContent("{\"value\":\"auto\"}", Encoding.UTF8, "application/json"))).StatusCode);
    }

    [Fact]
    public void Home_endpoints_are_this_PC_operator_only()
    {
        var src = Src("Exvs2.CardServer", "Web", "ClientShell.cs");
        Assert.Contains("if (!sec.Operator(h)) throw new ApiException(403, \"operator_only\"", src);
        Assert.Contains("if (!WebSecurity.Loopback(h)) throw new ApiException(403, \"this_pc_only\"", src);
        Assert.Contains("if (!WebSecurity.Loopback(h)) return Results.Redirect(dest);", src);   // no cookie for another device
        Assert.Contains("ClientShell.Map(app, rt);", Src("Exvs2.CardServer", "Web", "ClientWeb.cs"));
        var js = Asset("home.js");
        Assert.Contains("const localOp = !!(status?.operatorAccess && status.local);", js);
        Assert.DoesNotContain("innerHTML", js);
    }

    [Fact]
    public void The_built_in_window_has_no_top_bar_and_keeps_every_local_page_inside()
    {
        var win = Src("Exvs2.Client", "WebWindow.cs");
        Assert.Contains("Content = _view;", win);
        Assert.DoesNotContain("new Button", win);
        Assert.Contains("\"/client/shell?to=\"", win);
        var rt = Src("Exvs2.CardServer", "Web", "ClientRuntime.cs");
        var open = rt[rt.IndexOf("public void OpenWeb(string path = \"\")", StringComparison.Ordinal)..];
        open = open[..open.IndexOf("\n    }", StringComparison.Ordinal)];
        Assert.True(open.IndexOf("if (UseWebWindow && WebWindow!(path)) return;", StringComparison.Ordinal) < open.IndexOf("IsRoomPath(path)", StringComparison.Ordinal),
            "Current room opens in the built-in window when it is in use");
        var app = Asset("app.js");
        Assert.Contains("const SHELL = !EMBED && /(?:^|;\\s*)exvs2-shell=1(?:;|$)/.test(document.cookie)", app);
        Assert.Contains("function renderShellBar() {\n  if (!SHELL) return;", app.Replace("\r\n", "\n"));
        Assert.Contains("Back (Alt+Left)", app);
        Assert.Contains("Reload (F5)", app);
        Assert.Contains("[\"/home\", \"Home\", true, \"home\"]", app);
    }

    [Fact]
    public void Tray_has_open_open_in_browser_and_quit_and_closing_follows_the_setting()
    {
        var app = Src("Exvs2.Client", "App.cs");
        Assert.Contains("\"Open EXVS2 Client\"", app);
        Assert.Contains("\"Open in browser\"", app);
        Assert.Contains("\"Quit EXVS2 Client\"", app);
        Assert.DoesNotContain("new MainWindow(", app);
        Assert.False(File.Exists(Path.Combine(Root(), "src", "Exvs2.Client", "MainWindow.cs")));
        var win = Src("Exvs2.Client", "WebWindow.cs");
        Assert.Contains("CloseToTray", win);
        var en = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
        foreach (var t in new[] { "Closing the Client's window keeps it running in the tray", "Back (Alt+Left)", "Reload (F5)", "Open in browser", "When the Client starts" })
            Assert.Contains(t, en.Values);
    }
}
