using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24] Warning for a running cab that plays a match without a card (hook 1.3.0-dev16 "card").</summary>
public class NoCardWarningTests
{
    private static string Live(DateTimeOffset now, int phase, string? card) =>
        $"{{\"v\":1,\"ts\":{now.ToUnixTimeMilliseconds()},\"pid\":1,\"phase\":{phase},\"delay\":8,\"peers\":[]," +
        "\"net\":{\"nv\":1,\"pacer\":1,\"ts\":1,\"sd\":0,\"ir\":0" + (card is null ? "" : ",\"card\":" + card) + "}}";

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    public void Parse_reads_the_dev15_card_field(string raw, bool want)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(want, HookLiveStats.Parse(Live(now, 4, raw), now)!.Net!.Card);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2")]
    [InlineData("-1")]
    [InlineData("\"x\"")]
    public void Missing_or_odd_card_field_is_unknown(string? raw)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Null(HookLiveStats.Parse(Live(now, 4, raw), now)!.Net!.Card);
    }

    [Theory]
    [InlineData(true, 4, "0", true)]     // in battle, no card
    [InlineData(true, 2, "0", true)]     // match setup
    [InlineData(true, 7, "0", true)]     // results
    [InlineData(true, 4, "1", false)]    // card loaded
    [InlineData(true, 4, null, false)]   // older hook / Trace off: unknown, never warn
    [InlineData(true, -1, "0", false)]   // idle / attract / menus
    [InlineData(true, 1, "0", false)]
    [InlineData(false, 4, "0", false)]   // cab not running
    public void Warn_only_for_a_running_cab_in_a_match_with_no_card(bool running, int phase, string? card, bool want)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(want, NoCardWarning.Warn(running, HookLiveStats.Parse(Live(now, phase, card), now)));
    }

    [Fact]
    public void Stale_or_missing_live_file_never_warns()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.False(NoCardWarning.Warn(true, null));
        Assert.Null(HookLiveStats.Parse(Live(now.AddSeconds(-10), 4, "0"), now));
    }

    [Fact]
    public void Collect_lists_only_flagged_running_cabs_in_order_and_survives_read_errors()
    {
        var now = DateTimeOffset.UtcNow;
        var files = new Dictionary<string, string>
        {
            ["A"] = Live(now, 4, "0"), ["B"] = Live(now, 4, "1"), ["C"] = Live(now, 3, "0"), ["D"] = Live(now, 4, "0"),
        };
        HookLiveSnap? Read(string f, DateTimeOffset n) => f == "E" ? throw new IOException("locked") : HookLiveStats.Parse(files[f], n);
        var list = NoCardWarning.Collect(new[]
        {
            ("1", "Cab 1", "A", true), ("2", "Cab 2", "B", true), ("3", "Cab 3", "C", true), ("4", "Cab 4", "D", false), ("5", "Cab 5", "E", true),
        }, now, Read, TimeSpan.Zero);
        Assert.Equal(new[] { "1", "3" }, list.Select(c => c.Id));
    }

    [Fact]
    public void Message_names_the_cabs_or_is_null()
    {
        Assert.Null(NoCardWarning.Message(Array.Empty<NoCardCab>()));
        Assert.StartsWith("Cab 1 is playing without a card", NoCardWarning.Message(new[] { new NoCardCab("1", "Cab 1") }));
        Assert.StartsWith("Cab 1, Cab 2 and Cab 3 are playing without a card",
            NoCardWarning.Message(new[] { new NoCardCab("1", "Cab 1"), new NoCardCab("2", "Cab 2"), new NoCardCab("3", "Cab 3") }));
    }

    static string Asset(string n) => Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(n)!);

    [Fact]
    public void Web_ui_polls_nocard_on_status_and_cabs_and_all_five_locales_translate_it()
    {
        var js = Asset("app.js");
        Assert.Contains("/api/op/nocard", js);
        Assert.Contains("noCardWatch()", js);
        var keys = new[] { "app.playing_without_a_card", "app.these_cabs_are_in_a_match_no_card", "app.touch_the_card_at_the_attract_screen" };
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
        foreach (var k in keys) Assert.Contains(en[k], js);
        foreach (var loc in new[] { "ja", "ko", "zh-Hant", "zh-Hans" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
            foreach (var k in keys) Assert.NotEqual(en[k], t[k]);
            Assert.True(t.ContainsKey("i18n.mt.banner"));
        }
    }

    [Fact]
    public void Collect_waits_the_grace_and_keeps_it_on_a_persistent_watch()
    {
        var t0 = DateTimeOffset.UtcNow;
        HookLiveSnap? Read(string f, DateTimeOffset n) => HookLiveStats.Parse(Live(n, 4, "0"), n);
        var cabs = new[] { ("1", "Cab 1", "A", true) };
        var watch = new NoCardWatch();
        Assert.Empty(NoCardWarning.Collect(cabs, t0, Read, NoCardWarning.DefaultGrace, watch));
        Assert.Empty(NoCardWarning.Collect(cabs, t0.AddSeconds(19), Read, NoCardWarning.DefaultGrace, watch));
        Assert.Equal(new[] { "1" }, NoCardWarning.Collect(cabs, t0.AddSeconds(20), Read, NoCardWarning.DefaultGrace, watch).Select(c => c.Id));
        // A fresh watch at the same later time would still be inside grace if we had not persisted, but we did.
        Assert.Equal(new[] { "1" }, NoCardWarning.Collect(cabs, t0.AddSeconds(20), Read, NoCardWarning.DefaultGrace, watch).Select(c => c.Id));
        // Card loaded: the watch resets, so a later no-card stint has to wait again.
        HookLiveSnap? Card(string f, DateTimeOffset n) => HookLiveStats.Parse(Live(n, 4, "1"), n);
        Assert.Empty(NoCardWarning.Collect(cabs, t0.AddSeconds(21), Card, NoCardWarning.DefaultGrace, watch));
        Assert.Empty(NoCardWarning.Collect(cabs, t0.AddSeconds(22), Read, NoCardWarning.DefaultGrace, watch));
        Assert.Equal(new[] { "1" }, NoCardWarning.Collect(cabs, t0.AddSeconds(42), Read, NoCardWarning.DefaultGrace, watch).Select(c => c.Id));
    }

    [Fact]
    public void Collect_default_grace_is_20_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(20), NoCardWarning.DefaultGrace);
        var now = DateTimeOffset.UtcNow;
        HookLiveSnap? Read(string f, DateTimeOffset n) => HookLiveStats.Parse(Live(n, 4, "0"), n);
        Assert.Empty(NoCardWarning.Collect(new[] { ("1", "Cab 1", "A", true) }, now, Read));
    }

}
