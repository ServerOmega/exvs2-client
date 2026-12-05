using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Web;
using Xunit;
using static Exvs2.CardServer.Tests.ClientAutoNetworkTests;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-03] Each cab's settings have an address dropdown built from this PC: network addresses, only-this-computer
/// ones and the stand-in LM's. [2026-12-04] The last option is Custom IP…, a small text box for a valid IPv4 that isn't in the list.
/// Picking or typing one writes that cab's config.ini (backed up) and, with one cab, keeps the stand-in LM in sync.</summary>
public class CabIpDropdownTests
{
    static LmLanCandidate N(string ip, string iface = "wlan0", int order = 0) => new(iface, IPAddress.Parse(ip), 24, true, true, false, order, "Wi-Fi");

    [Fact]
    public void The_list_has_this_PCs_main_address_first_with_plain_labels_then_local_only_ones()
    {
        var l = KnownCabIps.Build(new[] { N("192.168.1.250", order: 1), N("192.168.1.64", order: 0) }, null, null, Array.Empty<string>());
        Assert.Equal("192.168.1.64", l[0].Ip);
        Assert.Equal("This PC (wlan0)", l[0].Label);
        Assert.Equal("192.168.1.250", l[1].Ip);
        Assert.Equal("This PC (wlan0, extra address)", l[1].Label);
        Assert.Equal(new[] { "thispc", "thispc", "thispc", "thispc" }, l.Skip(2).Select(x => x.Kind));
        Assert.All(l.Skip(2), x => Assert.StartsWith("Only this computer", x.Label));
        Assert.All(l.Skip(2), x => Assert.StartsWith("127.", x.Ip));
    }

    [Fact]
    public void With_no_network_only_the_local_choices_are_listed()
    {
        var l = KnownCabIps.Build(Array.Empty<LmLanCandidate>(), null, null, Array.Empty<string>());
        Assert.NotEmpty(l);
        Assert.DoesNotContain(l, x => x.Kind == "lan");
    }

    [Fact]
    public void The_stand_in_LMs_address_is_marked_or_added_and_the_cabs_current_value_is_always_selectable()
    {
        var l = KnownCabIps.Build(new[] { N("192.168.1.64") }, "192.168.1.64", "10.9.9.9", Array.Empty<string>());
        Assert.Contains("same as the stand-in LM", l.First(x => x.Ip == "192.168.1.64").Label);
        Assert.Equal("Current setting", l.First(x => x.Ip == "10.9.9.9").Label);
        var lo = KnownCabIps.Build(Array.Empty<LmLanCandidate>(), "127.0.0.2", null, Array.Empty<string>());
        Assert.Equal("Same as the stand-in LM", lo.First(x => x.Ip == "127.0.0.2").Label);
    }

    [Fact]
    public void Addresses_other_cabs_use_are_flagged_or_left_out_and_the_list_has_no_duplicates()
    {
        var l = KnownCabIps.Build(new[] { N("192.168.1.64"), N("192.168.1.64", "wlan1") }, null, "127.0.0.3", new[] { "192.168.1.64", "127.0.0.4" });
        Assert.Contains("used by another cab", l.First(x => x.Ip == "192.168.1.64").Label);
        Assert.Contains(l, x => x.Ip == "127.0.0.3");          // its own current one stays
        Assert.DoesNotContain(l, x => x.Ip == "127.0.0.4");    // another cab's local address is not offered
        Assert.Equal(l.Count, l.Select(x => x.Ip).Distinct().Count());
    }

