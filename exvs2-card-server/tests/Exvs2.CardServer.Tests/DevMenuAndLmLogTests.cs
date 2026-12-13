using System.Text;
using Exvs2.CardServer.Local.Lm;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] Full dev menu checkbox on Game folders; LM log lines carry no LAN addresses.</summary>
public class DevMenuAndLmLogTests
{
    [Fact]
    public async Task Game_folders_report_dev_menu_support_and_the_page_has_the_checkbox_and_warnings()
    {
        await using var c = await TestClient.Start();
        var a = ParityFixtures.GameFolder(c.Dir, "WITHDLL");
        File.WriteAllBytes(Path.Combine(a, "bngrw.dll"), Encoding.ASCII.GetBytes("MZ\0\0EnableFullDevMenu\0devmenu\0"));
        var b = ParityFixtures.GameFolder(c.Dir, "NODLL");
        await c.Post("api/op/games/add", new { path = a, name = "WITHDLL" });
        await c.Post("api/op/games/add", new { path = b, name = "NODLL" });
        var json = (await c.Get("api/op/games")).ToJsonString();
        Assert.Contains("\"dllSupportsDevMenu\":true", json);
        Assert.Contains("\"dllSupportsDevMenu\":null", json);
        Assert.Contains("\"fullDevMenu\":false", json);
        var js = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("app.js")!);
        Assert.Contains("e.fullDevMenu = devmenu.checked", js);
        Assert.Contains("option #6", js);
        Assert.Contains("wanMatchingGroupId", js);
    }

    [Fact(Skip = "Replaced by CabsFaceliftTests: pins the cab table, hint copy and tabs the 2026-12-13 Cabs facelift replaced")]
    public void Cabs_page_uses_the_same_folder_settings_panel()
    {
        var cabs = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("cabs.html")!);
        var games = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("games.html")!);
        var js = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("app.js")!);
        var pj = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("parity.js")!);
        var css = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("app.css")!);
        // [2026-11-28] cab settings open in a dialog on both pages (no inline #folders list any more)
        Assert.DoesNotContain("id=\"folders\"", cabs);
        Assert.Contains("id=\"preview\"", cabs);
        Assert.Contains("id=\"preview\"", games);
        Assert.Contains("function bindFolderSettings", js);
        Assert.Contains("bindFolderSettings({ modal: true", pj);
        Assert.Contains("Dev menu", js);
        Assert.Contains("Full dev menu", js);
        Assert.Contains("Preview Changes and Save", js);
        Assert.Contains("Input latency", js);
        Assert.Contains("keyDelay", js);
        Assert.Contains("Dev menu options", js);
        Assert.Contains("e.keyDelay = +keyDelay.value", js);
        Assert.Contains("main>.row{margin-bottom:14px}", css);
        var hook = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("settings.html")!);
        Assert.Contains("Restore original exe", hook);
        Assert.Contains("bak-original", hook);
        Assert.Contains("originalBackupName", js);
        Assert.Contains("created automatically in this folder before the first patch is applied", js);
    }

    [Fact]
    public void Lm_log_text_hides_addresses()
    {
        Assert.Equal("LM at (address hidden) and hub (address hidden)", LmModule.NoAddresses("LM at 192.168.1.245 and hub 10.0.0.2:48100"));
        var warn = LmLanPick.DisagreeWarn(new[] { new LmFolderLan("192.168.1.21", "192.168.1.245", "A"), new LmFolderLan("192.168.1.22", "10.10.0.3", "B") },
            System.Net.IPAddress.Parse("192.168.1.245"));
        Assert.Contains("A, B", warn);
        Assert.DoesNotContain("192.168", warn); Assert.DoesNotContain("10.10", warn);
    }
}
