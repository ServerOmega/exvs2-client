using System.Net;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Item 18 (2026-11-19): a Browse… picker that never showed is reported and logged; one picker at a time.</summary>
public class PickerFrontTests
{
    [Fact]
    public async Task A_picker_that_comes_back_cancelled_at_once_says_it_didnt_open_and_is_logged()
    {
        await using var c = await TestClient.Start();
        c.Rt.FolderPicker = _ => Task.FromResult<string?>(null);
        var r = await c.Post("api/op/games/browse", new { });
        Assert.True(r["cancelled"]!.GetValue<bool>());
        Assert.True(r["quick"]!.GetValue<bool>());
        Assert.Equal("The folder picker didn't open. Check behind your browser, or type the path.", r["message"]!.GetValue<string>());
        Assert.Contains(c.Rt.Log.Since(0, 5000), l => l.Level.Equals("warn", StringComparison.OrdinalIgnoreCase) && l.Text.Contains("folder picker returned without a choice"));

        c.Rt.OldServerPicker = (_, _) => Task.FromResult<string?>(null);
        var o = await c.Post("api/op/import/browse", new { kind = "file" });
        Assert.True(o["quick"]!.GetValue<bool>());
        Assert.Contains(c.Rt.Log.Since(0, 5000), l => l.Text.Contains("file picker returned without a choice"));
    }

    [Fact]
    public async Task A_real_cancel_after_a_while_is_not_flagged()
    {
        await using var c = await TestClient.Start();
        c.Rt.FolderPicker = async _ => { await Task.Delay(1200); return null; };
        var r = await c.Post("api/op/games/browse", new { });
        Assert.True(r["cancelled"]!.GetValue<bool>());
        Assert.False(r["quick"]!.GetValue<bool>());
        Assert.Null(r["message"]);
    }

    [Fact]
    public async Task Only_one_picker_at_a_time_a_second_press_says_one_is_already_open()
    {
        await using var c = await TestClient.Start();
        var release = new TaskCompletionSource<string?>();
        c.Rt.FolderPicker = _ => release.Task;
        var first = c.Post("api/op/games/browse", new { });
        await Task.Delay(200);
        var second = await c.Post("api/op/games/browse", new { });
        Assert.True(second["busy"]!.GetValue<bool>());
        Assert.Contains("already open", second["message"]!.GetValue<string>());
        release.SetResult(null);
        Assert.False((await first)["busy"] is not null);
    }

    [Fact]
    public async Task A_picker_that_throws_is_a_clear_error_not_a_hang()
    {
        await using var c = await TestClient.Start();
        c.Rt.FolderPicker = _ => throw new InvalidOperationException("no owner");
        var r = await c.PostRaw("api/op/games/browse", new { });
        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        Assert.Contains("Type the path instead", await r.Content.ReadAsStringAsync());
        // the gate was released: the next press works
        c.Rt.FolderPicker = _ => Task.FromResult<string?>(null);
        Assert.True((await c.Post("api/op/games/browse", new { }))["cancelled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Page_shows_a_where_is_it_hint_while_waiting_and_on_a_quick_cancel()
    {
        await using var c = await TestClient.Start();
        var js = await c.Http.GetStringAsync("app.js");
        Assert.Contains("The folder picker didn't open. Check behind your browser, or type the path.", js);
        Assert.Contains("withPickerHint(call)", js);
        Assert.Contains("tryNativeBrowse(() => api(\"/api/op/games/browse\"", js);
        Assert.Contains("tryNativeBrowse(() => api(\"/api/op/import/browse\"", js);
        Assert.Contains("tryNativeBrowse(() => api(\"/api/op/fs/browse\"", js);
        Assert.Contains("r.quick || r.busy", js);
    }

    [Fact]
    public void Picker_owner_pops_up_before_every_picker()
    {
        // [2026-12-01] the Client window is gone: a picker is owned by the web UI window, else a tiny helper window
        var src = File.ReadAllText(Path.Combine(FindRoot(), "src", "Exvs2.Client", "PickerHost.cs"));
        Assert.Contains("WithOwnerInFrontAsync", src);
        Assert.Contains("WindowState = WindowState.Normal", src);
        Assert.Contains("Win32Front.Force(hwnd)", src);
        Assert.Contains("Topmost = true", src);
        // after the pick only the temporary topmost is undone; the web UI window is not hidden again
        var body = src[src.IndexOf("private Task<string?> WithOwnerInFrontAsync", StringComparison.Ordinal)..];
        Assert.DoesNotContain("Hide()", body);
        Assert.Contains("_rt.PathPicker = PickPathAsync", src);
        Assert.Contains("_rt.FolderPicker =", src);
        Assert.Contains("_rt.OldServerPicker =", src);
        Assert.Equal(1, CountOf(src, "return WithOwnerInFrontAsync("));   // folder, old-server and general path pickers share PickPathAsync
    }

    [Fact]
    public void Gui_client_opens_the_browser_only_after_native_pickers_are_registered()
    {
        // Root cause of Setup/Import/Game-folders Browse… opening the in-page dialog in Firefox and Chrome:
        // Program started the server and opened the browser before the Avalonia window existed, so the first
        // /api/status had folderPicker=false, and Browse trusted that flag for the rest of the page.
        var prog = File.ReadAllText(Path.Combine(FindRoot(), "src", "Exvs2.Client", "Program.cs"));
        var win = File.ReadAllText(Path.Combine(FindRoot(), "src", "Exvs2.Client", "App.cs"));
        var rt = File.ReadAllText(Path.Combine(FindRoot(), "src", "Exvs2.CardServer", "Web", "ClientRuntime.cs"));
        Assert.Contains("StartAsync(openBrowser: false)", prog);
        Assert.Contains("if (!Program.NoBrowser) rt.OpenStartupBrowser(reopen: Program.ShowUi);", win);
        var pickers = win.IndexOf("_pickers = new PickerHost(rt,", StringComparison.Ordinal);
        Assert.True(pickers > 0 && pickers < win.IndexOf("if (!Program.NoBrowser) rt.OpenStartupBrowser(reopen: Program.ShowUi);", StringComparison.Ordinal), "pickers before the first page");
        Assert.Contains("public void OpenStartupBrowser(bool reopen = false)", rt);
        var js = File.ReadAllText(Path.Combine(FindRoot(), "src", "Exvs2.CardServer", "Web", "wwwroot", "app.js"));
        Assert.Contains("async function tryNativeBrowse(call)", js);
        Assert.DoesNotContain("if (!status?.folderPicker) return browseInPage(", js);
        Assert.DoesNotContain("if (!status?.oldServerPicker) return browseInPage(", js);
        Assert.DoesNotContain("if (!status?.pathPicker) return browseInPage(", js);
    }

    private static int CountOf(string s, string t) { int n = 0, i = 0; while ((i = s.IndexOf(t, i, StringComparison.Ordinal)) >= 0) { n++; i += t.Length; } return n; }
    private static string FindRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
}
