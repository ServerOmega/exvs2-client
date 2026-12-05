using System.Net;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Web;
using Xunit;
using static Exvs2.CardServer.Tests.ClientAutoNetworkTests;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-03] Only the folders ticked to launch with Play count for the single-IP decision, the LM start and the health check,
/// and Fix / Set up never rewrite an unticked folder (the user's second cab with its own addresses).</summary>
public class SingleIpTickedOnlyTests
{
    static IPAddress Ip(string s) => IPAddress.Parse(s);

    static string Snapshot(string game) =>
        File.ReadAllText(Path.Combine(game, "config.ini")) + File.ReadAllText(Path.Combine(game, "lmnfig.ini"))
        + (File.Exists(Path.Combine(game, "SnowLauncher.ini")) ? File.ReadAllText(Path.Combine(game, "SnowLauncher.ini")) : "");

    [Fact]
    public void An_unticked_folder_does_not_count_as_a_second_cab_for_the_shared_address()
    {
        var lan = Ip("192.168.1.245");
        var ticked = new LmFolderLan("192.168.1.245", "192.168.1.245", "Test", Play: true);
        var unticked = new LmFolderLan("192.168.1.69", "192.168.1.245", "V29", Play: false);
        Assert.True(LmModule.IsSharedCabAddress(lan, new[] { ticked, unticked }));
        // both ticked = two cabs, never shared
        Assert.False(LmModule.IsSharedCabAddress(lan, new[] { ticked, unticked with { Play = true } }));
        // nothing ticked: none count, even a lone folder that would otherwise be Single IP
        Assert.False(LmModule.IsSharedCabAddress(lan, new[] { ticked with { Play = false } }));
        Assert.False(LmModule.IsSharedCabAddress(lan, new[] { ticked with { Play = false }, unticked }));
    }

    [Fact]
    public void The_pick_keeps_the_shared_address_when_the_other_folder_is_unticked()
    {
        var nic = new[] { new LmLanCandidate("eth0", Ip("192.168.1.245"), 24, true, true, false, 0, "Ethernet"), new LmLanCandidate("eth0", Ip("192.168.1.69"), 24, false, true, false, 1, "Ethernet") };
        var folders = new[]
        {
            new LmFolderLan("192.168.1.245", "192.168.1.245", "Test", true),
            new LmFolderLan("192.168.1.69", "192.168.1.245", "V29", false),
        };
        var r = LmLanPick.Choose("192.168.1.245", nic, folders);
        Assert.Equal(Ip("192.168.1.245"), r.Address);
        Assert.Null(r.Ignored);
        Assert.Equal(Ip("192.168.1.245"), LmLanPick.Choose("auto", nic, folders).Address);
    }

    [Fact]
    public void Choose_and_disagree_count_only_ticked_folders()
    {
        var nic = new[] { new LmLanCandidate("eth0", Ip("192.168.1.245"), 24, true, true, false, 0, "Ethernet"), new LmLanCandidate("eth0", Ip("192.168.1.69"), 24, false, true, false, 1, "Ethernet") };
        var tickedAgree = new[]
        {
            new LmFolderLan("192.168.1.245", "192.168.1.245", "Test", true),
            new LmFolderLan("192.168.1.69", "10.10.0.3", "V29", false),   // different LM IP, but unticked
        };
        var r = LmLanPick.Choose("auto", nic, tickedAgree);
        Assert.Empty(r.Disagree);
        Assert.Equal(Ip("192.168.1.245"), r.Address);
        Assert.Null(r.Ignored);

        var twoTickedDisagree = new[]
        {
            new LmFolderLan("192.168.1.245", "192.168.1.245", "Test", true),
            new LmFolderLan("192.168.1.71", "192.168.1.69", "V29_P2", true),
            new LmFolderLan("192.168.1.69", "10.10.0.3", "V29", false),
        };
        var d = LmLanPick.Choose("auto", nic, twoTickedDisagree);
        Assert.Equal(2, d.Disagree.Count);
        Assert.DoesNotContain(d.Disagree, f => f.Name == "V29");

        // none ticked: none count, so a saved shared address is not treated as a cab clash
        var none = tickedAgree.Select(f => f with { Play = false }).ToArray();
        var n = LmLanPick.Choose("192.168.1.245", nic, none);
        Assert.Equal(LmLanPickKind.Manual, n.Kind);
        Assert.Null(n.Ignored);
        Assert.Empty(n.Disagree);
        Assert.False(LmLanPick.IsCabAddress("192.168.1.245", none));
    }

