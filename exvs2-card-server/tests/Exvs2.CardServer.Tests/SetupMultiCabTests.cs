using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-21] Setup Game folders: detect sibling _P2.._Pn cabs, assign seat / LAN IP / matchmaking server, preview first.</summary>
public class SetupMultiCabTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    internal static void WriteSeat(string folder, int seat)
    {
        var storage = new JsonObject
        {
            [TestModeFile.NetworkIdKey] = new JsonObject { ["type"] = "int", ["value"] = seat - 1 },
        };
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["format_version"] = 1, ["storage"] = storage }.ToJsonString());
        Directory.CreateDirectory(Path.Combine(folder, "29"));
        File.WriteAllBytes(Path.Combine(folder, "29", "testmode_pcb.json"), TestModeFile.Pack(1, body, Array.Empty<byte>()));
    }


    // [2026-12-03] Setup's game folder step adds the primary cab (Quick start). Sibling _P2.._Pn folders are listed
    // but stay unticked unless the player ticks them. The cab number / address map, "create more cab folders" and
    // Multi-cab IPs live on Cabs only; Setup links there.
    [Fact]
    public void Setup_folder_step_adds_sibling_cabs_and_links_to_cabs_for_the_rest()
    {
        var html = Asset("setup.html");
        var js = Asset("app.js");
        var step = html[html.IndexOf("data-step=\"folder\"", StringComparison.Ordinal)..html.IndexOf("data-step=\"card\"", StringComparison.Ordinal)];
        Assert.Contains("_P2", step);
        Assert.Contains("href=\"/cabs#folders\"", step);
        Assert.Contains("href=\"/cabs#ips\"", step);
        Assert.Contains("href=\"/settings#lmsec\"", step);
        Assert.Contains("id=\"qs-ready\"", step);
        Assert.DoesNotContain("id=\"s-cabmap\"", html);
        Assert.DoesNotContain("function mountSetupGameCabs", js);
        Assert.Contains("api(\"/api/op/lm/quick/apply\"", js);
        Assert.True(SetupWizard.Steps.Single(s => s.Id == "folder").Optional);
    }

    const string CabsAdminWarning =
        "Turning Multi-cab IPs On or Off needs administrator rights. Windows shows one admin (UAC) prompt each time. If you cancel the prompt, nothing changes. The rest of the Client does not need admin, so don't run it as administrator.";

    [Fact]
    public void Cabs_page_keeps_the_multi_cab_admin_warning()
    {
        Assert.Contains(CabsAdminWarning, Asset("cabs.html"));
        Assert.DoesNotContain("id=\"s-ipadmin\"", Asset("setup.html"));
    }

    [Fact]
    public async Task Siblings_endpoint_lists_existing_Pn_folders_and_skips_empty_or_invalid_paths()
    {
        await using var c = await TestClient.Start();
        var root = Path.Combine(c.Dir, "Games");
        var main = BindsFixtures.Folder(root, "EXVS2IB_V29", snow: false);
        BindsFixtures.Folder(root, "EXVS2IB_V29_P2", snow: false);
        BindsFixtures.Folder(root, "EXVS2IB_V29_P3", snow: false);
        Directory.CreateDirectory(Path.Combine(root, "EXVS2IB_V29_P4")); // empty, ignored
        await c.Post("api/op/games/add", new { path = main, name = "EXVS2IB_V29", devMenu = "0", hook = "0" });

        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/games/siblings", new { folder = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/games/siblings", new { path = "relative/EXVS2IB_V29" })).StatusCode);

        var r = await c.Post("api/op/games/siblings", new { path = main });
        Assert.Equal(2, r["unlisted"]!.GetValue<int>());
        var names = r["found"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "EXVS2IB_V29", "EXVS2IB_V29_P2", "EXVS2IB_V29_P3" }, names);
        Assert.True(r["found"]![0]!["listed"]!.GetValue<bool>());
        Assert.False(r["found"]![1]!["listed"]!.GetValue<bool>());
        // same result when asking by the listed folder's id or from a sibling path
        var byId = await c.Post("api/op/games/siblings", new { path = r["found"]![0]!["id"]!.GetValue<string>() });
        Assert.Equal(names, byId["found"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
        var fromP2 = await c.Post("api/op/games/siblings", new { path = Path.Combine(root, "EXVS2IB_V29_P2") });
        Assert.Equal(names, fromP2["found"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Preview_and_apply_set_seat_and_ip_and_games_list_includes_lan_choices_and_ip_warnings()
    {
        await using var c = await TestClient.Start();
        var root = Path.Combine(c.Dir, "Games");
        var a = BindsFixtures.Folder(root, "EXVS2IB_V29", snow: false);
        var b = BindsFixtures.Folder(root, "EXVS2IB_V29_P2", snow: false);
        WriteSeat(a, 1); WriteSeat(b, 2);
        var fa = await c.Post("api/op/games/add", new { path = a, name = "Cab 1", devMenu = "0", hook = "0" });
        var fb = await c.Post("api/op/games/add", new { path = b, name = "Cab 2", devMenu = "0", hook = "0" });

        var list = await c.Get("api/op/games");
        Assert.NotNull(list["lanChoices"]);
        Assert.NotNull(list["matchServers"]);
        Assert.NotNull(list["ipChecks"]);
        // fixture config.ini has no cab IP, so IpCheck warns (message never includes an address)
        var warn = list["ipChecks"]!["Cab 1"]!.ToJsonString();
        Assert.Contains("no cab (PCB) IP", warn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("127.0.0.1", warn);

        var p = await c.Post("api/op/games/preview", new { name = fa["id"]!.GetValue<string>(), edit = new { terminal = 1, pcbIp = "10.0.0.11" } });
        Assert.False(string.IsNullOrEmpty(p["id"]?.GetValue<string>()));
        Assert.Contains(p["rows"]!.AsArray(), r => (r!["setting"]?.GetValue<string>() ?? "").Contains("IpAddress") && r["after"]!.GetValue<string>() == "10.0.0.11");
        var applied = await c.Post("api/op/games/apply", new { id = p["id"]!.GetValue<string>() });
        Assert.True(applied["ok"] is null || applied["ok"]!.GetValue<bool>());

        var p2 = await c.Post("api/op/games/preview", new { name = fb["id"]!.GetValue<string>(), edit = new { terminal = 2, pcbIp = "10.0.0.11" } });
        await c.Post("api/op/games/apply", new { id = p2["id"]!.GetValue<string>() });
        var after = await c.Get("api/op/games");
        var cab1 = after["folders"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == "Cab 1")!;
        var cab2 = after["folders"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == "Cab 2")!;
        Assert.Equal(1, cab1["terminal"]!.GetValue<int>());
        Assert.Equal("10.0.0.11", cab1["pcbIp"]!.GetValue<string>());
        Assert.Equal("10.0.0.11", cab2["pcbIp"]!.GetValue<string>());
        var dup = after["ipChecks"]!["Cab 2"]!.ToJsonString() + after["ipChecks"]!["Cab 1"]!.ToJsonString();
        Assert.Contains("same cab (PCB) IP", dup, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10.0.0.11", after["ipChecks"]!.ToJsonString());
        // message never includes the address itself; wording uses an apostrophe that ToJsonString may escape
        Assert.Contains("address of this PC", dup, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Docs screenshots only: EXVS2_SETUP_MULTICAB_SHOTS=&lt;folder&gt; serves Setup on the Game folders step with invented multi-cab data.</summary>
public sealed class SetupMultiCabScreenshotHarness
{
    [Fact]
    public async Task Serve_SetupGames_ForMultiCabScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_SETUP_MULTICAB_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        await using var c = await TestClient.Start();
        c.Rt.Settings.Name = "Sample Arcade";
        var root = Path.Combine(c.Dir, "Games");
        var names = new[] { "EXVS2IB_V29", "EXVS2IB_V29_P2", "EXVS2IB_V29_P3", "EXVS2IB_V29_P4" };
        var ips = new[] { "10.0.0.11", "10.0.0.12", "10.0.0.13", "10.0.0.14" };
        for (var i = 0; i < names.Length; i++)
        {
            var path = BindsFixtures.Folder(root, names[i], snow: false);
            var ini = File.ReadAllText(Path.Combine(path, "config.ini"));
            if (!ini.Contains("IpAddress=")) ini = ini.Replace("[config]\r\n", "[config]\r\nIpAddress=" + ips[i] + "\r\n");
            File.WriteAllText(Path.Combine(path, "config.ini"), ini);
            SetupMultiCabTests.WriteSeat(path, i + 1);
            await c.Post("api/op/games/add", new { path, name = "Cab " + (i + 1), devMenu = "0", hook = "0" });
            var id = (await c.Get("api/op/games"))["folders"]!.AsArray().First(x => x!["name"]!.GetValue<string>() == "Cab " + (i + 1))!["id"]!.GetValue<string>();
            var pv = await c.Post("api/op/games/preview", new { name = id, edit = new { terminal = i + 1, pcbIp = ips[i] } });
            if (!string.IsNullOrEmpty(pv["id"]?.GetValue<string>())) await c.Post("api/op/games/apply", new { id = pv["id"]!.GetValue<string>() });
        }
        await c.Post("api/op/setup/progress", new { step = "games", done = new[] { "name", "import", "pictures", "match", "lm", "patches" } });
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 9000 && !File.Exists(done); i++) await Task.Delay(100);
    }
}
