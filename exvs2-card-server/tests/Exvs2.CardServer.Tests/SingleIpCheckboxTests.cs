using Exvs2.CardServer.Web;
using Xunit;
using static Exvs2.CardServer.Tests.ClientAutoNetworkTests;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-03] Settings > LM has one visible "Single IP mode" checkbox: ticked = the one cab and the LM share this PC's address,
/// unticked = the cab and the LM each have their own. It is ticked for a fresh one-cab setup, writes the folder's inis with backups, and
/// only runs when no cab is running. The Setup question "Who plays on this setup?" ends in the same files, so both always agree.</summary>
public class SingleIpCheckboxTests
{
    static async Task<(bool one, bool single)> State(TestClient c)
    {
        c.Rt.NotifyChanged();   // [2026-12-06 perf] the test changed the runtime directly: drop the 1 s status reuse
        var st = await c.Get("api/status");
        return (st["lm"]!["oneCab"]!.GetValue<bool>(), st["lm"]!["singleIp"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_box_is_ticked_for_one_cab_on_this_PCs_address_and_not_for_local_only_or_several_cabs()
    {
        await using var c = await TestClient.Start();
        Plug(c, new Pc());
        var g = Folder(c, "V29", "192.168.43.20", "192.168.43.20");
        c.Rt.Games.Add(g, "V29");
        Assert.Equal((true, true), await State(c));

        var loop = Folder(c, "L", "127.0.0.3", "127.0.0.2");
        await using var d = await TestClient.Start();
        Plug(d, new Pc());
        d.Rt.Games.Add(loop, "L");
        Assert.Equal((true, false), await State(d));

        c.Rt.Games.Add(Folder(c, "V29_P2", "192.168.43.21", "192.168.43.20"), "V29_P2");
        var two = await State(c);
        Assert.False(two.one);
        Assert.False(two.single);
    }

    [Fact]
    public async Task Ticking_it_puts_the_cab_and_the_LM_on_this_PCs_address_with_a_backup_and_the_Setup_state_agrees()
    {
        await using var c = await TestClient.Start();
        Plug(c, new Pc());
        var g = Folder(c, "V29", "192.168.43.77", "192.168.43.20");   // separate addresses
        var e = c.Rt.Games.Add(g, "V29");
        Assert.Equal((true, false), await State(c));

        var r = await c.Post("api/op/lm/quick/single", new { on = true });
        Assert.Equal("192.168.43.20", Ini(g, "config.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(g, "lmnfig.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(g, "SnowLauncher.ini", "PCB_IpAddress"));
        Assert.Equal("192.168.43.20", Ini(g, "SnowLauncher.ini", "LM_IpAddress"));
        Assert.True(c.Rt.Games.State(e.Name).CanUndo);
        Assert.Equal((true, true), await State(c));
        Assert.NotNull(r["message"]);
    }

    [Fact]
    public async Task Unticking_it_gives_the_LM_its_own_address_on_the_same_network_and_keeps_it_that_way()
    {
        await using var c = await TestClient.Start();
        Plug(c, new Pc());
        var g = Folder(c, "V29", "192.168.43.20", "192.168.43.20");
        var e = c.Rt.Games.Add(g, "V29");

        await c.Post("api/op/lm/quick/single", new { on = false });
        var cab = Ini(g, "config.ini", "IpAddress"); var lm = Ini(g, "lmnfig.ini", "IpAddress");
        Assert.NotEqual(cab, lm);
        Assert.StartsWith("192.168.43.", cab); Assert.StartsWith("192.168.43.", lm);
        Assert.True(c.Rt.Games.State(e.Name).CanUndo);
        Assert.Equal((true, false), await State(c));

        // and back on
        await c.Post("api/op/lm/quick/single", new { on = true });
        Assert.Equal(Ini(g, "config.ini", "IpAddress"), Ini(g, "lmnfig.ini", "IpAddress"));
        Assert.Equal((true, true), await State(c));
    }

    [Fact]
    public async Task While_a_cab_is_running_nothing_is_written_and_the_answer_is_one_plain_line()
    {
        await using var c = await TestClient.Start();
        Plug(c, new Pc());
        var g = Folder(c, "V29", "192.168.43.77", "192.168.43.20");
        c.Rt.Games.Add(g, "V29");
        c.Rt.AutoNetwork.CabsRunningOverride = () => 1;
        var r = await ClientLmQuickStart.SetSingleIpAsync(c.Rt, true, default);
        Assert.False(r.Ok);
        Assert.Equal(ClientLmQuickStart.SingleIpCloseCab, r.Message);
        Assert.Equal("192.168.43.77", Ini(g, "config.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(g, "lmnfig.ini", "IpAddress"));
    }

    [Fact]
    public async Task With_several_cabs_the_box_does_nothing_and_says_so()
    {
        await using var c = await TestClient.Start();
        Plug(c, new Pc());
        var g1 = Folder(c, "V29", "192.168.43.20", "192.168.43.20");
        var g2 = Folder(c, "V29_P2", "192.168.43.21", "192.168.43.20");
        c.Rt.Games.Add(g1, "V29"); c.Rt.Games.Add(g2, "V29_P2");
        var r = await ClientLmQuickStart.SetSingleIpAsync(c.Rt, true, default);
        Assert.False(r.Ok);
        Assert.Equal(ClientLmQuickStart.SingleIpNeedsOneCab, r.Message);
        Assert.Equal("192.168.43.21", Ini(g2, "config.ini", "IpAddress"));
    }

    // ---- the Setup question and the one-folder default ----

    [Fact]
    public async Task One_ticked_folder_with_no_mode_sent_is_single_IP_on_a_hotspot_address_even_with_sibling_folders_found_and_unticked()
    {
        await using var c = await TestClient.Start();
        var an = c.Rt.AutoNetwork;
        an.Linux = true; an.Windows = false;
        an.Adapters = () => new[] { Nic("10.123.19.216", 0) };
        an.Gateways = () => new Dictionary<string, System.Net.IPAddress> { ["wlan0"] = Ip("10.123.19.180") };
        an.HasAddress = (_, ip) => ip.ToString() == "10.123.19.216";
        var v29 = Folder(c, "V29", "127.0.0.3", "127.0.0.2");
        Folder(c, "V29_P2", "127.0.0.4", "127.0.0.2"); Folder(c, "V29_P3", "127.0.0.5", "127.0.0.2"); Folder(c, "V29_P4", "127.0.0.6", "127.0.0.2");
        // the page sends only the ticked folder and no mode until the player touches the question
        var plan = ClientLmQuickStart.BuildPlan(c.Rt, new ClientLmQuickStart.PreviewBody { Paths = new() { v29 } });
        Assert.Equal(Exvs2.CardServer.Local.Net.LmNetworkMode.SingleIp, plan.Mode);
        Assert.Equal("10.123.19.216", plan.LmIp);
        Assert.Equal("10.123.19.216", plan.Folders[0].PcbIp);
        Assert.Empty(plan.Problems);
        // and the picker's own "Also other cabinets" answer with one folder is still the same single address
        var lan = ClientLmQuickStart.BuildPlan(c.Rt, new ClientLmQuickStart.PreviewBody { Paths = new() { v29 }, Mode = "lan" });
        Assert.Equal(Exvs2.CardServer.Local.Net.LmNetworkMode.SingleIp, lan.Mode);
    }

    static string Page(string name)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Web", "wwwroot", name))) d = d.Parent;
        return File.ReadAllText(Path.Combine(d!.FullName, "src", "Exvs2.CardServer", "Web", "wwwroot", name));
    }

    [Fact]
    public void The_Setup_question_is_shown_without_opening_anything_with_single_IP_ticked_first()
    {
        var html = Page("setup.html");
        var q = html.IndexOf("Who plays on this setup?", StringComparison.Ordinal);
        Assert.True(q > 0);
        // not inside any <details> block: the last opening of a details is closed before the question
        var open = html.LastIndexOf("<details", q, StringComparison.Ordinal);
        var close = html.LastIndexOf("</details>", q, StringComparison.Ordinal);
        Assert.True(open < 0 || close > open);
        Assert.Matches("id=\"qs-mode-single\" value=\"singleip\" checked", html);
        Assert.DoesNotContain("qs-mode-local", html);
        Assert.DoesNotContain("value=\"thispconly\"", html);
    }

    [Fact]
    public void The_Settings_checkbox_is_one_plain_visible_label_outside_Advanced()
    {
        var html = Page("settings.html");
        var box = html.IndexOf("id=\"singleip\"", StringComparison.Ordinal);
        Assert.True(box > 0);
        Assert.Contains("Single IP mode (one cab, shares this PC's address)", html);
        var adv = html.IndexOf("id=\"lm-adv\"", StringComparison.Ordinal);
        Assert.True(box < adv);
        // Mode is in the main LM section, above Advanced, so Stand-in (and Single IP) can be chosen without opening Advanced.
        var mode = html.IndexOf("id=\"lmmode\"", StringComparison.Ordinal);
        Assert.True(mode > 0 && mode < adv);
        var open = html.LastIndexOf("<details", mode, StringComparison.Ordinal);
        var close = html.LastIndexOf("</details>", mode, StringComparison.Ordinal);
        Assert.True(open < 0 || close > open);
    }
}