    [Fact]
    public void Health_counts_only_ticked_folders_for_single_ip()
    {
        var adapters = new[] { new LmLanCandidate("eth0", Ip("192.168.1.245"), 24, true, true, false, 0, "Ethernet") };
        var folders = new[]
        {
            new LmHealthFolder("Test", "192.168.1.245", "192.168.1.245", "127.0.0.1:28080", 1, true, null, Play: true),
            new LmHealthFolder("V29", "192.168.1.69", "192.168.1.245", "127.0.0.1:28080", 1, true, null, Play: false),
        };
        var snap = new LmHealthSnapshot(true, "127.0.0.1:28080", LmMode.Local, LmState.Running, "192.168.1.245", false, 1, true, null,
            DateTimeOffset.UnixEpoch.AddMinutes(5), null, null, SharedIpReuse: true, ShareHookMissing: false);
        var r = LmHealthCheck.Run(folders, adapters, snap);
        Assert.DoesNotContain(r.Items, i => i.Level == LmHealthLevel.Bad);
        Assert.True(r.Ready, string.Join(" | ", r.Items.Select(i => i.Id + "=" + i.Level + ":" + i.Message)));
    }

    [Fact]
    public async Task Fix_rewrites_only_the_ticked_folder_and_leaves_an_unticked_cab_alone()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc { FirewallOpen = true }; Plug(c, pc);
        var test = Folder(c, "Test", "192.168.43.77", "192.168.43.20");     // ticked, needs a fix
        var v29 = Folder(c, "V29", "192.168.43.69", "192.168.43.20");       // unticked: must stay as it is
        c.Rt.Games.Add(test, "Test");
        var e29 = c.Rt.Games.Add(v29, "V29");
        c.Rt.Games.SetLaunchWithPlay(e29.Id, false);
        Lan(c, savedLanIp: "192.168.43.20");
        var before = Snapshot(v29);
        var beforeFiles = Directory.GetFiles(v29).OrderBy(x => x).ToList();

        var res = await c.Post("api/op/lm/quick/fix", new { });
        Assert.NotNull(res["message"]);

