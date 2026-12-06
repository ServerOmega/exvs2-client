using System.Net;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06 perf] /api/status is reused for 1 s, and every kind of change drops it at once.</summary>
public class StatusCacheTests
{
    [Fact]
    public async Task Two_asks_within_a_second_get_the_same_answer_and_fresh_skips_the_reuse()
    {
        await using var c = await TestClient.Start();
        var a = await (await c.Http.GetAsync("api/status")).Content.ReadAsStringAsync();
        var b = await (await c.Http.GetAsync("api/status")).Content.ReadAsStringAsync();
        Assert.Equal(a, b);
        c.Rt.Settings.Notifications = !c.Rt.Settings.Notifications;   // a change nobody announced: still the kept answer
        var kept = await (await c.Http.GetAsync("api/status")).Content.ReadAsStringAsync();
        Assert.Equal(a, kept);
        var fresh = await (await c.Http.GetAsync("api/status?fresh=1")).Content.ReadAsStringAsync();
        Assert.NotEqual(a, fresh);
        Assert.Contains("application/json", (await c.Http.GetAsync("api/status")).Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task A_write_request_or_a_change_event_drops_the_kept_answer_at_once()
    {
        await using var c = await TestClient.Start();
        var before = (await c.Get("api/status"))["notifications"]!.GetValue<bool>();
        await c.Post("api/op/settings", new { notifications = !before });          // any write request
        Assert.Equal(!before, (await c.Get("api/status"))["notifications"]!.GetValue<bool>());

        c.Rt.Settings.Notifications = before;                                      // the Client's own change event
        c.Rt.NotifyChanged();
        Assert.Equal(before, (await c.Get("api/status"))["notifications"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_kept_answer_expires_after_about_a_second()
    {
        await using var c = await TestClient.Start();
        var first = (await c.Get("api/status"))["notifications"]!.GetValue<bool>();
        c.Rt.Settings.Notifications = !first;
        await Task.Delay(1200);
        Assert.Equal(!first, (await c.Get("api/status"))["notifications"]!.GetValue<bool>());

    }
}
