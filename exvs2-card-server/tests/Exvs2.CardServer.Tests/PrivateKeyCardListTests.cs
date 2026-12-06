using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24] Private key rename/visibility (EXV-13) and My card sign-in cleanup (EXV-15).</summary>
public class PrivateKeyCardListTests
{
    static string Text(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);

    [Fact]
    public void Private_key_button_is_shown_only_when_the_server_uses_one()
    {
        var js = Text("app.js");
        Assert.Contains("function showPrivateKeyButton(s)", js);
        Assert.Contains("s.keyMode === \"legacy-only\"", js);
        Assert.Contains("st === \"shared\"", js);
        Assert.Contains("st === \"needs-shared-secret\"", js);
        Assert.Contains("if (showPrivateKeyButton(s)) add(\"Private key\"", js);
        Assert.DoesNotContain("act(\"Advanced: shared secret\"", js);
        Assert.Contains("<h2>Private key for ", Text("servers.html"));
        Assert.Contains("Private key (write-only)", Text("servers.html"));
        Assert.Contains("Change server, invite code or private key", Text("settings.html"));
    }

    [Fact]
    public void Sign_in_list_hides_removed_cabs_and_forgets_with_confirm()
    {
        var js = Text("app.js");
        Assert.Contains("Show \" + removedN + \" from removed cabs", js);
        Assert.Contains("text: \"Forget cards from removed cabs\"", js);
        Assert.Contains("/api/card/forget", js);
        Assert.Contains("removedCabs: true", js);
        Assert.Contains("Cab files are not changed.", js);
        Assert.Contains("The card itself stays on this Client", js);
        Assert.DoesNotContain("c.recent ? el(\"button\", { type: \"button\", class: \"ghost small pick-forget\"", js);
        Assert.Contains("class: \"ghost small pick-forget\", text: \"Forget\"", js);
    }

    [Fact]
    public async Task Choices_marks_removed_cab_cards_and_forget_drops_only_the_sign_in_list()
    {
        var c = await TestClient.Start();
        var f = new LegacyFixture();
        await using var _c = c;
        using var _f = f;
        var a = FakeCard.Make(4201);
        var p5 = FakeCard.Make(4205);
        f.AddCard(a, "PILOT4201", 1, 0, battles: 0);
        f.AddCard(p5, "PILOT4205", 1, 0, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });

