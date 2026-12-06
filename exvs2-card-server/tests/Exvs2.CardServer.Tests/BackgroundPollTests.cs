using System.Text;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-06 perf] Pages in a background tab only slow their display refreshes (pollVisible). The polls behind the
/// browser notifications, the Current room auto-open and the title flash keep their own plain timers in every tab.
/// </summary>
public class BackgroundPollTests
{
    static string Js(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);

    static string Body(string js, string start)
    {
        var i = js.IndexOf(start, StringComparison.Ordinal);
        Assert.True(i >= 0, start);
        var depth = 0; var j = js.IndexOf('{', i);
        for (var k = j; k < js.Length; k++)
        {
            if (js[k] == '{') depth++;
            else if (js[k] == '}' && --depth == 0) return js[i..(k + 1)];
        }
        throw new InvalidOperationException(start);
    }

    [Fact]
    public void Notification_and_room_auto_open_polls_never_slow_down_in_the_background()
    {
        var app = Js("app.js");
        var notify = Body(app, "function notifyLoop()");
        Assert.DoesNotContain("pollVisible", notify);
        Assert.DoesNotContain("document.hidden", notify);
        Assert.Contains("}, 10000);", notify);
        var auto = Body(app, "function roomAutoOpenLoop()");
        Assert.DoesNotContain("pollVisible", auto);
        Assert.DoesNotContain("document.hidden", auto);
        Assert.Contains("setInterval(tick, 5000);", auto);
    }

    [Fact]
    public void Slow_background_polls_run_again_at_once_when_the_tab_is_visible()
    {
        var app = Js("app.js");
        var helper = Body(app, "window.pollVisible = ");
        Assert.Contains("visibilitychange", helper);
        Assert.Contains("!document.hidden", helper);
        Assert.Contains("run()", helper);
        var room = Js("room.js");
        Assert.Contains("visibilitychange", room);
        Assert.Contains("draw().then(() => tick())", room);
    }

    [Fact]
    public void Only_display_refreshes_use_pollVisible()
    {
        var all = string.Join("\n", new[] { "app.js", "home.js", "parity.js", "room.js", "binds.js" }.Select(Js));
        // every use is a redraw of the page (status cards, summaries, lists); none of them touches Notification or the tab events
        foreach (Match m in Regex.Matches(all, @"pollVisible\((?<arg>[^\n]*)"))
        {
            Assert.DoesNotContain("Notification", m.Value);
            Assert.DoesNotContain("/api/tabs", m.Value);
            Assert.DoesNotContain("room/current", m.Value);
        }
    }
}
