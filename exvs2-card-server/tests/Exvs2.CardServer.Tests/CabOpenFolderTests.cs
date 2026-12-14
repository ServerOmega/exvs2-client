using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13] Cabs page: the Folder row and the "Open folder" button. The Client opens only a game folder it already has
/// registered (found by id or name), never a path taken from the request; a missing folder gives one plain line.</summary>
public sealed class CabOpenFolderTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    static async Task<(TestClient c, string folder, List<string> opened)> Setup()
    {
        var c = await TestClient.Start();
        var folder = ParityFixtures.GameFolder(c.Dir, "CAB1");
        await c.Post("api/op/games/add", new { path = folder, name = "CAB1" });
        var opened = new List<string>();
        c.Rt.Backups.OpenGameDir = dir => { opened.Add(dir); return null; };
        return (c, folder, opened);
    }

    [Fact]
    public async Task Open_folder_opens_a_registered_cab_by_name_or_id_and_the_cab_list_carries_its_path()
    {
        var (c, folder, opened) = await Setup();
        await using var _ = c;
        var list = await c.Get("api/op/cabs");
        var cab = list["cabs"]!.AsArray().Single()!;
        Assert.Equal(Path.GetFullPath(folder), Path.GetFullPath(cab["path"]!.GetValue<string>()));   // the Folder row's text
        var r1 = await c.Post("api/op/cabs/open-folder", new { name = "CAB1" });
        Assert.True(r1["ok"]!.GetValue<bool>());
        var id = cab["id"]!.GetValue<string>();
        await c.Post("api/op/cabs/open-folder", new { name = id });
        Assert.Equal(2, opened.Count);
        Assert.All(opened, o => Assert.Equal(Path.GetFullPath(folder), o));
    }

    [Fact]
    public async Task Open_folder_never_opens_a_path_taken_from_the_request()
    {
        var (c, folder, opened) = await Setup();
        await using var _ = c;
        var other = Path.Combine(c.Dir, "not-a-cab"); Directory.CreateDirectory(other);
        foreach (var bad in new[] { other, Path.GetDirectoryName(folder)!, "..", "../" + Path.GetFileName(folder), folder + Path.DirectorySeparatorChar, "C:\\Windows", "/etc" })
        {
            var r = await c.PostRaw("api/op/cabs/open-folder", new { name = bad });
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            var body = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
            Assert.Equal("No game folder with that name.", body["message"]!.GetValue<string>());
        }
        var empty = await c.PostRaw("api/op/cabs/open-folder", new { name = "" });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task A_missing_folder_gives_one_plain_line_and_opens_nothing()
    {
        var (c, folder, opened) = await Setup();
        await using var _ = c;
        Directory.Delete(folder, true);
        var r = await c.PostRaw("api/op/cabs/open-folder", new { name = "CAB1" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var msg = JsonNode.Parse(await r.Content.ReadAsStringAsync())!["message"]!.GetValue<string>();
        Assert.Equal(FolderBackups.MissingFolderMessage, msg);
        Assert.DoesNotContain("\n", msg);
        Assert.DoesNotContain(folder, msg);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task A_shell_that_cannot_start_is_reported_as_one_line()
    {
        var (c, _, _) = await Setup();
        await using var _c = c;
        c.Rt.Backups.OpenGameDir = _ => "Couldn't open the folder: no file manager.";
        var r = await c.PostRaw("api/op/cabs/open-folder", new { name = "CAB1" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("Couldn't open the folder: no file manager.", JsonNode.Parse(await r.Content.ReadAsStringAsync())!["message"]!.GetValue<string>());
    }

    [Fact]
    public void Missing_folder_check_works_without_a_hook()
    {
        var b = new FolderBackups();
        Assert.Equal(FolderBackups.MissingFolderMessage, b.OpenGameFolder(Path.Combine(Path.GetTempPath(), "exvs2-no-such-" + Guid.NewGuid().ToString("N"))));
        Assert.Equal(FolderBackups.MissingFolderMessage, b.OpenGameFolder("bad\0path"));
        string? got = null;
        b.OpenGameDir = d => { got = d; return null; };
        Assert.Null(b.OpenGameFolder(Path.GetTempPath()));
        Assert.Equal(Path.GetFullPath(Path.GetTempPath()), got);
    }

    [Fact]
    public void Cabs_and_Players_pages_ship_the_new_controls_and_every_language_has_their_texts()
    {
        var js = Asset("parity.js");
        Assert.Contains("api(\"/api/op/cabs/open-folder\"", js);
        Assert.Contains("text: \"Open folder\"", js);
        Assert.Contains("plServerTag(plCrossRel", js);
        Assert.Contains("id=\"plsrvlegend\"", Asset("players.html"));
        foreach (var loc in new[] { "en", "es", "pt", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonNode.Parse(Asset("i18n." + loc + ".json"))!.AsObject();
            foreach (var k in new[] { "extra.server_tag_yours", "extra.server_tag_cross", "extra.server_tag_none", "extra.server_tag_yours_tip", "extra.server_tag_cross_tip", "extra.server_tag_none_tip", "extra.server_tag_legend", "extra.open_cab_folder_tip", "extra.game_folder_missing", "extra.open_folder_local_only" })
                Assert.False(string.IsNullOrWhiteSpace(t[k]?.GetValue<string>()), loc + ": " + k);
        }
        var en = JsonNode.Parse(Asset("i18n.en.json"))!.AsObject();
        Assert.Equal(FolderBackups.MissingFolderMessage, en["extra.game_folder_missing"]!.GetValue<string>());
    }
}