    [Fact]
    public async Task The_cab_list_in_the_games_API_comes_from_this_PC_and_picking_one_with_one_cab_writes_cab_and_LM_with_a_backup_and_the_LM_follows()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); pc.Fixed.Clear(); pc.Fixed.AddRange(new[] { "192.168.43.20", "192.168.43.77" }); Plug(c, pc);
        var game = Folder(c, "V29", "127.0.0.3", "127.0.0.2");
        var e = c.Rt.Games.Add(game, "V29");
        Lan(c, savedLanIp: "127.0.0.2");

        var data = await c.Get("api/op/games");
        var ips = data["knownIps"]![e.Name]!.AsArray().Select(x => x!["ip"]!.GetValue<string>()).ToList();
        Assert.Equal("192.168.43.20", ips[0]);
        Assert.Contains("192.168.43.77", ips);
        Assert.Contains("127.0.0.3", ips);

        var pv = await c.Post("api/op/games/preview", new { name = e.Id, edit = new { pcbIp = "192.168.43.20", alsoSnowLauncher = true } });
        var rows = pv["rows"]!.AsArray().Select(r => r!["file"] + ":" + r["after"]).ToList();
        Assert.Contains(rows, r => r.StartsWith("config.ini") && r.EndsWith("192.168.43.20"));
        Assert.Contains(rows, r => r.StartsWith("lmnfig.ini") && r.EndsWith("192.168.43.20"));   // the LM follows

        await c.Post("api/op/games/apply", new { id = pv["id"]!.GetValue<string>() });
        Assert.Equal("192.168.43.20", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(game, "lmnfig.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(game, "SnowLauncher.ini", "PCB_IpAddress"));
        Assert.Equal("192.168.43.20", Ini(game, "SnowLauncher.ini", "LM_IpAddress"));
        Assert.True(c.Rt.Games.State(e.Name).CanUndo);                                           // backed up
        Assert.Equal(LmLanPick.Auto, c.Rt.Settings.Lm.LanIp);                                    // the LM no longer sits on the old loopback address
    }

    [Fact]
    public async Task Picking_a_loopback_address_is_refused()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); Plug(c, pc);
        var g1 = Folder(c, "V29", "192.168.43.20", "192.168.43.20");
        var e1 = c.Rt.Games.Add(g1, "V29");
        Lan(c);
        var bad = await c.PostRaw("api/op/games/preview", new { name = e1.Id, edit = new { pcbIp = "127.0.0.3", alsoSnowLauncher = true } });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("loopback", (await bad.Content.ReadAsStringAsync()).ToLowerInvariant());
        Assert.Equal("192.168.43.20", Ini(g1, "config.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(g1, "lmnfig.ini", "IpAddress"));
    }


    [Fact]
    public async Task A_custom_IPv4_that_isnt_in_the_list_is_saved_the_same_way_and_an_invalid_one_is_refused()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); pc.Fixed.Clear(); pc.Fixed.AddRange(new[] { "192.168.43.20" }); Plug(c, pc);
        var game = Folder(c, "V29", "192.168.43.20", "192.168.43.20");
        c.Rt.Games.Add(game, "V29");
        var g2 = Folder(c, "V29_P2", "127.0.0.4", "127.0.0.2");
        var e2 = c.Rt.Games.Add(g2, "V29_P2");
        Lan(c);

        var ips = (await c.Get("api/op/games"))["knownIps"]![e2.Name]!.AsArray().Select(x => x!["ip"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("10.20.30.40", ips);

        var pv = await c.Post("api/op/games/preview", new { name = e2.Id, edit = new { pcbIp = "10.20.30.40", alsoSnowLauncher = true } });
        await c.Post("api/op/games/apply", new { id = pv["id"]!.GetValue<string>() });
        Assert.Equal("10.20.30.40", Ini(g2, "config.ini", "IpAddress"));
        Assert.Equal("10.20.30.40", Ini(g2, "SnowLauncher.ini", "PCB_IpAddress"));
        Assert.Equal("127.0.0.2", Ini(g2, "lmnfig.ini", "IpAddress"));   // several cabs: only this cab's address changes

        var after = (await c.Get("api/op/games"))["knownIps"]![e2.Name]!.AsArray();
        var cur = after.Single(x => x!["ip"]!.GetValue<string>() == "10.20.30.40")!;
        Assert.Equal("current", cur["kind"]!.GetValue<string>());

        var bad = await c.PostRaw("api/op/games/preview", new { name = e2.Id, edit = new { pcbIp = "not-an-ip" } });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("IPv4", await bad.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_home_LM_IP_API_accepts_a_valid_custom_address_and_refuses_a_bad_one()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); pc.Fixed.Clear(); pc.Fixed.Add("192.168.43.20"); Plug(c, pc);
        var game = Folder(c, "V29", "192.168.43.20", "192.168.43.20");
        c.Rt.Games.Add(game, "V29");
        Lan(c, savedLanIp: "auto");

        var miss = ClientShell.LmIpChoices(c.Rt).Select(x => x.Value).ToList();
        Assert.Contains("auto", miss);
        Assert.DoesNotContain("10.9.9.9", miss);

        await c.Post("api/op/client/lm-ip", new { value = "10.9.9.9" });
        Assert.Equal("10.9.9.9", ClientSettings.Load(c.Data).Lm.LanIp);
        Assert.Equal("10.9.9.9", (await c.Get("api/op/client/lm-ip"))["current"]!.GetValue<string>());

        var bad = await c.PostRaw("api/op/client/lm-ip", new { value = "999.1.2.3" });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("valid address, like 192.168.1.69", await bad.Content.ReadAsStringAsync());
        Assert.Contains("192.168.1.69", await bad.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Unify_preview_uses_the_same_one_line_error_for_a_bad_custom_address()
    {
        await using var c = await TestClient.Start();
        var bad = await c.PostRaw("api/op/lm/unify/preview", new { ip = "not-an-ip" });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("valid address, like 192.168.1.69", await bad.Content.ReadAsStringAsync());
    }

    [Fact]
    public void The_web_UI_puts_Custom_IP_last_in_every_cab_and_LM_address_dropdown()
    {
        string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
        var js = Asset("app.js").Replace("\r\n", "\n");
        var home = Asset("home.js").Replace("\r\n", "\n");
        var css = Asset("app.css");
        var en = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
        Assert.Contains("const CUSTOM_IP = \"__custom__\"", js);
        Assert.Contains("function fillIpPicker(", js);
        Assert.Contains("function isIPv4(", js);
        Assert.Contains("That isn't a valid address, like 192.168.1.69.", js);
        Assert.Contains("placeholder: placeholder || \"192.168.1.69\"", js);
        Assert.Contains("k.kind !== \"current\"", js);
        Assert.Contains("fillLanSelect($(\"#lanip\")", js);
        Assert.Contains("fillIpPicker(pcbSel,", js);
        Assert.Contains("fillIpPicker(lmSel,", js);
        Assert.Contains("id: \"lmipchoice\"", js);
        Assert.DoesNotContain("Type an address instead", js);
        Assert.Contains("fillIpPicker($(\"#h-lmipsel\")", home);
        Assert.Contains("ipPickerValue($(\"#h-lmipsel\"))", home);
        Assert.Contains(".ippick", css);
        Assert.Equal("Custom IP…", en["common.custom_ip"]);
        Assert.Equal("That isn't a valid address, like 192.168.1.69.", en["common.that_isnt_a_valid_address"]);
    }
}