        Assert.Equal(before, Snapshot(v29));
        Assert.Equal(beforeFiles, Directory.GetFiles(v29).OrderBy(x => x).ToList());   // not even a backup written
        Assert.Equal("192.168.43.20", Ini(test, "config.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(test, "lmnfig.ini", "IpAddress"));
    }

    [Fact]
    public async Task Single_ip_state_and_the_checkbox_follow_the_ticked_folders()
    {
        await using var c = await TestClient.Start();
        Plug(c, new Pc());
        c.Rt.Games.Add(Folder(c, "Test", "192.168.43.20", "192.168.43.20"), "Test");
        var e = c.Rt.Games.Add(Folder(c, "V29", "192.168.43.69", "192.168.43.20"), "V29");
        c.Rt.Games.SetLaunchWithPlay(e.Id, false);
        Assert.Single(ClientLmQuickStart.PlayFolders(c.Rt));
        var st = await c.Get("api/status");
        Assert.True(st["lm"]!["oneCab"]!.GetValue<bool>());
        Assert.True(st["lm"]!["singleIp"]!.GetValue<bool>());
        c.Rt.Games.SetLaunchWithPlay(e.Id, true);
        Assert.Equal(2, ClientLmQuickStart.PlayFolders(c.Rt).Count);
    }

    [Fact]
    public async Task The_disagree_banner_ignores_an_unticked_folder_and_unify_leaves_it_alone()
    {
        await using var c = await TestClient.Start();
        Plug(c, new Pc());
        var test = Folder(c, "Test", "192.168.43.20", "192.168.43.20");
        var v29 = Folder(c, "V29", "192.168.43.69", "10.10.0.3");   // different LM IP, unticked
        c.Rt.Games.Add(test, "Test");
        var e29 = c.Rt.Games.Add(v29, "V29");
        c.Rt.Games.SetLaunchWithPlay(e29.Id, false);

        var j = System.Text.Json.Nodes.JsonNode.Parse(await c.Http.GetStringAsync("api/op/lm/ips"))!;
        Assert.False(j["disagree"]!.GetValue<bool>());
        var names = j["folders"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("Test", names);
        Assert.DoesNotContain("V29", names);

        c.Rt.Games.SetLaunchWithPlay(e29.Id, true);
        j = System.Text.Json.Nodes.JsonNode.Parse(await c.Http.GetStringAsync("api/op/lm/ips"))!;
        Assert.True(j["disagree"]!.GetValue<bool>());
        Assert.Equal(2, j["folders"]!.AsArray().Count);
        c.Rt.Games.SetLaunchWithPlay(e29.Id, false);

        var local = LmLanPick.Enumerate().Where(LmLanPick.Usable).Select(x => x.Address.ToString()).FirstOrDefault();
        if (local is null) return;
        var before = Snapshot(v29);
        var p = await c.Post("api/op/lm/unify/preview", new { ip = local });
        var ids = p["previews"]!.AsArray().Select(x => x!["id"]!.GetValue<string>()).Where(x => x != "").ToList();
        Assert.DoesNotContain(ids, id => string.Equals(id, e29.Id, StringComparison.OrdinalIgnoreCase) || string.Equals(id, "V29", StringComparison.OrdinalIgnoreCase));
        if (ids.Count == 0) return;
        var res = await c.Post("api/op/lm/unify/apply", new { ip = local, previews = ids });
        Assert.True(res["ok"]!.GetValue<bool>());
        Assert.Equal(before, Snapshot(v29));
    }

    [Fact]
    public async Task The_LM_logs_which_mode_it_started_in()
    {
        var lan = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        if (lan is null) return;
        foreach (var shared in new[] { true, false })
        {
            var data = Path.Combine(Path.GetTempPath(), "exvs2-sipl-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(data, "locks"));
            try
            {
                var feed = new LogFeed();
                await using var lm = new LmModule(data, feed)
                {
                    Folders = () => new[]
                    {
                        new LmFolderLan(shared ? lan.ToString() : "192.0.2.10", lan.ToString(), "Test", true),
                        new LmFolderLan("192.0.2.99", lan.ToString(), "V29", false),   // unticked: ignored
                    },
                    LockDir = Path.Combine(data, "locks"),
                    RelayId = "sip-log-" + shared,
                    WindowsHostOverride = true,
                    Discovery = false,
                };
                await lm.ApplyAsync(new LmSettings { Mode = LmMode.Local, LanIp = lan.ToString(), DetectMs = 0, DiscoveryPort = 0, SessionPort = 0 });
                var all = string.Join(" | ", feed.Since(0).Select(l => l.Source + ":" + l.Text)) + " / " + lm.Status().State + " " + lm.Status().Message;
                var lines = feed.Since(0).Where(l => l.Source == "lm" && l.Text.StartsWith("LM mode:")).ToList();
                var line = lines.FirstOrDefault(); Assert.True(line is not null, all);
                Assert.True(lines.Count == 1, all);
                Assert.Contains(shared ? "shared address" : "separate address", line.Text);
                Assert.Equal(shared, lm.SharesCabAddress);
            }
            finally { try { Directory.Delete(data, true); } catch { } }
        }
    }
}
