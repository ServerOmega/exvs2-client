using System.Net;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Item 34 (2026-11-19): the PC's four folders disagreed (V29 192.168.1.245, P2 10.10.0.3, P3 10.10.0.5 not on this PC,
/// P4 10.10.0.3) and Auto took the most common one, an N2N VPN address, while every cab was on 192.168.1.x.
/// Addresses here are made up to match the shape.
/// </summary>
public class LmMixedFoldersTests
{
    static IPAddress Ip(string s) => IPAddress.Parse(s);
    static readonly LmLanCandidate[] Pc =
    {
        new("Ethernet", Ip("192.168.1.10"), 24, true, true, false, 0, "Realtek PCIe GbE Family Controller"),
        new("Ethernet", Ip("192.168.1.245"), 24, true, true, false, 1, "Realtek PCIe GbE Family Controller"),
        new("Ethernet 2", Ip("10.10.0.3"), 24, false, true, false, 2, "TAP-Windows Adapter V9"),
    };
    static readonly LmFolderLan[] Mixed =
    {
        new("192.168.1.21", "192.168.1.245", "EXVS2IB_V29"),
        new("192.168.1.22", "10.10.0.3", "EXVS2IB_V29_P2"),
        new("192.168.1.23", "10.10.0.5", "EXVS2IB_V29_P3"),
        new("192.168.1.24", "10.10.0.3", "EXVS2IB_V29_P4"),
    };

    [Fact]
    public void Mixed_folders_pick_the_lmnfig_address_on_the_cabs_network_not_the_most_common_vpn_one()
    {
        var r = LmLanPick.Choose("auto", Pc, Mixed);
        Assert.Equal(Ip("192.168.1.245"), r.Address);
        Assert.Equal(LmLanPickKind.PreferredLmIni, r.Kind);
        Assert.Equal(4, r.Disagree.Count);
        var warn = LmLanPick.DisagreeWarn(r.Disagree, r.Address);
        foreach (var f in Mixed) { Assert.Contains(f.Name!, warn); Assert.DoesNotContain(f.LmIp!, warn); }   // names only, no addresses in the log
        Assert.DoesNotContain("192.168.1.245", warn);
    }

    [Fact]
    public void Without_an_lmnfig_address_on_the_cabs_network_a_free_address_there_beats_the_vpn()
    {
        var folders = Mixed.Select(f => f with { LmIp = f.LmIp == "192.168.1.245" ? "10.10.0.3" : f.LmIp }).ToArray();
        var r = LmLanPick.Choose("auto", Pc, folders);
        Assert.Equal(LmLanPickKind.SameSubnet, r.Kind);
        Assert.StartsWith("192.168.1.", r.Address!.ToString());
        Assert.DoesNotContain(r.Address.ToString(), folders.Select(f => f.PcbIp));
    }

    [Fact]
    public void Vpn_address_is_used_when_chosen_explicitly_or_when_the_cabs_are_on_it()
    {
        Assert.Equal(Ip("10.10.0.3"), LmLanPick.Choose("10.10.0.3", Pc, Mixed).Address);
        var vpnCabs = new[] { new LmFolderLan("10.10.0.21", "10.10.0.3", "A"), new LmFolderLan("10.10.0.22", "10.10.0.3", "B") };
        var r = LmLanPick.Choose("auto", Pc, vpnCabs);
        Assert.Equal(Ip("10.10.0.3"), r.Address);
        Assert.Empty(r.Disagree);
    }

    [Fact]
    public void Primary_fallback_skips_virtual_adapters()
    {
        var nics = new[]
        {
            new LmLanCandidate("ZeroTier One", Ip("10.147.17.5"), 24, true, true, false, 0, "ZeroTier Virtual Port"),
            new LmLanCandidate("Wi-Fi", Ip("192.168.50.7"), 24, true, true, false, 1, "Intel Wi-Fi 6"),
        };
        Assert.Equal(Ip("192.168.50.7"), LmLanPick.Choose("auto", nics, Array.Empty<LmFolderLan>()).Address);
        Assert.True(LmLanPick.IsVirtual(nics[0]));
        Assert.False(LmLanPick.IsVirtual(nics[1]));
        Assert.True(LmLanPick.IsVirtual(Pc[2]));
    }

    [Fact]
    public void Agreeing_folders_report_no_disagreement()
    {
        var same = Mixed.Select(f => f with { LmIp = "192.168.1.245" }).ToArray();
        Assert.Empty(LmLanPick.Choose("auto", Pc, same).Disagree);
    }

    [Fact]
    public async Task Banner_endpoint_lists_each_folder_and_unify_sets_every_lmnfig_with_backups()
    {
        await using var c = await TestClient.Start();
        var names = new List<string>();
        var lmIps = new[] { "192.168.1.245", "10.10.0.3", "10.10.0.5" };
        for (var i = 0; i < 3; i++)
        {
            var g = Path.Combine(c.Dir, "EXVS2IB_V29" + (i == 0 ? "" : "_P" + (i + 1)));
            Directory.CreateDirectory(g);
            File.WriteAllBytes(Path.Combine(g, "vsac29_Release.exe"), new byte[64]);
            File.WriteAllText(Path.Combine(g, "config.ini"), $"[config]\r\nServer=127.0.0.1:28080\r\nIpAddress=192.168.1.{21 + i}\r\n");
            File.WriteAllText(Path.Combine(g, "lmnfig.ini"), $"[config]\r\nServer=127.0.0.1:28080\r\nIpAddress={lmIps[i]}\r\n");
            names.Add(c.Rt.Games.Add(g, null).Name);
        }
        var r = await c.Http.GetStringAsync("api/op/lm/ips");
        var j = System.Text.Json.Nodes.JsonNode.Parse(r)!;
        Assert.True(j["disagree"]!.GetValue<bool>());
        Assert.Equal(3, j["folders"]!.AsArray().Count);
        Assert.Contains("10.10.0.5", r);

        // An address not on this PC is refused.
        var bad = await c.PostRaw("api/op/lm/unify/preview", new { ip = "203.0.113.9" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("isn't an address on this PC", System.Text.Json.Nodes.JsonNode.Parse(await bad.Content.ReadAsStringAsync())!["message"]!.GetValue<string>());

        // Use 127.0.0.1? Not usable (loopback). Use a real local address of the test machine when there is one.
        var local = LmLanPick.Enumerate().Where(LmLanPick.Usable).Select(x => x.Address.ToString()).FirstOrDefault();
        if (local is null) return;   // no LAN on the test box
        var p = await c.Post("api/op/lm/unify/preview", new { ip = local });
        var ids = p["previews"]!.AsArray().Select(x => x!["id"]!.GetValue<string>()).Where(x => x != "").ToList();
        Assert.Equal(3, ids.Count);
        var res = await c.Post("api/op/lm/unify/apply", new { ip = local, previews = ids });
        Assert.True(res["ok"]!.GetValue<bool>());
        foreach (var n in names)
        {
            var dir = c.Rt.Games.Find(n).Path;
            Assert.Contains($"IpAddress={local}", File.ReadAllText(Path.Combine(dir, "lmnfig.ini")));
            Assert.Single(Directory.GetFiles(dir, "lmnfig.ini.bak-web-*"));
        }
        Assert.False(System.Text.Json.Nodes.JsonNode.Parse(await c.Http.GetStringAsync("api/op/lm/ips"))!["disagree"]!.GetValue<bool>());
    }
}
