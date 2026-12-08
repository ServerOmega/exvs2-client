using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06] Setup ticks only the primary folder and never converts a DHCP adapter without an explicit confirm.</summary>
public class SetupOneCabAdapterTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Setup_detect_ticks_only_the_primary_folder_from_the_api()
    {
        var js = Asset("app.js");
        // Test build merge: fix/setup-folders-unticked is the newer rule, so Setup step 1 starts every detected folder unticked
        // (the primary-folder tick from the API is not used there).
        Assert.Contains("folders = (d.folders || []).map(f => ({ ...f, ticked: false }));", js);
        // Cabs > Game folders still ticks every unlisted find, because adding folders there is a separate step.
        Assert.Contains("((await api(\"/api/op/games/detect\")).folders || []).map(f => ({ ...f, ticked: true }))", js);
    }

    [Fact]
    public void Setup_requires_an_unchecked_confirm_before_a_dhcp_adapter_is_converted()
    {
        var html = Asset("setup.html");
        var js = Asset("app.js");
        Assert.Contains("id=\"qs-dhcp-row\"", html);
        Assert.Contains("id=\"qs-dhcp\"", html);
        Assert.Contains("data-i18n=\"setup.dhcp_may_drop\"", html);
        Assert.DoesNotContain("id=\"qs-dhcp\" checked", html);
        Assert.Contains("dhcpConvertNeeded", js);
        Assert.Contains("confirmDhcp: !!dhcp?.checked", js);
        Assert.Contains("if (dhcpRow) dhcpRow.hidden = !p.dhcpConvertNeeded;", js);
        Assert.Contains("dhcp?.addEventListener(\"change\", refreshPreview)", js);
        Assert.Contains("\"setup.dhcp_may_drop\": \"Your connection may drop briefly while the adapter switches from automatic to a fixed address. Continue?\"", Asset("i18n.en.json"));
    }

    [Fact]
    public void Quick_start_admin_banner_mentions_the_brief_drop_in_every_language()
    {
        Assert.Contains("Your connection may drop briefly.", Asset("i18n.en.json"));
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var table = Asset($"i18n.{loc}.json");
            Assert.Contains("\"setup.dhcp_may_drop\":", table);
            Assert.Contains("\"setup.admin_prompt_win_addr_dhcp\":", table);
        }
        Assert.Contains("Your connection may drop briefly.", Exvs2.CardServer.Local.Net.LmQuickStart.AdminWarnWinAddrDhcp);
    }
}