        GameFolder MakeCab(string name, FakeCard card)
        {
            var game = Path.Combine(c.Dir, name);
            Directory.CreateDirectory(game);
            File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), new byte[64]);
            File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\nServer=127.0.0.1:28080\n");
            File.WriteAllText(Path.Combine(game, "card.ini"), $"[card]\r\naccessCode={card.AccessCode}\r\nchipId={card.ChipId}\r\n");
            c.Rt.Games.Add(game, name);
            return new GameFolder(game, File.ReadAllText(Path.Combine(game, "card.ini")));
        }

        var cabA = MakeCab("EXVS2IB_V29", a);
        var cabP5 = MakeCab("EXVS2IB_V29_P5", p5);
        var swap = new CardSwapper(c.Data, () => c.Rt.Games.List(), new CabRunningCheck());
        var savedA = swap.AddCurrent(c.Rt.Games.List().First(g => g.Name == "EXVS2IB_V29").Id, null);
        var savedP5 = swap.AddCurrent(c.Rt.Games.List().First(g => g.Name == "EXVS2IB_V29_P5").Id, null);

        c.Rt.Games.Remove(c.Rt.Games.List().First(g => g.Name == "EXVS2IB_V29_P5").Id);

        var json = await (await c.Http.GetAsync("api/card/choices")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(a.AccessCode, json);
        Assert.DoesNotContain(p5.AccessCode, json);
        Assert.DoesNotContain(a.ChipId, json);
        Assert.DoesNotContain(p5.ChipId, json);
        Assert.DoesNotContain(savedA.Id, json);
        Assert.DoesNotContain(savedP5.Id, json);
        var node = JsonNode.Parse(json)!;
        Assert.Contains(node["saved"]!.AsArray(), x => x!["label"]!.GetValue<string>() == savedP5.Label && x["fromRemovedCab"]!.GetValue<bool>());
        Assert.Contains(node["saved"]!.AsArray(), x => x!["label"]!.GetValue<string>() == savedA.Label && !x["fromRemovedCab"]!.GetValue<bool>());
        Assert.Contains(node["folders"]!.AsArray(), x => x!["name"]!.GetValue<string>() == "EXVS2IB_V29");
        Assert.DoesNotContain(node["folders"]!.AsArray(), x => x!["name"]!.GetValue<string>() == "EXVS2IB_V29_P5");

        var forget = await c.Post("api/card/forget", new { masked = savedP5.Masked, label = savedP5.Label });
        Assert.True((int)forget["forgotten"]! >= 1);
        var after = JsonNode.Parse(await (await c.Http.GetAsync("api/card/choices")).Content.ReadAsStringAsync())!;
        Assert.DoesNotContain(after["saved"]!.AsArray(), x => x!["label"]!.GetValue<string>() == savedP5.Label);
        Assert.Contains(after["saved"]!.AsArray(), x => x!["label"]!.GetValue<string>() == savedA.Label);
        Assert.Equal(cabP5.Ini, File.ReadAllText(Path.Combine(cabP5.Path, "card.ini")));
        Assert.Equal(cabA.Ini, File.ReadAllText(Path.Combine(cabA.Path, "card.ini")));
        Assert.NotEmpty(c.Rt.Server!.Context.Cards.FindByAccessCode(p5.AccessCode));
        Assert.NotEmpty(c.Rt.Server!.Context.Cards.FindByAccessCode(a.AccessCode));
    }

    [Fact]
    public async Task Bulk_forget_removed_cabs_leaves_current_cabs_and_the_card_db()
    {
        var c = await TestClient.Start();
        var f = new LegacyFixture();
        await using var _c = c;
        using var _f = f;
        var a = FakeCard.Make(4301);
        var p5 = FakeCard.Make(4305);
        f.AddCard(a, "PILOT4301", 1, 0, battles: 0);
        f.AddCard(p5, "PILOT4305", 1, 0, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });

        void MakeCab(string name, FakeCard card)
        {
            var game = Path.Combine(c.Dir, name);
            Directory.CreateDirectory(game);
            File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), new byte[64]);
            File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\nServer=127.0.0.1:28080\n");
            File.WriteAllText(Path.Combine(game, "card.ini"), $"[card]\r\naccessCode={card.AccessCode}\r\nchipId={card.ChipId}\r\n");
            c.Rt.Games.Add(game, name);
        }

        MakeCab("EXVS2IB_V29", a);
        MakeCab("EXVS2IB_V29_P5", p5);
        var swap = new CardSwapper(c.Data, () => c.Rt.Games.List(), new CabRunningCheck());
        swap.AddCurrent(c.Rt.Games.List().First(g => g.Name == "EXVS2IB_V29").Id, null);
        var savedP5 = swap.AddCurrent(c.Rt.Games.List().First(g => g.Name == "EXVS2IB_V29_P5").Id, null);
        var p5Ini = File.ReadAllText(Path.Combine(c.Dir, "EXVS2IB_V29_P5", "card.ini"));
        c.Rt.Games.Remove(c.Rt.Games.List().First(g => g.Name == "EXVS2IB_V29_P5").Id);

        var r = await c.Post("api/card/forget", new { removedCabs = true });
        Assert.True((int)r["forgotten"]! >= 1);
        var after = JsonNode.Parse(await (await c.Http.GetAsync("api/card/choices")).Content.ReadAsStringAsync())!;
        Assert.DoesNotContain(after["saved"]!.AsArray(), x => x!["label"]!.GetValue<string>() == savedP5.Label);
        Assert.All(after["saved"]!.AsArray(), x => Assert.False(x!["fromRemovedCab"]!.GetValue<bool>()));
        Assert.Equal(p5Ini, File.ReadAllText(Path.Combine(c.Dir, "EXVS2IB_V29_P5", "card.ini")));
        Assert.NotEmpty(c.Rt.Server!.Context.Cards.FindByAccessCode(p5.AccessCode));
    }

    [Fact]
    public async Task Forget_hides_a_vault_or_cab_card_from_sign_in_and_leaves_card_data()
    {
        var c = await TestClient.Start();
        var f = new LegacyFixture();
        await using var _c = c;
        using var _f = f;
        var identVault = CardIdentity.Generate();
        var identCab = CardIdentity.Generate();
        var vaultCard = new FakeCard(identVault.AccessCode, identVault.ChipId);
        var cabCard = new FakeCard(identCab.AccessCode, identCab.ChipId);
        f.AddCard(vaultCard, "PILOT4401", 1, 0, battles: 0);
        f.AddCard(cabCard, "PILOT4402", 1, 0, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        c.Rt.Games.Vault.Remember(identVault, CardVault.Sources.Backup, label: "Imported A");

        var game = Path.Combine(c.Dir, "EXVS2IB_V29");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), new byte[64]);
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\nServer=127.0.0.1:28080\n");
        identCab.WriteFolder(game);
        var ini = File.ReadAllText(Path.Combine(game, "card.ini"));
        var added = c.Rt.Games.Add(game, "EXVS2IB_V29");
        c.Rt.Games.SetUseClientCard(added.Id, false);
        c.Rt.Games.Vault.Remember(identCab, CardVault.Sources.GameFolder, label: "EXVS2IB_V29 game folder card", cab: "EXVS2IB_V29");

        var before = JsonNode.Parse(await (await c.Http.GetAsync("api/card/choices")).Content.ReadAsStringAsync())!;
        Assert.Contains(before["saved"]!.AsArray(), x => x!["masked"]!.GetValue<string>() == identVault.Masked);
        Assert.Contains(before["cabs"]!.AsArray(), x => x!["masked"]!.GetValue<string>() == identCab.Masked);

        var forgetVault = await c.Post("api/card/forget", new { masked = identVault.Masked, label = "Imported A" });
        Assert.True((int)forgetVault["forgotten"]! >= 1);
        var mid = JsonNode.Parse(await (await c.Http.GetAsync("api/card/choices")).Content.ReadAsStringAsync())!;
        Assert.DoesNotContain(mid["saved"]!.AsArray(), x => x!["masked"]!.GetValue<string>() == identVault.Masked);
        Assert.Contains(c.Rt.Games.Vault.List(), v => v.Masked == identVault.Masked && v.HiddenFromSignIn);
        Assert.DoesNotContain(c.Rt.Games.Vault.List(includeArchived: true), v => v.Masked == identVault.Masked && v.Archived);

        var forgetCab = await c.Post("api/card/forget", new { masked = identCab.Masked, label = "EXVS2IB_V29 game folder card" });
        Assert.True((int)forgetCab["forgotten"]! >= 1);
        var after = JsonNode.Parse(await (await c.Http.GetAsync("api/card/choices")).Content.ReadAsStringAsync())!;
        Assert.DoesNotContain(after["cabs"]!.AsArray(), x => x!["masked"]!.GetValue<string>() == identCab.Masked);
        Assert.DoesNotContain(after["saved"]!.AsArray(), x => x!["masked"]!.GetValue<string>() == identCab.Masked);
        Assert.Equal(ini, File.ReadAllText(Path.Combine(game, "card.ini")));
        Assert.NotEmpty(c.Rt.Server!.Context.Cards.FindByAccessCode(vaultCard.AccessCode));
        Assert.NotEmpty(c.Rt.Server!.Context.Cards.FindByAccessCode(cabCard.AccessCode));
        Assert.Contains(c.Rt.Games.Vault.List(), v => v.Masked == identCab.Masked && v.HiddenFromSignIn);

        var login = await c.Post("api/card/login", new { accessCode = vaultCard.AccessCode });
        Assert.True((bool)login["ok"]!);
        var back = JsonNode.Parse(await (await c.Http.GetAsync("api/card/choices")).Content.ReadAsStringAsync())!;
        Assert.Contains(back["saved"]!.AsArray(), x => x!["masked"]!.GetValue<string>() == identVault.Masked);
        Assert.DoesNotContain(back["saved"]!.AsArray(), x => x!["masked"]!.GetValue<string>() == identCab.Masked);
        Assert.DoesNotContain(back["cabs"]!.AsArray(), x => x!["masked"]!.GetValue<string>() == identCab.Masked);
    }

    private readonly record struct GameFolder(string Path, string Ini);
}
