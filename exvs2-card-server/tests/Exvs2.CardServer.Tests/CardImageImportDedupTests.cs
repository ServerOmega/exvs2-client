using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Importing pictures from a Server-Infinite style server or its separate pictures pack, as folders
/// or .zip files: only missing pictures are added, nothing is overwritten or added twice, and the result counts
/// both. Synthetic files only (no game art).</summary>
public class CardImageImportDedupTests : IDisposable
{
    private readonly List<string> _tmp = new();
    public void Dispose() { foreach (var d in _tmp) try { if (Directory.Exists(d)) Directory.Delete(d, true); else if (File.Exists(d)) File.Delete(d); } catch { } }

    private string Tmp(string name) { var p = Path.Combine(Path.GetTempPath(), "exvs2dedup-" + Guid.NewGuid().ToString("n")[..8] + name); _tmp.Add(p); return p; }
    private static byte[] Img(byte seed) => new byte[] { 0x52, 0x49, 0x46, 0x46, seed, 2, 3, 4 };

    private string Zip(string name, params (string Name, byte[] Data)[] entries)
    {
        var path = Tmp(name);
        using var fs = File.Create(path);
        using var z = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (n, d) in entries) { using var s = z.CreateEntry(n).Open(); s.Write(d); }
        return path;
    }

    private static byte[] Json(string s) => Encoding.UTF8.GetBytes(s);
    private const string Suits = "[{\"Id\":1,\"Value\":\"Gundam\"}]";

    /// <summary>The pictures pack layout: images/ at the zip root, one folder per kind, files named by ID.</summary>
    private string PackZip(string name = "pack.zip", byte seed = 1) => Zip(name,
        ("images/mobile_suits/1.webp", Img(seed)), ("images/mobile_suits/2.webp", Img((byte)(seed + 1))),
        ("images/pilots/10_0.webp", Img(seed)), ("images/Badge/3.png", Img(seed)), ("images/player_level/0/7.webp", Img(seed)),
        ("images/titles/100.webp", Img(seed)));

    /// <summary>A server release zip: program files plus wwwroot/data, and no pictures.</summary>
    private string ServerZip(string name = "server.zip") => Zip(name,
        ("Server-Infinite.exe", new byte[] { 0x4D, 0x5A, 1 }), ("Configurations/server.json", Json("{}")), ("Logs/log.txt", Json("log")),
        ("wwwroot/index.html", Json("<html>")), ("wwwroot/_content/Lib/images/logo.png", Img(9)), ("wwwroot/_framework/data/x.json", Json("[]")),
        ("wwwroot/data/MobileSuits.json", Json(Suits)), ("wwwroot/data/MobileSuits.json.br", Img(1)), ("wwwroot/data/titles/Titles.json", Json("[{\"Id\":1}]")));

    private static int Files(string dir) => Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count() : 0;

    [Fact]
    public void Zip_name_mapping_accepts_pack_server_and_repo_layouts_and_ignores_the_rest()
    {
        Assert.Equal(("images", "mobile_suits/1.webp"), CardImageImport.MapZipName("images/mobile_suits/1.webp"));
        Assert.Equal(("images", "Badge/3.png"), CardImageImport.MapZipName("pack\\images\\Badge\\3.png"));
        Assert.Equal(("data", "MobileSuits.json"), CardImageImport.MapZipName("wwwroot/data/MobileSuits.json"));
        Assert.Equal(("data", "titles/Titles.json"), CardImageImport.MapZipName("Server/wwwroot/data/titles/Titles.json"));
        Assert.Equal(("data", "MobileSuits.json"), CardImageImport.MapZipName("repo-main/WebUIInfinite/Client/wwwroot/data/MobileSuits.json"));
        Assert.Null(CardImageImport.MapZipName("wwwroot/data/MobileSuits.json.br"));
        Assert.Null(CardImageImport.MapZipName("Server-Infinite.exe"));
        Assert.Null(CardImageImport.MapZipName("images/notes.txt"));
        Assert.Null(CardImageImport.MapZipName("images/"));
        Assert.Null(CardImageImport.MapZipName("images/../evil.webp"));
        Assert.Null(CardImageImport.MapZipName("images/a/../../evil.webp"));
        Assert.Null(CardImageImport.MapZipName("wwwroot/_content/Lib/images/logo.png"));
        Assert.Null(CardImageImport.MapZipName("a/b/c/images/x.webp"));
        Assert.Null(CardImageImport.MapZipName("images/C:/x.webp"));
    }

    [Fact]
    public async Task Pictures_pack_zip_adds_every_picture_once_and_counts_them()
    {
        await using var c = await TestClient.Start();
        var zip = PackZip();
        Assert.Null(CardImageImport.Validate(zip, out var root));
        Assert.Equal(Path.GetFullPath(zip), root);

        var prev = CardImageImport.Preview(zip, c.Rt);
        Assert.Equal("zip", prev.Kind);
        Assert.Equal((6, 0), (prev.PicturesAdded, prev.PicturesSkipped));

        var r = CardImageImport.Run(c.Rt, zip);
        Assert.Equal("zip", r.Kind);
        Assert.Equal((6, 0, 0), (r.PicturesAdded, r.PicturesSkipped, r.Skipped));
        var dest = CardImageImport.PathOf(c.Data);
        Assert.Equal(Img(1), File.ReadAllBytes(Path.Combine(dest, "images", "mobile_suits", "1.webp")));
        Assert.True(File.Exists(Path.Combine(dest, "images", "player_level", "0", "7.webp")));
        Assert.True(File.Exists(Path.Combine(dest, "images", "Badge", "3.png")));
        Assert.Equal(6, Files(Path.Combine(dest, "images")));
        Assert.Equal(1, r.Categories["Badge"]);
    }

    [Fact]
    public async Task Importing_the_same_zip_again_is_idempotent_with_no_new_files()
    {
        await using var c = await TestClient.Start();
        var zip = PackZip();
        CardImageImport.Run(c.Rt, zip);
        var dest = CardImageImport.PathOf(c.Data);
        var before = Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("import.json")).OrderBy(x => x).ToDictionary(f => f, f => File.ReadAllBytes(f));

        var again = CardImageImport.Run(c.Rt, zip);
        Assert.Equal((0, 6, 0), (again.PicturesAdded, again.PicturesSkipped, again.Skipped));
        Assert.Equal(0, again.Copied);
        Assert.Equal(0, again.Updated);
        var after = Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("import.json")).OrderBy(x => x).ToList();
        Assert.Equal(before.Keys, after);
        Assert.All(after, f => Assert.Equal(before[f], File.ReadAllBytes(f)));
        Assert.DoesNotContain(after, f => f.EndsWith(".part"));

        var prev = CardImageImport.Preview(zip, c.Rt);
        Assert.Equal((0, 6), (prev.PicturesAdded, prev.PicturesSkipped));
        // the manifest lists the source once and counts what is on disk, not what was processed
        var man = CardImageImport.ReadManifest(c.Data)!;
        Assert.Single(man.Sources);
        Assert.Equal(6, man.Categories.Where(k => k.Key != "data").Sum(k => k.Value));
        Assert.Equal((0, 6), (man.PicturesAdded, man.PicturesSkipped));
    }

    [Fact]
    public async Task An_existing_picture_is_never_overwritten_by_another_source_and_only_the_missing_ones_are_added()
    {
        await using var c = await TestClient.Start();
        CardImageImport.Run(c.Rt, PackZip("first.zip", seed: 1));
        // another pack with different bytes for the same IDs, plus two pictures the first one lacks
        var second = Zip("second.zip", ("images/mobile_suits/1.webp", Img(50)), ("images/mobile_suits/2.webp", Img(51)),
            ("images/mobile_suits/3.webp", Img(52)), ("images/stages/9.webp", Img(53)));
        var r = CardImageImport.Run(c.Rt, second);
        Assert.Equal((2, 2), (r.PicturesAdded, r.PicturesSkipped));
        var dest = CardImageImport.PathOf(c.Data);
        Assert.Equal(Img(1), File.ReadAllBytes(Path.Combine(dest, "images", "mobile_suits", "1.webp")));
        Assert.Equal(Img(2), File.ReadAllBytes(Path.Combine(dest, "images", "mobile_suits", "2.webp")));
        Assert.Equal(Img(52), File.ReadAllBytes(Path.Combine(dest, "images", "mobile_suits", "3.webp")));
        Assert.Equal(8, Files(Path.Combine(dest, "images")));
        Assert.Equal(2, CardImageImport.ReadManifest(c.Data)!.Sources.Count);
    }

    [Fact]
    public async Task Server_zip_and_pictures_pack_import_one_after_the_other_and_only_pictures_and_lists_are_copied()
    {
        await using var c = await TestClient.Start();
        var s = CardImageImport.Run(c.Rt, ServerZip());
        Assert.Equal((0, 0), (s.PicturesAdded, s.PicturesSkipped));
        Assert.Equal(2, s.Copied);   // MobileSuits.json + Titles.json
        var dest = CardImageImport.PathOf(c.Data);
        Assert.True(File.Exists(Path.Combine(dest, "data", "MobileSuits.json")));
        Assert.False(File.Exists(Path.Combine(dest, "data", "MobileSuits.json.br")));
        Assert.Empty(Directory.EnumerateFiles(dest, "*.exe", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(dest, "index.html")));
        Assert.False(Directory.Exists(Path.Combine(dest, "images")));   // the lookalike images/ folder inside _content is not a picture folder
        Assert.False(File.Exists(Path.Combine(dest, "data", "x.json")));

        var p = CardImageImport.Run(c.Rt, PackZip());
        Assert.Equal((6, 0), (p.PicturesAdded, p.PicturesSkipped));
        Assert.Equal(2, CardImageImport.ReadManifest(c.Data)!.Sources.Count);
        Assert.Equal(1, CardImageImport.ReadManifest(c.Data)!.Categories["Badge"]);
        Assert.Equal(2, CardImageImport.ReadManifest(c.Data)!.Categories["data"]);

        // both again: nothing new, no duplicate source entries
        var s2 = CardImageImport.Run(c.Rt, ServerZip("server2.zip"));
        var pack2 = PackZip("pack2.zip");
        var p2 = CardImageImport.Run(c.Rt, pack2);
        Assert.Equal((0, 0, 2), (s2.PicturesAdded, s2.Copied, s2.Unchanged));
        Assert.Equal((0, 6), (p2.PicturesAdded, p2.PicturesSkipped));
        Assert.Equal(4, CardImageImport.ReadManifest(c.Data)!.Sources.Count);   // four different files, each once
        CardImageImport.Run(c.Rt, pack2);
        Assert.Equal(4, CardImageImport.ReadManifest(c.Data)!.Sources.Count);
    }

    [Fact]
    public async Task A_folder_import_then_a_zip_of_the_same_pictures_adds_nothing()
    {
        await using var c = await TestClient.Start();
        var folder = Tmp("-folder");
        Directory.CreateDirectory(Path.Combine(folder, "images", "mobile_suits"));
        File.WriteAllBytes(Path.Combine(folder, "images", "mobile_suits", "1.webp"), Img(1));
        File.WriteAllBytes(Path.Combine(folder, "images", "mobile_suits", "2.webp"), Img(2));
        var a = CardImageImport.Run(c.Rt, folder);   // a pictures-only folder is accepted
        Assert.Equal((2, 0, "folder"), (a.PicturesAdded, a.PicturesSkipped, a.Kind));
        var b = CardImageImport.Run(c.Rt, Zip("same.zip", ("images/mobile_suits/1.webp", Img(1)), ("images/mobile_suits/2.webp", Img(2))));
        Assert.Equal((0, 2), (b.PicturesAdded, b.PicturesSkipped));
        Assert.Equal(2, Files(Path.Combine(CardImageImport.PathOf(c.Data), "images")));
    }

    [Fact]
    public async Task Repository_download_zip_is_accepted_and_a_name_listed_twice_in_a_zip_is_added_once()
    {
        await using var c = await TestClient.Start();
        var repo = Zip("repo.zip", ("EXVS-main/WebUIInfinite/Client/wwwroot/data/MobileSuits.json", Json(Suits)),
            ("EXVS-main/Server-Infinite/Server-Infinite.csproj", Json("<x/>")),
            ("EXVS-main/images/mobile_suits/1.webp", Img(1)), ("EXVS-main/images/mobile_suits/1.webp", Img(99)));
        var r = CardImageImport.Run(c.Rt, repo);
        Assert.Equal((1, 0), (r.PicturesAdded, r.PicturesSkipped));
        Assert.Equal(Img(1), File.ReadAllBytes(Path.Combine(CardImageImport.PathOf(c.Data), "images", "mobile_suits", "1.webp")));
        Assert.True(File.Exists(Path.Combine(CardImageImport.PathOf(c.Data), "data", "MobileSuits.json")));
        // an extracted repository checkout works as a folder too
        var co = Tmp("-checkout");
        var www = Path.Combine(co, "WebUIInfinite", "Client", "wwwroot", "data");
        Directory.CreateDirectory(www);
        File.WriteAllText(Path.Combine(www, "MobileSuits.json"), Suits);
        Assert.Null(CardImageImport.Validate(co, out _));
    }

    [Fact]
    public void Bad_sources_are_refused_with_a_plain_message()
    {
        var empty = Zip("empty.zip", ("readme.txt", Json("x")), ("bin/app.dll", Img(1)));
        Assert.Contains("no pictures or name lists", CardImageImport.Validate(empty, out _));
        var notZip = Tmp(".zip"); File.WriteAllText(notZip, "not a zip");
        Assert.Contains("can't be read", CardImageImport.Validate(notZip, out _));
        var txt = Tmp(".txt"); File.WriteAllText(txt, "x");
        Assert.Contains(".zip", CardImageImport.Validate(txt, out _));
        var dataOnly = Tmp("-dataonly"); Directory.CreateDirectory(Path.Combine(dataOnly, "data"));
        File.WriteAllText(Path.Combine(dataOnly, "data", "Other.json"), "[]");
        Assert.Contains("MobileSuits.json", CardImageImport.Validate(dataOnly, out _));
    }

    [Fact]
    public async Task Zip_entries_that_climb_out_or_are_too_big_are_not_written()
    {
        await using var c = await TestClient.Start();
        var big = new byte[(int)CardImages.MaxImageBytes + 10];
        var zip = Zip("evil.zip", ("images/../../evil.webp", Img(1)), ("images/mobile_suits/big.webp", big), ("images/mobile_suits/ok.webp", Img(2)));
        var r = CardImageImport.Run(c.Rt, zip);
        Assert.Equal(1, r.PicturesAdded);
        Assert.Equal(1, r.Skipped);
        var dest = CardImageImport.PathOf(c.Data);
        Assert.Equal(new[] { "ok.webp" }, Directory.EnumerateFiles(Path.Combine(dest, "images"), "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToArray());
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(dest)!, "evil.webp")));
        Assert.Empty(Directory.EnumerateFiles(dest, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Endpoints_report_pictures_added_and_skipped_for_zip_imports()
    {
        await using var c = await TestClient.Start();
        var zip = PackZip();
        var prev = await c.Post("api/op/images/import/preview", new { folder = zip });
        Assert.Equal(6, prev["picturesAdded"]!.GetValue<int>());
        Assert.Equal(0, prev["picturesSkipped"]!.GetValue<int>());
        await c.Post("api/op/images/import", new { folder = zip });
        await CardImageImport.Wait(c.Rt);
        var job = await c.Get("api/op/images/import");
        Assert.Null(job["error"]);
        Assert.Equal((6, 0), (job["picturesAdded"]!.GetValue<int>(), job["picturesSkipped"]!.GetValue<int>()));
        // again: all skipped
        await c.Post("api/op/images/import", new { folder = zip });
        await CardImageImport.Wait(c.Rt);
        job = await c.Get("api/op/images/import");
        Assert.Equal((0, 6), (job["picturesAdded"]!.GetValue<int>(), job["picturesSkipped"]!.GetValue<int>()));
        var st = await c.Get("api/imagesource");
        Assert.True(st["imported"]!.GetValue<bool>());
        // a picture from the pack is served by ID
        Assert.Equal(System.Net.HttpStatusCode.OK, (await c.Http.GetAsync("api/img/Badge/3.png")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await c.Http.GetAsync("api/img/player_level/0/7.webp")).StatusCode);
    }

    [Fact]
    public void Import_page_has_the_zip_button_and_the_added_and_skipped_summary()
    {
        string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
        Assert.Contains("class=\"ghost piczip\"", Asset("settings.html"));
        Assert.Contains("class=\"ghost piczip\"", Asset("setup.html"));
        var js = Asset("app.js");
        Assert.Contains("picturesAdded", js);
        Assert.Contains("picturesSkipped", js);
        Assert.Contains("browsePath(path, \"zip\")", js);
        Assert.Equal("Choose a server or pictures .zip", PathPick.ForKind("zip").Title);
        Assert.False(PathPick.ForKind("zip").Folder);
    }
}
