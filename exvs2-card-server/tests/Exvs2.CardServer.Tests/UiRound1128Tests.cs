using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-28] Community board redesign (large top 10, gold/silver/bronze, rank badge from /api/img, search + My Rank),
/// seat swap with "Change and restart" / "Change and save", and the single Updates card in Settings.</summary>
public class UiRound1128Tests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
    static Dictionary<string, string> Table(string loc) => JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
    static readonly string[] Locales = { "en", "ja", "ko", "zh-Hans", "zh-Hant" };

    [Fact]
    public void Community_board_has_big_top_ten_medals_filters_and_my_rank_without_tilt_or_shine()
    {
        var js = Asset("leaderboard.js"); var css = Asset("app.css"); var html = Asset("leaderboard.html");
        Assert.Contains("matchfilter.js", html);
        Assert.Contains("lbx-big", js); Assert.Contains("\" lbx-m\" + r.rank", js);
        Assert.Contains("r.rank >= 1 && r.rank <= 10", js);
        Assert.Contains("MF.playerPicker", js); Assert.Contains("MF.suitPicker", js);
        Assert.Contains("text: \"My Rank\"", js); Assert.Contains("text: \"Show more\"", js);
        Assert.Contains("exvs2SetPicSrc", js);   // the rank badge goes through /api/img like suit and stage pictures
        Assert.Contains(".lbx-m1{", css); Assert.Contains(".lbx-m2{", css); Assert.Contains(".lbx-m3{", css);
        Assert.Contains(".lbx-row.lbx-big{", css);
        var block = css[css.IndexOf("/* [2026-11-28] Community board", StringComparison.Ordinal)..];
        block = block[..block.IndexOf("@media (max-width:799px)", StringComparison.Ordinal)];
        Assert.DoesNotContain("perspective", block); Assert.DoesNotContain("rotate", block); Assert.DoesNotContain("animation", block);
    }

    [Fact]
    public void Community_fetch_asks_for_the_full_page_so_the_search_can_find_pilots_below_the_top_fifty()
        => Assert.Contains("boards.Fetch(mm, secret, 200, ct)", File.ReadAllText(Path.Combine(Root(), "src", "Exvs2.CardServer", "Web", "ClientLeaderboards.cs")));

    [Fact]
    public void Seat_dialog_has_both_confirm_buttons_and_the_swap_hint()
    {
        var html = Asset("cabs.html"); var js = Asset("parity.js");
        Assert.Contains("id=\"seatsave\"", html); Assert.Contains(">Change and save<", html); Assert.Contains(">Change and restart<", html);
        Assert.DoesNotContain(">Change seat and restart<", html);
        Assert.Contains("/api/op/cabs/seat-swap", js); Assert.Contains("seat-swap-check", js);
        Assert.Contains("save: true", js.Replace("save }", "save: true }"));
    }

    [Fact]
    public void Settings_has_one_updates_card()
    {
        var html = Asset("settings.html");
        Assert.DoesNotContain("id=\"upstate\"", html);   // the Updates card lives only on the Updates page (Channel and install, with Save)
        Assert.DoesNotContain("data-stab=\"updates\"", html);
        Assert.Contains("id=\"upstate\"", Asset("updates.html"));
    }

    [Fact]
    public void New_ui_strings_exist_in_every_language_with_the_same_placeholders()
    {
        string[] keys = { "extra.lb_showing", "extra.lb_not_ranked", "extra.lb_none_match", "extra.lb_show_more", "extra.lb_my_rank", "extra.lb_sign_in_hint",
            "extra.seat_swap_title", "extra.seat_swap_what", "extra.seat_go_anyway", "extra.seat_btn_restart", "extra.seat_btn_save", "extra.seat_pick_hint_swap",
            "extra.seat_saving", "extra.seat_save_hint", "extra.seat_swap_hint", "extra.seat_change_ellipsis", "extra.seat_option_swap",
            "server.seat_x_running_restart", "server.seat_x_running_save", "server.swapped_x_now_on", "server.swapped_both_started", "server.x_s_seat_put_back" };
        var en = Table("en");
        foreach (var loc in Locales)
        {
            var t = Table(loc);
            foreach (var k in keys)
            {
                Assert.True(t.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v), $"{loc}: {k}");
                var want = System.Text.RegularExpressions.Regex.Matches(en[k], @"\{\d+\}").Select(m => m.Value).Distinct().OrderBy(x => x);
                var got = System.Text.RegularExpressions.Regex.Matches(v!, @"\{\d+\}").Select(m => m.Value).Distinct().OrderBy(x => x);
                Assert.Equal(want, got);
            }
        }
    }

    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
}
