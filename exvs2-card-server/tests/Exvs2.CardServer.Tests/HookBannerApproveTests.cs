using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-28] The Play banner for a cab held back by an unknown hook DLL has an Approve button. It uses the
/// same hook-approve route as the Start ticked cabs confirm and stores only the DLL's SHA-256 in data/hook-approved.json.</summary>
public class HookBannerApproveTests
{
    static string Asset(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);

    [Fact]
    public async Task Approve_route_adds_the_current_hook_hash_to_hook_approved_json()
    {
        await using var c = await TestClient.Start();
        var folder = ParityFixtures.GameFolder(Path.Combine(c.Dir, "Games"), "EXVS2IB_BANNER");
        await c.Post("api/op/games/add", new { path = folder, name = "BannerCab" });
        var dll = Path.Combine(folder, ExeFingerprints.HookDllName);
        File.WriteAllBytes(dll, RandomNumberGenerator.GetBytes(64));
        var sha = HookTrust.HashOf(dll)!;
        var hooks = new HookTrust(c.Data);
        Assert.NotNull(hooks.Check(folder));
        Assert.DoesNotContain(sha, hooks.Approved());

        await c.Post("api/op/cabs/hook-approve", new { name = "BannerCab", on = true });

        var saved = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Path.Combine(c.Data, "hook-approved.json")))!;
        Assert.Contains(sha, saved);
        Assert.Null(new HookTrust(c.Data).Check(folder));   // the same DLL now passes; nothing else was stored
        Assert.Single(saved);
    }

    [Fact]
    public void Play_banner_wires_an_Approve_button_to_the_hook_approve_route_in_all_five_languages()
    {
        var app = Asset("app.js");
        Assert.Contains(HookTrust.UnknownPrefix, app);                  // the banner recognises the held-back message
        Assert.Contains("/api/op/cabs/hook-approve", app);
        Assert.Contains("playBanner(r.results", app);                    // the Play button
        Assert.Contains("playBanner([x.result]", Asset("parity.js"));    // the Cabs page row Play
        foreach (var loc in ClientI18n.Locales)
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
            Assert.False(string.IsNullOrWhiteSpace(t["extra.hook_approve_button"]), loc);
            Assert.Contains("{0}", t["extra.hook_approved_press_play"]);
        }
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
        Assert.Contains($"label: \"{en["extra.hook_approve_button"]}\"", app);      // the English text in the code is the i18n source string
    }

    [Fact]
    public void Unknown_holdback_is_the_hook_trust_warning_and_not_a_successful_start()
    {
        Assert.True(HookTrust.IsUnknownHoldback(false, HookTrust.UnknownPrefix + " (SHA-256 abcdef0123456789…). Approve it on the Cabs page only if you know where it came from."));
        Assert.False(HookTrust.IsUnknownHoldback(true, HookTrust.UnknownPrefix + " (should not happen)"));
        Assert.False(HookTrust.IsUnknownHoldback(false, "Not started: the exe is missing."));
        Assert.False(HookTrust.IsUnknownHoldback(false, null));
    }

    [Fact]
    public void Home_offers_to_approve_a_held_back_hook_in_all_five_languages()
    {
        // [2026-12-01] the desktop window is gone; Home's Play results go through playBanner, which offers Approve
        var root = Repo();
        var app = File.ReadAllText(Path.Combine(root, "src", "Exvs2.CardServer", "Web", "wwwroot", "app.js"));
        var home = File.ReadAllText(Path.Combine(root, "src", "Exvs2.CardServer", "Web", "wwwroot", "home.js"));
        Assert.Contains("/api/op/cabs/hook-approve", app);
        Assert.Contains("Approve this hook DLL", app);
        Assert.Contains("playBanner([x.result]", home);
        Assert.Contains("Cabs.Hooks.Approve", File.ReadAllText(Path.Combine(root, "src", "Exvs2.CardServer", "Web", "ClientParity.cs")));
        foreach (var loc in ClientI18n.Locales)
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
            Assert.False(string.IsNullOrWhiteSpace(t["extra.hook_approve_and_start"]), loc);
            Assert.DoesNotContain("{", t["extra.hook_approve_and_start"]);
            Assert.False(string.IsNullOrWhiteSpace(t["common.cancel"]), loc);
        }
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
        Assert.Equal("Approve and start", en["extra.hook_approve_and_start"]);
        Assert.Equal("Cancel", en["common.cancel"]);
    }

    static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent!;
        return d!.FullName;
    }

}
