using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Item 19 (2026-11-19): rename a game folder's label; stable id; the folder on disk is never renamed.</summary>
public class GameFolderRenameTests
{
    [Fact]
    public async Task Rename_changes_only_the_label_keeps_the_id_and_every_lookup_follows()
    {
        await using var c = await TestClient.Start();
        var dir = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        var other = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29_P2");
        File.WriteAllText(Path.Combine(dir, "card.ini"), "[card]\r\naccessCode=1\r\nchipId=2\r\n");
        var e = c.Rt.Games.Add(dir, null);
        c.Rt.Games.Add(other, "P2");
        Assert.Matches("^[0-9a-f]{12}$", e.Id);
        c.Rt.Parity.Cabs.SaveProfile(new CabLaunchProfile { Name = e.Id });     // the page may send the id

        var r = await c.Post("api/op/games/rename", new { id = e.Id, newName = "Cab 1 (main)" });
        Assert.Equal("Cab 1 (main)", r["name"]!.GetValue<string>());
        Assert.Equal(e.Id, r["id"]!.GetValue<string>());
        Assert.True(Directory.Exists(dir));                                    // the folder on disk is untouched
        Assert.Equal(Path.GetFullPath(dir), c.Rt.Games.Find(e.Id).Path);
        Assert.Equal(e.Id, c.Rt.Games.Find("Cab 1 (main)").Id);
        Assert.Throws<GameFolderException>(() => c.Rt.Games.Find("EXVS2IB_V29"));

        // the cab launch profile followed the label; the Cabs page and Controls see the new name with the same id
        Assert.Contains(c.Rt.Parity.Cabs.Profiles(), p => p.Name == "Cab 1 (main)");
        var games = await c.Http.GetStringAsync("api/op/games");
        Assert.Contains("\"id\":\"" + e.Id + "\"", games);
        Assert.Contains("Cab 1 (main)", games);
        var binds = JsonNode.Parse(await c.Http.GetStringAsync("api/op/binds"))!["folders"]!.AsArray();
        Assert.Contains(binds, f => f!["id"]!.GetValue<string>() == e.Id && f["name"]!.GetValue<string>() == "Cab 1 (main)");
        Assert.Contains("Cab 1 (main)", await c.Http.GetStringAsync("api/op/cabs"));

        // card folder login list carries the id; signing in by id reaches the same folder (card unknown → 404 card_not_here)
        var folders = JsonNode.Parse(await c.Http.GetStringAsync("api/card/folders"))!.AsArray();
        // Cab 1 already had a card.ini; a sibling added without one no longer gets a folder card.ini.
        var mine = Assert.Single(folders, f => f!["id"]!.GetValue<string>() == e.Id);
        Assert.Equal("Cab 1 (main)", mine!["name"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostRaw("api/card/login", new { folder = e.Id })).StatusCode);
    }

    [Fact]
    public async Task Duplicate_or_empty_names_are_refused()
    {
        await using var c = await TestClient.Start();
        var a = c.Rt.Games.Add(ParityFixtures.GameFolder(c.Dir, "A"), "Cab A");
        c.Rt.Games.Add(ParityFixtures.GameFolder(c.Dir, "B"), "Cab B");
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/games/rename", new { id = a.Id, newName = "cab b" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/games/rename", new { id = a.Id, newName = "   " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/games/rename", new { id = "000000000000", newName = "X" })).StatusCode);
        var cPath = ParityFixtures.GameFolder(c.Dir, "C");
        var replaced = c.Rt.Games.Add(cPath, "CAB A");
        Assert.Equal(a.Id, replaced.Id);
        Assert.Equal("Cab A", replaced.Name);
        Assert.Equal(Path.GetFullPath(cPath), c.Rt.Games.Find(a.Id).Path);
        Assert.Equal("Replaced the old Cab A entry with this folder.", c.Rt.Games.LastAddMessage);
        Assert.Equal(2, c.Rt.Games.List().Count);
    }

    [Fact]
    public void Old_lists_without_ids_get_one_once_and_keep_it()
    {
        var data = Path.Combine(Path.GetTempPath(), "exvs2gf-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(data);
        try
        {
            File.WriteAllText(Path.Combine(data, "gamefolders.json"), """[{"Name":"Old","Path":"C:\\Games\\X"}]""");
            var g = new GameFolderService(data);
            var id = Assert.Single(g.List()).Id;
            Assert.Matches("^[0-9a-f]{12}$", id);
            Assert.Equal(id, new GameFolderService(data).List().Single().Id);
            Assert.Equal("Old", g.Find(id).Name);
        }
        finally { Directory.Delete(data, true); }
    }

    [Fact]
    public async Task Games_page_has_a_pencil_rename_and_links_by_id()
    {
        await using var c = await TestClient.Start();
        var js = await c.Http.GetStringAsync("app.js");
        Assert.Contains("/api/op/games/rename", js);
        Assert.Contains("✎", js);
        Assert.Contains("Rename (only the label; the folder on disk isn't renamed)", js);
        Assert.Contains("/binds?embed=1&cabonly=1&cab=\" + encodeURIComponent(f.id || f.name)", js);
        Assert.Contains("folderLogin(e.target, cab.folderId, cab.folderName)", js);
        var binds = await c.Http.GetStringAsync("binds.js");
        Assert.Contains("value: f.id || f.name", binds);
    }
}
