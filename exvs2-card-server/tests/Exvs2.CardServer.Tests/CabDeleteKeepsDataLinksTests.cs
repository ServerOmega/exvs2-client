using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-03] Cabs menu Remove must only drop the gamefolders.json entry. It must never
/// delete or unlink a cab's data/mods junction (Windows) or symlink (Linux). Undo links is a
/// separate, confirmed action.
/// </summary>
public class CabDeleteKeepsDataLinksTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
    static string Id(JsonNode n) => (n["id"] ?? n["Id"])!.GetValue<string>();
    static string NameOf(JsonNode n) => (n["name"] ?? n["Name"])!.GetValue<string>();

    static string PrepareLinkedCab(string root, string mainName, string cabName, string marker)
    {
        var main = ParityFixtures.GameFolder(root, mainName);
        var fhm = Path.Combine(main, "data", "x64", "big.fhm2d");
        Directory.CreateDirectory(Path.GetDirectoryName(fhm)!);
        File.WriteAllText(fhm, marker);
        Directory.CreateDirectory(Path.Combine(main, "mods"));
        File.WriteAllText(Path.Combine(main, "mods", "mod_manager.json"), "{}");
        var cab = Path.Combine(root, cabName);
        var svc = new LinkedCabFolders();
        var plan = svc.Preview(main, cab);
        Assert.True(plan.Ok, string.Join("; ", plan.Problems));
        svc.Apply(plan);
        return cab;
    }

    static void AssertDataLinkIntact(string main, string cab, string marker, bool exe = true)
    {
        var linker = new DefaultDirLinker();
        var data = Path.Combine(cab, "data");
        var mods = Path.Combine(cab, "mods");
        Assert.True(LinkedCabFolders.SamePath(linker.TargetOf(data)!, Path.Combine(main, "data")),
            "data link must still point at the main folder");
        Assert.True(LinkedCabFolders.SamePath(linker.TargetOf(mods)!, Path.Combine(main, "mods")),
            "mods link must still point at the main folder");
        var through = Path.Combine(data, "x64", "big.fhm2d");
        Assert.True(File.Exists(through), "game file must still be readable through the data link");
        Assert.Equal(marker, File.ReadAllText(through));
        Assert.Equal(marker, File.ReadAllText(Path.Combine(main, "data", "x64", "big.fhm2d")));
        if (exe) Assert.True(File.Exists(Path.Combine(cab, "vsac29_Release.exe")));
    }

    [Fact]
    public async Task Remove_drops_only_the_list_entry_and_keeps_a_data_link()
    {
        await using var c = await TestClient.Start();
        var root = Path.Combine(c.Dir, "Games");
        const string marker = "keep-this-fhm2d";
        var cabPath = PrepareLinkedCab(root, "EXVS2IB_V29", "EXVS2IB_V29_P2", marker);
        var mainPath = Path.Combine(root, "EXVS2IB_V29");

        var main = await c.Post("api/op/games/add", new { path = mainPath, name = "Cab 1" });
        var cab = await c.Post("api/op/games/add", new { path = cabPath, name = "Cab 2" });
        AssertDataLinkIntact(mainPath, cabPath, marker);

        var removed = await c.Post("api/op/games/remove", new { id = Id(cab) });
        Assert.True(removed["ok"]!.GetValue<bool>());
        Assert.Equal("Cab 2", NameOf(removed));

        Assert.True(Directory.Exists(cabPath));
        AssertDataLinkIntact(mainPath, cabPath, marker);

        var list = (await c.Get("api/op/games"))["folders"]!.AsArray();
        Assert.Contains(list, f => NameOf(f!) == "Cab 1");
        Assert.DoesNotContain(list, f => NameOf(f!) == "Cab 2");

        var json = File.ReadAllText(Path.Combine(c.Data, "gamefolders.json"));
        Assert.Contains("Cab 1", json);
        Assert.DoesNotContain("Cab 2", json);
        Assert.DoesNotContain("EXVS2IB_V29_P2", json);
        Assert.Contains(Id(main), json);
        Assert.DoesNotContain(Id(cab), json);
    }

    [Fact]
    public async Task Remove_missing_drops_only_the_list_entry_and_keeps_a_data_link()
    {
        await using var c = await TestClient.Start();
        var root = Path.Combine(c.Dir, "Games");
        const string marker = "keep-this-fhm2d-missing";
        var cabPath = PrepareLinkedCab(root, "EXVS2IB_V29", "EXVS2IB_V29_P3", marker);
        var mainPath = Path.Combine(root, "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = mainPath, name = "Cab 1" });
        await c.Post("api/op/games/add", new { path = cabPath, name = "Cab 3" });

        File.Delete(Path.Combine(cabPath, "vsac29_Release.exe"));
        AssertDataLinkIntact(mainPath, cabPath, marker, exe: false);

        var batch = await c.Post("api/op/games/remove-missing", new { });
        Assert.True(batch["ok"]!.GetValue<bool>());
        Assert.Equal(1, batch["count"]!.GetValue<int>());
        Assert.Equal("Cab 3", NameOf(batch["removed"]![0]!));

        Assert.True(Directory.Exists(cabPath));
        AssertDataLinkIntact(mainPath, cabPath, marker, exe: false);
        var list = (await c.Get("api/op/games"))["folders"]!.AsArray();
        Assert.Contains(list, f => NameOf(f!) == "Cab 1");
        Assert.DoesNotContain(list, f => NameOf(f!) == "Cab 3");
    }

    [Fact]
    public async Task Undo_links_is_a_separate_confirmed_action_and_does_not_run_by_default()
    {
        await using var c = await TestClient.Start();
        var root = Path.Combine(c.Dir, "Games");
        const string marker = "undo-needs-confirm";
        var cabPath = PrepareLinkedCab(root, "EXVS2IB_V29", "EXVS2IB_V29_P2", marker);
        var mainPath = Path.Combine(root, "EXVS2IB_V29");
        var cab = await c.Post("api/op/games/add", new { path = cabPath, name = "Cab 2" });

        var refused = await c.PostRaw("api/op/linked/undo", new { folder = Id(cab) });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var body = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!;
        Assert.Equal("confirm", body["error"]!.GetValue<string>());
        Assert.Contains("data and mods links", body["message"]!.GetValue<string>());
        Assert.Contains("does not take the cab off the list", body["message"]!.GetValue<string>());
        AssertDataLinkIntact(mainPath, cabPath, marker);

        var undone = await c.Post("api/op/linked/undo", new { folder = Id(cab), confirm = true });
        Assert.True(undone["ok"]!.GetValue<bool>());
        Assert.False(Directory.Exists(Path.Combine(cabPath, "data")));
        Assert.True(File.Exists(Path.Combine(mainPath, "data", "x64", "big.fhm2d")));
        Assert.Equal(marker, File.ReadAllText(Path.Combine(mainPath, "data", "x64", "big.fhm2d")));
        var list = (await c.Get("api/op/games"))["folders"]!.AsArray();
        Assert.Contains(list, f => NameOf(f!) == "Cab 2");
    }

    [Fact]
    public void Pages_offer_Remove_for_linked_cabs_and_keep_Undo_links_as_a_separate_confirmed_action()
    {
        var app = Asset("app.js");
        var multi = Asset("multicab.js");
        var games = Asset("games.html");
        var cabs = Asset("cabs.html");

        var removeFn = app[app.IndexOf("async function removeGameFolder", StringComparison.Ordinal)..];
        removeFn = removeFn[..removeFn.IndexOf("\nasync function ", StringComparison.Ordinal)];
        Assert.Contains("/api/op/games/remove", removeFn);
        Assert.DoesNotContain("/api/op/linked/undo", removeFn);
        Assert.DoesNotContain("Unlink", removeFn);

        Assert.Contains("if (await removeGameFolder(f.id, f.name))", multi);
        Assert.DoesNotContain("folderMissing(f) ? el(\"button\", { type: \"button\", class: \"ghost\", text: \"Remove\"", multi);
        Assert.Contains("apiConfirm(\"/api/op/linked/undo\"", multi);
        Assert.DoesNotContain("api(\"/api/op/linked/undo\"", multi);

        foreach (var html in new[] { games, cabs })
        {
            Assert.Contains("Remove takes a folder off this list only. It never deletes files or unlinks data or mods.", html);
            Assert.Contains("Undo links is a separate step", html);
            Assert.Contains("Cards on the card server are never deleted, and no files are deleted.", html);
            Assert.DoesNotContain("Remove takes a missing folder off this list only.", html);
        }
    }
}
