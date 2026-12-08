using System.Diagnostics;
using System.Text;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Custom rooms page: a "My rooms" tab (the old page) and an "Open rooms" tab (today's public rooms on every
/// saved server). Old links to /rooms still open My rooms; #open or ?tab=open opens the list.</summary>
public sealed class CustomRoomsListTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public async Task Custom_rooms_page_has_two_tabs_and_the_list_moved_to_the_open_rooms_tab()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var html = await c.Http.GetStringAsync("rooms");
        Assert.Contains("id=\"roomstabs\"", html);
        Assert.Contains("data-tab=\"my\"", html);
        Assert.Contains("data-tab=\"open\"", html);
        Assert.Contains(">Open rooms", html);
        int open = html.IndexOf("data-rtab=\"open\"", StringComparison.Ordinal), my = html.IndexOf("data-rtab=\"my\"", StringComparison.Ordinal);
        int list = html.IndexOf("id=\"pubrows\"", StringComparison.Ordinal), join = html.IndexOf("id=\"roomjoin\"", StringComparison.Ordinal);
        Assert.True(open > 0 && list > open && my > list, "the open-rooms list sits in the Open rooms pane");
        Assert.True(join > my, "join by code stays on My rooms");
        Assert.Contains("<div data-rtab=\"open\" id=\"openpane\" hidden>", html);
        Assert.Contains("parity.css", html);
    }

    [Fact]
    public void Open_rooms_tab_refreshes_by_button_and_on_a_timer_and_says_when_there_are_none()
    {
        var js = Asset("rooms.js");
        Assert.Contains("window.exvs2HashTabs(\"roomstabs\", \"rtab\", ROOMS_TAB_ALIAS, \"my\"", js);
        Assert.Contains("new URLSearchParams(location.search).get(\"tab\")", js);
        Assert.Contains("setInterval(() => { if (openShowing()) loadPublic(); }, OPEN_REFRESH_MS)", js);
        Assert.Contains("\"No open rooms right now\"", js);
        Assert.Contains("api(\"/api/card/rooms/join-public\", { roomId: x.roomId, server: x.server })", js);   // same join path as Players
        Assert.Contains("window.exvs2HashTabs = hashTabs;", Asset("app.js"));
    }

    [Fact]
    public void Joinable_rooms_come_first_then_opening_later_then_full_and_each_group_keeps_its_order()
    {
        var node = FindNode();
        if (node is null) return;
        var js = Asset("rooms.js");
        int a = js.IndexOf("  const joinable = x =>", StringComparison.Ordinal), b = js.IndexOf("  const lock = () =>", StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-openrooms-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var f = Path.Combine(dir, "t.js");
            File.WriteAllText(f, js[a..b] + """

                const R = (name, members, limit, open) => ({ name, members, limit, open });
                const rooms = [R("full-1", 4, 4), R("open-1", 1, 4), R("later-1", 0, 4, false), R("open-2", 3, 8), R("full-2", 8, 8), R("open-3", 0, 0)];
                console.log(openRoomOrder(rooms).map(x => x.name).join(","));
                console.log(openRoomOrder(openRoomOrder(rooms)).map(x => x.name).join(","));
                console.log(openRoomOrder([]).length);
                """);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(f);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var lines = o.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal("open-1,open-2,open-3,later-1,full-1,full-2", lines[0]);
            Assert.Equal(lines[0], lines[1]);
            Assert.Equal("0", lines[2]);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append("/usr/bin").Append("/usr/local/bin"))
            foreach (var n in new[] { "node", "node.exe" })
                if (File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }
}
